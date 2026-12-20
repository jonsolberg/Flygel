using System.Runtime.InteropServices;

namespace Flygel;

/// <summary>MIDI input through the Windows multimedia API (winmm).</summary>
public sealed class MidiInput : IDisposable
{
    private delegate void MidiInProc(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MIDIINCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint midiInGetDevCapsW(UIntPtr uDeviceID, ref MIDIINCAPS caps, uint cbMidiInCaps);
    [DllImport("winmm.dll")] private static extern uint midiInOpen(out IntPtr lphMidiIn, uint uDeviceID, MidiInProc dwCallback, IntPtr dwInstance, uint dwFlags);
    [DllImport("winmm.dll")] private static extern uint midiInStart(IntPtr hMidiIn);
    [DllImport("winmm.dll")] private static extern uint midiInStop(IntPtr hMidiIn);
    [DllImport("winmm.dll")] private static extern uint midiInReset(IntPtr hMidiIn);
    [DllImport("winmm.dll")] private static extern uint midiInClose(IntPtr hMidiIn);

    private const uint CALLBACK_FUNCTION = 0x00030000;
    private const uint MIM_DATA = 0x3C3;
    private const uint MMSYSERR_ALLOCATED = 4;

    private readonly MidiInProc callback; // kept alive while the port is open
    private readonly Action<int> onMessage;
    private IntPtr handle;

    public string Name { get; }

    private MidiInput(string name, Action<int> onMessage)
    {
        Name = name;
        this.onMessage = onMessage;
        callback = Callback;
    }

    public static List<string> ListDevices()
    {
        var list = new List<string>();
        uint count = midiInGetNumDevs();
        for (uint i = 0; i < count; i++)
        {
            var caps = new MIDIINCAPS();
            if (midiInGetDevCapsW((UIntPtr)i, ref caps, (uint)Marshal.SizeOf<MIDIINCAPS>()) == 0)
                list.Add(caps.szPname);
            else
                list.Add($"MIDI input {i + 1}");
        }
        return list;
    }

    /// <summary>Opens the input with the given index. onMessage gets packed short messages (status | data1 &lt;&lt; 8 | data2 &lt;&lt; 16) on a driver thread.</summary>
    public static MidiInput Open(int index, string name, Action<int> onMessage)
    {
        var input = new MidiInput(name, onMessage);
        uint result = midiInOpen(out input.handle, (uint)index, input.callback, IntPtr.Zero, CALLBACK_FUNCTION);
        if (result != 0)
        {
            throw new InvalidOperationException(result == MMSYSERR_ALLOCATED
                ? $"\"{name}\" is in use by another program. Close it (e.g. your DAW) and try again."
                : $"Could not open \"{name}\" (error {result}).");
        }
        midiInStart(input.handle);
        return input;
    }

    private void Callback(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (wMsg == MIM_DATA)
            onMessage((int)(dwParam1.ToInt64() & 0xFFFFFF));
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            midiInStop(handle);
            midiInReset(handle);
            midiInClose(handle);
            handle = IntPtr.Zero;
        }
    }
}
