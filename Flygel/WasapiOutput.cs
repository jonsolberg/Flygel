using System.Runtime.InteropServices;

namespace Flygel;

public sealed record AudioDevice(string Id, string Name);

/// <summary>
/// Low-latency audio output through WASAPI in shared mode, so other programs
/// (Stämma, Spotify, the browser) can keep playing at the same time.
/// All COM work happens on the audio thread itself (MTA).
/// </summary>
public sealed class WasapiOutput : IDisposable
{
    /// <summary>Called on the audio thread: fill left/right with the given number of frames.</summary>
    public delegate void RenderCallback(float[] left, float[] right, int frames);

    private readonly string? deviceId;
    private readonly int bufferMs;
    private readonly RenderCallback render;
    private readonly Thread thread;
    private readonly ManualResetEventSlim started = new();
    private volatile bool stopRequested;
    private Exception? startError;

    public int SampleRate { get; private set; }
    public double LatencyMs { get; private set; }
    public string DeviceName { get; private set; } = "";

    /// <summary>Raised on the audio thread if the stream stops by itself (device unplugged, etc.).</summary>
    public event Action<string>? Failed;

    private WasapiOutput(string? deviceId, int bufferMs, RenderCallback render)
    {
        this.deviceId = deviceId;
        this.bufferMs = bufferMs;
        this.render = render;
        thread = new Thread(Run) { IsBackground = true, Name = "Flygel audio", Priority = ThreadPriority.Highest };
        thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Starts output on the given device (null = Windows default).</summary>
    public static WasapiOutput Start(string? deviceId, int bufferMs, RenderCallback render)
    {
        var output = new WasapiOutput(deviceId, bufferMs, render);
        output.thread.Start();
        output.started.Wait();
        if (output.startError != null)
        {
            output.thread.Join(1000);
            throw output.startError;
        }
        return output;
    }

    public static List<AudioDevice> ListDevices()
    {
        var result = new List<AudioDevice>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            Check(enumerator.EnumAudioEndpoints(EDataFlow.eRender, DEVICE_STATE_ACTIVE, out var collection));
            Check(collection.GetCount(out uint count));
            for (uint i = 0; i < count; i++)
            {
                Check(collection.Item(i, out var device));
                Check(device.GetId(out var id));
                result.Add(new AudioDevice(id, GetFriendlyName(device)));
                Marshal.ReleaseComObject(device);
            }
            Marshal.ReleaseComObject(collection);
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
        return result;
    }

    private void Run()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioRenderClient? renderClient = null;
        IntPtr mixFormat = IntPtr.Zero, format = IntPtr.Zero, mmcss = IntPtr.Zero;
        using var bufferEvent = new AutoResetEvent(false);
        bool running = false;

        try
        {
            uint taskIndex = 0;
            try { mmcss = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex); } catch { /* not critical */ }

            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (!string.IsNullOrEmpty(deviceId) && enumerator.GetDevice(deviceId, out var chosen) == 0)
                device = chosen;
            else
                Check(enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device));
            DeviceName = GetFriendlyName(device);

            var iid = typeof(IAudioClient).GUID;
            Check(device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object clientObj));
            client = (IAudioClient)clientObj;

            Check(client.GetMixFormat(out mixFormat));
            int sampleRate = Marshal.ReadInt32(mixFormat, 4);
            SampleRate = sampleRate;

            // Ask for 32-bit float stereo at the device's own rate; Windows converts if needed.
            var wfx = new WaveFormatExtensible
            {
                wFormatTag = 0xFFFE,
                nChannels = 2,
                nSamplesPerSec = (uint)sampleRate,
                wBitsPerSample = 32,
                nBlockAlign = 8,
                nAvgBytesPerSec = (uint)sampleRate * 8,
                cbSize = 22,
                wValidBitsPerSample = 32,
                dwChannelMask = 3, // front left | front right
                SubFormat = new Guid("00000003-0000-0010-8000-00aa00389b71"), // IEEE float
            };
            format = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatExtensible>());
            Marshal.StructureToPtr(wfx, format, false);

            long duration = bufferMs * 10_000L; // 100 ns units
            Check(client.Initialize(AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                duration, 0, format, IntPtr.Zero));
            Check(client.SetEventHandle(bufferEvent.SafeWaitHandle.DangerousGetHandle()));
            Check(client.GetBufferSize(out uint bufferFrames));
            client.GetStreamLatency(out long streamLatency);
            LatencyMs = Math.Max(bufferFrames * 1000.0 / sampleRate, streamLatency / 10_000.0);

            var rcIid = typeof(IAudioRenderClient).GUID;
            Check(client.GetService(ref rcIid, out object rcObj));
            renderClient = (IAudioRenderClient)rcObj;

            var left = new float[bufferFrames];
            var right = new float[bufferFrames];

            // Start with a buffer of silence.
            Check(renderClient.GetBuffer(bufferFrames, out _));
            Check(renderClient.ReleaseBuffer(bufferFrames, AUDCLNT_BUFFERFLAGS_SILENT));
            Check(client.Start());
            running = true;
            started.Set();

            while (!stopRequested)
            {
                bufferEvent.WaitOne(200);
                if (stopRequested) break;

                Check(client.GetCurrentPadding(out uint padding));
                int frames = (int)(bufferFrames - padding);
                if (frames <= 0) continue;

                Check(renderClient.GetBuffer((uint)frames, out IntPtr data));
                render(left, right, frames);
                unsafe
                {
                    float* p = (float*)data;
                    for (int i = 0; i < frames; i++)
                    {
                        p[2 * i] = left[i];
                        p[2 * i + 1] = right[i];
                    }
                }
                Check(renderClient.ReleaseBuffer((uint)frames, 0));
            }
        }
        catch (Exception ex)
        {
            if (!started.IsSet)
            {
                startError = ex;
                started.Set();
            }
            else if (!stopRequested)
            {
                Failed?.Invoke(ex.Message);
            }
        }
        finally
        {
            if (running) client?.Stop();
            if (renderClient != null) Marshal.ReleaseComObject(renderClient);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            if (mixFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormat);
            if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
            if (mmcss != IntPtr.Zero) AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    public void Dispose()
    {
        stopRequested = true;
        thread.Join(2000);
        started.Dispose();
    }

    private static string GetFriendlyName(IMMDevice device)
    {
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out var store) != 0) return "Audio device";
            try
            {
                var key = PKEY_Device_FriendlyName;
                if (store.GetValue(ref key, out var pv) == 0)
                {
                    try
                    {
                        if (pv.vt == VT_LPWSTR && pv.pointerValue != IntPtr.Zero)
                            return Marshal.PtrToStringUni(pv.pointerValue) ?? "Audio device";
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch { }
        return "Audio device";
    }

    private static void Check(int hr)
    {
        if (hr < 0)
        {
            string text = unchecked((uint)hr) switch
            {
                0x88890004 => "The audio device was removed or changed.",
                0x8889000A => "The audio device is in use in exclusive mode by another program.",
                0x88890008 => "The audio format is not supported by the device.",
                _ => $"Audio error 0x{hr:X8}.",
            };
            throw new InvalidOperationException(text);
        }
    }

    // ---- Interop ----

    private const uint DEVICE_STATE_ACTIVE = 1;
    private const uint CLSCTX_ALL = 23;
    private const uint STGM_READ = 0;
    private const ushort VT_LPWSTR = 31;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 2;

    private static readonly PropertyKey PKEY_Device_FriendlyName =
        new() { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatExtensible
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort reserved1, reserved2, reserved3;
        public IntPtr pointerValue;
        public IntPtr extra;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint paddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint framesRequested, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint framesWritten, uint flags);
    }
}
