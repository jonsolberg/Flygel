using System.Collections.Concurrent;
using MeltySynth;

namespace Flygel;

/// <summary>
/// Connects MIDI input to the MeltySynth synthesizer. MIDI messages and
/// setting changes are queued and applied on the audio thread, so the
/// synthesizer is only ever touched from one thread.
/// </summary>
public sealed class PianoEngine
{
    private readonly ConcurrentQueue<int> midiQueue = new();

    private SoundFont? soundFont;
    private volatile Synthesizer? synth;
    private Synthesizer? activeSynth;
    private int sampleRate;

    // Settings, written by the UI thread, read by the audio thread.
    private volatile float volume = 0.7f;
    private volatile int reverb = 40;
    private volatile int transpose;
    private volatile float velocityGamma = 1f;
    private volatile int presetBank;
    private volatile int presetPatch;
    private volatile bool panicRequested;

    // What the audio thread last applied to the synthesizer.
    private int appliedReverb = -1, appliedBank = -1, appliedPatch = -1;

    // Incoming key -> key that is actually sounding (transpose at note-on time).
    private readonly int[] soundingKey = new int[128];

    /// <summary>Held keys (after transpose), for the on-screen keyboard. Read by the UI.</summary>
    public readonly int[] Held = new int[128];
    public volatile bool SustainDown;

    /// <summary>Velocity of the last note-on as sent by the keyboard (before the touch curve).</summary>
    public volatile int LastVelocity;

    public SoundFont? SoundFont => soundFont;

    public PianoEngine()
    {
        Array.Fill(soundingKey, -1);
    }

    public float Volume { get => volume; set => volume = Math.Clamp(value, 0f, 2f); }
    public int Reverb { get => reverb; set => reverb = Math.Clamp(value, 0, 127); }
    public int Transpose { get => transpose; set => transpose = Math.Clamp(value, -24, 24); }
    public float VelocityGamma { get => velocityGamma; set => velocityGamma = value; }

    public void SetPreset(int bank, int patch)
    {
        presetBank = bank;
        presetPatch = patch;
    }

    public void Panic() => panicRequested = true;

    /// <summary>Called from the MIDI driver thread.</summary>
    public void Enqueue(int message) => midiQueue.Enqueue(message);

    /// <summary>Loads a SoundFont (slow for big files – call off the UI thread).</summary>
    public void LoadSoundFont(string path)
    {
        var sf = new SoundFont(path);
        soundFont = sf;
        if (sampleRate > 0) synth = CreateSynth(sf, sampleRate);
    }

    /// <summary>Called when the audio output (re)starts.</summary>
    public void SetSampleRate(int rate)
    {
        if (rate == sampleRate && synth != null) return;
        sampleRate = rate;
        if (soundFont != null) synth = CreateSynth(soundFont, rate);
    }

    private static Synthesizer CreateSynth(SoundFont sf, int rate)
    {
        var settings = new SynthesizerSettings(rate)
        {
            BlockSize = 32,
            MaximumPolyphony = 128,
            EnableReverbAndChorus = true,
        };
        return new Synthesizer(sf, settings);
    }

    /// <summary>Audio thread: render the next frames.</summary>
    public void Render(float[] left, float[] right, int frames)
    {
        var s = synth;
        if (s == null)
        {
            // No sound loaded yet: still track the keys so the keyboard view shows them.
            if (panicRequested)
            {
                panicRequested = false;
                Array.Fill(soundingKey, -1);
                Array.Clear(Held);
                SustainDown = false;
            }
            while (midiQueue.TryDequeue(out int m)) Handle(null, m);
            Array.Clear(left, 0, frames);
            Array.Clear(right, 0, frames);
            return;
        }

        if (!ReferenceEquals(s, activeSynth))
        {
            activeSynth = s;
            appliedReverb = appliedBank = appliedPatch = -1;
            Array.Fill(soundingKey, -1);
            Array.Clear(Held);
            s.ProcessMidiMessage(0, 0xB0, 93, 0); // no chorus
        }

        if (panicRequested)
        {
            panicRequested = false;
            s.NoteOffAll(true);
            s.ProcessMidiMessage(0, 0xB0, 64, 0);
            Array.Fill(soundingKey, -1);
            Array.Clear(Held);
            SustainDown = false;
        }

        if (appliedBank != presetBank || appliedPatch != presetPatch)
        {
            appliedBank = presetBank;
            appliedPatch = presetPatch;
            s.ProcessMidiMessage(0, 0xB0, 0, appliedBank);
            s.ProcessMidiMessage(0, 0xC0, appliedPatch, 0);
        }

        if (appliedReverb != reverb)
        {
            appliedReverb = reverb;
            s.ProcessMidiMessage(0, 0xB0, 91, appliedReverb);
        }

        s.MasterVolume = volume;

        while (midiQueue.TryDequeue(out int msg))
            Handle(s, msg);

        s.Render(left.AsSpan(0, frames), right.AsSpan(0, frames));
    }

    private void Handle(Synthesizer? s, int msg)
    {
        int status = msg & 0xFF;
        if (status < 0x80 || status >= 0xF0) return; // ignore system messages (clock, active sensing...)
        int type = status & 0xF0;
        int d1 = (msg >> 8) & 0x7F;
        int d2 = (msg >> 16) & 0x7F;

        if (type == 0x90 && d2 == 0) type = 0x80;

        switch (type)
        {
            case 0x90:
            {
                int key = d1 + transpose;
                if (key < 0 || key > 127) return;
                if (soundingKey[d1] >= 0) NoteOff(s, d1);
                soundingKey[d1] = key;
                Held[key]++;
                LastVelocity = d2;
                s?.NoteOn(0, key, ApplyCurve(d2));
                break;
            }
            case 0x80:
                NoteOff(s, d1);
                break;
            case 0xB0:
                // We control bank, reverb and chorus ourselves.
                if (d1 is 0 or 32 or 91 or 93) return;
                if (d1 == 64) SustainDown = d2 >= 64;
                if (d1 is 120 or 123)
                {
                    Array.Fill(soundingKey, -1);
                    Array.Clear(Held);
                }
                s?.ProcessMidiMessage(0, 0xB0, d1, d2);
                break;
            case 0xE0:
                s?.ProcessMidiMessage(0, 0xE0, d1, d2);
                break;
            // Program change and aftertouch are ignored: the sound is chosen in the app.
        }
    }

    private void NoteOff(Synthesizer? s, int incomingKey)
    {
        int key = soundingKey[incomingKey];
        if (key < 0) return;
        soundingKey[incomingKey] = -1;
        if (Held[key] > 0) Held[key]--;
        s?.NoteOff(0, key);
    }

    private int ApplyCurve(int velocity)
    {
        float g = velocityGamma;
        if (Math.Abs(g - 1f) < 0.01f) return velocity;
        int v = (int)MathF.Round(127f * MathF.Pow(velocity / 127f, g));
        return Math.Clamp(v, 1, 127);
    }
}
