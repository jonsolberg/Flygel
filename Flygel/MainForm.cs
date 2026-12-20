using System.Reflection;
using Microsoft.Win32;
using MeltySynth;

namespace Flygel;

public sealed class MainForm : Form
{
    private static readonly (string Label, int Ms)[] LatencyChoices =
    {
        ("Low latency", 10), ("Normal", 20), ("Safe", 40),
    };

    private static readonly (string Label, float Gamma)[] TouchChoices =
    {
        ("Light (plays louder)", 0.7f), ("Normal", 1f), ("Heavy (plays softer)", 1.4f),
    };

    private static readonly string[] Sharps = { "C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B" };
    private static readonly string[] Flats = { "C", "D♭", "D", "E♭", "E", "F", "G♭", "G", "A♭", "A", "B♭", "B" };

    private readonly Settings settings = Settings.Load();
    private readonly PianoEngine engine = new();

    private readonly ComboBox midiCombo = NewCombo();
    private readonly ComboBox audioCombo = NewCombo();
    private readonly ComboBox latencyCombo = NewCombo();
    private readonly ComboBox presetCombo = NewCombo();
    private readonly ComboBox touchCombo = NewCombo();
    private readonly Button pianoButton = new() { Text = "Piano…", AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly Button panicButton = new() { Text = "All notes off", AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly TrackBar volumeBar = new() { Minimum = 0, Maximum = 100, TickFrequency = 10, Dock = DockStyle.Fill, AutoSize = false, Height = 32 };
    private readonly TrackBar reverbBar = new() { Minimum = 0, Maximum = 127, TickFrequency = 16, Dock = DockStyle.Fill, AutoSize = false, Height = 32 };
    private readonly NumericUpDown transposeBox = new() { Minimum = -24, Maximum = 24, Width = 60, Anchor = AnchorStyles.Left };
    private readonly KeyboardView keyboard = new() { Dock = DockStyle.Fill, Height = 80, Margin = new Padding(3, 8, 3, 3) };
    private readonly Label notesLabel = new() { AutoSize = true, Anchor = AnchorStyles.Left, Font = new Font("Segoe UI", 11f), Cursor = Cursors.Hand };
    private readonly Label statusLabel = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText };
    private readonly ContextMenuStrip pianoMenu = new();
    private readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 33 };
    private readonly System.Windows.Forms.Timer deviceTimer = new() { Interval = 2000 };
    private readonly ToolTip toolTip = new();

    private MidiInput? midi;
    private WasapiOutput? audio;
    private List<AudioDevice> audioDevices = new();
    private List<string> midiDevices = new();
    private List<Preset> presets = new();
    private bool loading = true;
    private bool busy;
    private string audioStatus = "";
    private string midiStatus = "";
    private string soundStatus = "";
    private string lastNotes = "";
    private CancellationTokenSource? downloadCancel;

    public MainForm()
    {
        Text = "Flygel";
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(620, 400);
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("flygel.ico"))
            if (s != null) Icon = new Icon(s);

        keyboard.Accent = GetAccentColor();
        BuildLayout();

        latencyCombo.Items.AddRange(LatencyChoices.Select(c => (object)c.Label).ToArray());
        touchCombo.Items.AddRange(TouchChoices.Select(c => (object)c.Label).ToArray());
        latencyCombo.SelectedIndex = Math.Clamp(settings.Latency, 0, LatencyChoices.Length - 1);
        touchCombo.SelectedIndex = Math.Clamp(settings.Touch, 0, TouchChoices.Length - 1);
        volumeBar.Value = Math.Clamp(settings.Volume, 0, 100);
        reverbBar.Value = Math.Clamp(settings.Reverb, 0, 127);
        transposeBox.Value = Math.Clamp(settings.Transpose, -24, 24);
        ApplyMixSettings();

        toolTip.SetToolTip(touchCombo, "How hard you need to play. Light suits keyboards that feel quiet, Heavy suits keyboards that feel too loud.");
        toolTip.SetToolTip(latencyCombo, "Lower means less delay between key and sound. Pick Safe if you hear clicks.");
        toolTip.SetToolTip(notesLabel, "Held notes and the velocity of the last key (1–127). Click to switch between ♯ and ♭ names.");
        toolTip.SetToolTip(reverbBar, "Reverb amount");

        midiCombo.SelectedIndexChanged += (_, _) => { if (!loading) OpenMidi(); };
        audioCombo.SelectedIndexChanged += (_, _) => { if (!loading) StartAudio(); };
        latencyCombo.SelectedIndexChanged += (_, _) => { if (!loading) { settings.Latency = latencyCombo.SelectedIndex; StartAudio(); } };
        presetCombo.SelectedIndexChanged += (_, _) => { if (!loading) ApplyPreset(); };
        touchCombo.SelectedIndexChanged += (_, _) => ApplyMixSettings();
        volumeBar.ValueChanged += (_, _) => ApplyMixSettings();
        reverbBar.ValueChanged += (_, _) => ApplyMixSettings();
        transposeBox.ValueChanged += (_, _) => ApplyMixSettings();
        panicButton.Click += (_, _) => engine.Panic();
        pianoButton.Click += (_, _) => { BuildPianoMenu(); pianoMenu.Show(pianoButton, new Point(0, pianoButton.Height)); };
        notesLabel.Click += (_, _) => { settings.ShowFlats = !settings.ShowFlats; lastNotes = "\0"; };
        uiTimer.Tick += (_, _) => UpdateKeys();
        deviceTimer.Tick += (_, _) => CheckMidiDevices();
    }

    private static ComboBox NewCombo() =>
        new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };

    private void BuildLayout()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 4,
            RowCount = 9,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        Label L(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 8, 3) };

        table.Controls.Add(L("MIDI input"), 0, 0);
        table.Controls.Add(midiCombo, 1, 0);
        table.SetColumnSpan(midiCombo, 3);

        table.Controls.Add(L("Audio output"), 0, 1);
        table.Controls.Add(audioCombo, 1, 1);
        table.SetColumnSpan(audioCombo, 2);
        table.Controls.Add(latencyCombo, 3, 1);

        table.Controls.Add(L("Sound"), 0, 2);
        table.Controls.Add(presetCombo, 1, 2);
        table.SetColumnSpan(presetCombo, 2);
        table.Controls.Add(pianoButton, 3, 2);

        table.Controls.Add(L("Volume"), 0, 3);
        table.Controls.Add(volumeBar, 1, 3);
        table.Controls.Add(L("Reverb"), 2, 3);
        table.Controls.Add(reverbBar, 3, 3);

        table.Controls.Add(L("Touch"), 0, 4);
        table.Controls.Add(touchCombo, 1, 4);
        table.Controls.Add(L("Transpose"), 2, 4);
        table.Controls.Add(transposeBox, 3, 4);

        table.Controls.Add(keyboard, 0, 5);
        table.SetColumnSpan(keyboard, 4);

        table.Controls.Add(notesLabel, 0, 6);
        table.SetColumnSpan(notesLabel, 3);
        table.Controls.Add(panicButton, 3, 6);

        table.Controls.Add(statusLabel, 0, 7);
        table.SetColumnSpan(statusLabel, 4);

        for (int r = 0; r < 9; r++) table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles[5] = new RowStyle(SizeType.Absolute, 90);
        Controls.Add(table);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RefreshMidiList();
        RefreshAudioList();
        loading = false;

        OpenMidi();
        StartAudio();
        uiTimer.Start();
        deviceTimer.Start();

        if (settings.SoundFontPath != null && File.Exists(settings.SoundFontPath))
            await LoadSoundFontAsync(settings.SoundFontPath);
        else
            await FirstRunAsync();
    }

    // ---------- MIDI ----------

    private void RefreshMidiList()
    {
        midiDevices = MidiInput.ListDevices();
        bool wasLoading = loading;
        loading = true;
        midiCombo.Items.Clear();
        if (midiDevices.Count == 0)
        {
            midiCombo.Items.Add("(no MIDI input found – connect your keyboard)");
            midiCombo.SelectedIndex = 0;
            midiCombo.Enabled = false;
        }
        else
        {
            midiCombo.Enabled = true;
            midiCombo.Items.AddRange(midiDevices.Cast<object>().ToArray());
            int idx = settings.MidiDevice != null ? midiDevices.IndexOf(settings.MidiDevice) : -1;
            midiCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        loading = wasLoading;
    }

    private void OpenMidi()
    {
        midi?.Dispose();
        midi = null;
        engine.Panic();
        if (midiDevices.Count == 0)
        {
            midiStatus = "No MIDI input";
            UpdateStatus();
            return;
        }
        int index = midiCombo.SelectedIndex;
        string name = midiDevices[index];
        try
        {
            midi = MidiInput.Open(index, name, engine.Enqueue);
            settings.MidiDevice = name;
            midiStatus = "";
        }
        catch (Exception ex)
        {
            midiStatus = ex.Message;
        }
        UpdateStatus();
    }

    private void CheckMidiDevices()
    {
        if (midiCombo.DroppedDown) return;
        var now = MidiInput.ListDevices();
        bool wantedBack = midi == null && settings.MidiDevice != null && now.Contains(settings.MidiDevice);
        if (!now.SequenceEqual(midiDevices) || wantedBack)
        {
            RefreshMidiList();
            OpenMidi();
        }
    }

    // ---------- Audio ----------

    private void RefreshAudioList()
    {
        try { audioDevices = WasapiOutput.ListDevices(); }
        catch { audioDevices = new(); }
        audioCombo.Items.Clear();
        audioCombo.Items.Add("Windows default");
        audioCombo.Items.AddRange(audioDevices.Select(d => (object)d.Name).ToArray());
        int idx = audioDevices.FindIndex(d => d.Id == settings.AudioDeviceId);
        audioCombo.SelectedIndex = idx >= 0 ? idx + 1 : 0;
    }

    private void StartAudio()
    {
        audio?.Dispose();
        audio = null;

        int sel = audioCombo.SelectedIndex;
        string? id = sel > 0 && sel - 1 < audioDevices.Count ? audioDevices[sel - 1].Id : null;
        settings.AudioDeviceId = id;
        int ms = LatencyChoices[Math.Max(0, latencyCombo.SelectedIndex)].Ms;

        try
        {
            audio = WasapiOutput.Start(id, ms, engine.Render);
            engine.SetSampleRate(audio.SampleRate);
            audio.Failed += message => BeginInvoke(new Action(() => OnAudioFailed(message)));
            audioStatus = $"{audio.DeviceName} · {audio.SampleRate / 1000.0:0.#} kHz · {audio.LatencyMs:0} ms buffer";
        }
        catch (Exception ex)
        {
            audioStatus = "Audio: " + ex.Message;
        }
        UpdateStatus();
    }

    private async void OnAudioFailed(string message)
    {
        audioStatus = "Audio stopped: " + message + " Restarting…";
        UpdateStatus();
        await Task.Delay(1500);
        if (IsDisposed) return;
        bool wasLoading = loading;
        loading = true;
        RefreshAudioList();
        loading = wasLoading;
        StartAudio();
    }

    // ---------- Sound ----------

    private async Task FirstRunAsync()
    {
        soundStatus = "No piano sound chosen yet";
        UpdateStatus();

        var page = new TaskDialogPage
        {
            Caption = "Flygel",
            Heading = "Choose a piano sound",
            Text = "Flygel plays SoundFont (.sf2) pianos. Download one of these free pianos, or use a SoundFont you already have. You can change this later with the Piano… button.",
            AllowCancel = true,
        };
        var buttons = SoundFontLibrary.Pianos
            .Select(p => new TaskDialogCommandLinkButton("Download " + p.Name, p.Description) { Tag = p })
            .ToList();
        var own = new TaskDialogCommandLinkButton("Use my own .sf2 file…");
        foreach (var b in buttons) page.Buttons.Add(b);
        page.Buttons.Add(own);
        page.Buttons.Add(TaskDialogButton.Cancel);

        var result = TaskDialog.ShowDialog(this, page);
        if (result.Tag is PianoDownload piano) await DownloadAsync(piano);
        else if (result == own) await BrowseAsync();
        else
        {
            soundStatus = "Click Piano… to choose a sound";
            UpdateStatus();
        }
    }

    private void BuildPianoMenu()
    {
        pianoMenu.Items.Clear();
        foreach (var piano in SoundFontLibrary.Pianos)
        {
            string? installed = SoundFontLibrary.FindInstalled(piano);
            var item = new ToolStripMenuItem(installed != null ? piano.Name : "Download " + piano.Name + "…")
            {
                ToolTipText = piano.Description,
                Checked = installed != null && PathEquals(installed, settings.SoundFontPath),
                Enabled = !busy,
            };
            item.Click += async (_, _) =>
            {
                if (installed != null) await LoadSoundFontAsync(installed);
                else await DownloadAsync(piano);
            };
            pianoMenu.Items.Add(item);
        }
        pianoMenu.Items.Add(new ToolStripSeparator());
        var open = new ToolStripMenuItem("Open SoundFont file…") { Enabled = !busy };
        open.Click += async (_, _) => await BrowseAsync();
        pianoMenu.Items.Add(open);
        if (busy && downloadCancel != null)
        {
            var cancel = new ToolStripMenuItem("Cancel download");
            cancel.Click += (_, _) => downloadCancel?.Cancel();
            pianoMenu.Items.Add(cancel);
        }
        pianoMenu.Items.Add(new ToolStripSeparator());
        var about = new ToolStripMenuItem("About Flygel");
        about.Click += (_, _) => ShowAbout();
        pianoMenu.Items.Add(about);
    }

    private static bool PathEquals(string a, string? b) =>
        b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private async Task BrowseAsync()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open SoundFont",
            Filter = "SoundFont (*.sf2)|*.sf2|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            await LoadSoundFontAsync(dlg.FileName);
    }

    private async Task DownloadAsync(PianoDownload piano)
    {
        if (busy) return;
        busy = true;
        downloadCancel = new CancellationTokenSource();
        var progress = new Progress<(long done, long total)>(p =>
        {
            string done = $"{p.done / 1048576.0:0} MB";
            soundStatus = p.total > 0
                ? $"Downloading {piano.Name}… {done} of {p.total / 1048576.0:0} MB"
                : $"Downloading {piano.Name}… {done}";
            UpdateStatus();
        });
        try
        {
            string path = await SoundFontLibrary.DownloadAsync(piano, progress, downloadCancel.Token);
            busy = false;
            await LoadSoundFontAsync(path);
        }
        catch (OperationCanceledException)
        {
            soundStatus = "Download cancelled";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            soundStatus = "Download failed: " + ex.Message;
            UpdateStatus();
        }
        finally
        {
            busy = false;
            downloadCancel = null;
        }
    }

    private async Task LoadSoundFontAsync(string path)
    {
        if (busy) return;
        busy = true;
        soundStatus = $"Loading {Path.GetFileName(path)}…";
        UpdateStatus();
        UseWaitCursor = true;
        try
        {
            await Task.Run(() => engine.LoadSoundFont(path));
            settings.SoundFontPath = path;
            FillPresets();
            soundStatus = "";
        }
        catch (Exception ex)
        {
            soundStatus = "Could not load SoundFont: " + ex.Message;
        }
        finally
        {
            UseWaitCursor = false;
            busy = false;
        }
        UpdateStatus();
    }

    private void FillPresets()
    {
        var sf = engine.SoundFont;
        presets = sf == null ? new() : sf.Presets.OrderBy(p => p.BankNumber).ThenBy(p => p.PatchNumber).ToList();

        loading = true;
        presetCombo.Items.Clear();
        presetCombo.Items.AddRange(presets.Select(p => (object)p.Name.Trim()).ToArray());
        int idx = presets.FindIndex(p => p.BankNumber == settings.PresetBank && p.PatchNumber == settings.PresetPatch);
        if (idx < 0) idx = 0;
        if (presets.Count > 0) presetCombo.SelectedIndex = idx;
        loading = false;
        ApplyPreset();
    }

    private void ApplyPreset()
    {
        int idx = presetCombo.SelectedIndex;
        if (idx < 0 || idx >= presets.Count) return;
        var p = presets[idx];
        settings.PresetBank = p.BankNumber;
        settings.PresetPatch = p.PatchNumber;
        engine.SetPreset(p.BankNumber, p.PatchNumber);
    }

    private void ApplyMixSettings()
    {
        engine.Volume = volumeBar.Value / 100f * 1.2f;
        engine.Reverb = reverbBar.Value;
        engine.Transpose = (int)transposeBox.Value;
        engine.VelocityGamma = TouchChoices[Math.Max(0, touchCombo.SelectedIndex)].Gamma;
        settings.Volume = volumeBar.Value;
        settings.Reverb = reverbBar.Value;
        settings.Transpose = (int)transposeBox.Value;
        settings.Touch = Math.Max(0, touchCombo.SelectedIndex);
    }

    // ---------- Display ----------

    private void UpdateKeys()
    {
        keyboard.UpdateKeys(engine.Held, engine.SustainDown);

        var names = settings.ShowFlats ? Flats : Sharps;
        var parts = new List<string>();
        for (int k = 0; k < 128; k++)
            if (engine.Held[k] > 0) parts.Add(names[k % 12] + (k / 12 - 1));
        string text = string.Join("  ", parts);
        if (parts.Count > 0) text += $"      velocity {engine.LastVelocity}";
        if (text != lastNotes)
        {
            lastNotes = text;
            notesLabel.Text = text;
        }
    }

    private void UpdateStatus()
    {
        var lines = new[] { midiStatus, soundStatus, audioStatus }.Where(s => !string.IsNullOrEmpty(s));
        statusLabel.Text = string.Join(Environment.NewLine, lines);
    }

    private void ShowAbout()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var page = new TaskDialogPage
        {
            Caption = "About Flygel",
            Heading = $"Flygel {version?.ToString(3)}",
            Text = "A small piano for your MIDI keyboard.\n\n" +
                   "By Jon Solberg. Licensed under GPL v3.\n" +
                   "Synthesizer: MeltySynth by Nobuaki Tanaka (MIT). Unpacking: SharpCompress (MIT).\n" +
                   "Pianos: Salamander Grand Piano by Alexander Holm, YDP Grand Piano by FreePats (CC BY 3.0).",
            Footnote = new TaskDialogFootnote("<a href=\"gh\">github.com/jonsolberg/Flygel</a>   ·   <a href=\"kofi\">Support me</a>"),
            EnableLinks = true,
        };
        page.LinkClicked += (_, e) => OpenUrl(e.LinkHref == "kofi" ? "https://ko-fi.com/jonsolberg" : "https://github.com/jonsolberg/Flygel");
        TaskDialog.ShowDialog(this, page);
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private static Color GetAccentColor()
    {
        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int abgr)
                return Color.FromArgb(abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF);
        }
        catch { }
        return Color.FromArgb(0, 120, 215);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        uiTimer.Stop();
        deviceTimer.Stop();
        downloadCancel?.Cancel();
        midi?.Dispose();
        audio?.Dispose();
        settings.Save();
        base.OnFormClosing(e);
    }
}
