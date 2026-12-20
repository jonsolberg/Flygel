using System.IO.Compression;

namespace Flygel;

public sealed record PianoDownload(string Name, string Description, string Url, string Folder);

/// <summary>Free piano SoundFonts that can be downloaded from inside the app.</summary>
public static class SoundFontLibrary
{
    private const string BaseUrl = "https://github.com/jonsolberg/Flygel/releases/download/soundfonts/";

    public static readonly PianoDownload[] Pianos =
    {
        new("Salamander Grand Piano",
            "Yamaha C5 concert grand, 16 velocity layers. Best sound, but a big download that needs plenty of memory.",
            BaseUrl + "SalamanderGrandPiano.zip", "SalamanderGrandPiano"),
        new("YDP Grand Piano",
            "Yamaha Disklavier Pro grand. Smaller download, light on memory.",
            BaseUrl + "YDPGrandPiano.zip", "YDPGrandPiano"),
    };

    public static string Folder => Path.Combine(Settings.Folder, "SoundFonts");

    /// <summary>Returns the .sf2 file of an already downloaded piano, or null.</summary>
    public static string? FindInstalled(PianoDownload piano)
    {
        string dir = Path.Combine(Folder, piano.Folder);
        if (!Directory.Exists(dir)) return null;
        return Directory.EnumerateFiles(dir, "*.sf2", SearchOption.AllDirectories).FirstOrDefault();
    }

    /// <summary>Downloads and unpacks a piano. Progress reports (bytes done, total bytes or -1).</summary>
    public static async Task<string> DownloadAsync(PianoDownload piano, IProgress<(long done, long total)> progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(Folder);
        string zipPath = Path.Combine(Folder, piano.Folder + ".zip.part");
        string target = Path.Combine(Folder, piano.Folder);

        using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Flygel");
            using var response = await http.GetAsync(piano.Url, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? -1;
            await using var input = await response.Content.ReadAsStreamAsync(cancel);
            await using var output = File.Create(zipPath);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancel)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                done += read;
                progress.Report((done, total));
            }
        }

        await Task.Run(() =>
        {
            if (Directory.Exists(target)) Directory.Delete(target, true);
            ZipFile.ExtractToDirectory(zipPath, target);
            File.Delete(zipPath);
        }, cancel);

        return FindInstalled(piano) ?? throw new InvalidDataException("The download did not contain a SoundFont (.sf2).");
    }
}
