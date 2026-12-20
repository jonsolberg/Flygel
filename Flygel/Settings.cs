using System.Text.Json;

namespace Flygel;

public sealed class Settings
{
    public string? MidiDevice { get; set; }
    public string? AudioDeviceId { get; set; }
    public string? SoundFontPath { get; set; }
    public int PresetBank { get; set; }
    public int PresetPatch { get; set; }
    public int Volume { get; set; } = 70;
    public int Reverb { get; set; } = 40;
    public int Transpose { get; set; }
    public int Touch { get; set; } = 1;       // 0 light, 1 normal, 2 heavy
    public int Latency { get; set; } = 1;     // index into MainForm.LatencyChoices
    public bool ShowFlats { get; set; }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flygel");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
