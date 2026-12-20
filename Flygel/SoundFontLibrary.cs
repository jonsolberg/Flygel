using System.Formats.Tar;
using System.IO.Compression;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;

namespace Flygel;

/// <summary>A downloadable piano: a zip on this repo's "soundfonts" release, with the original FreePats archive as fallback.</summary>
public sealed record PianoDownload(string Name, string Description, string ZipUrl, string FreePatsUrl, string Folder);

/// <summary>Free piano SoundFonts that can be downloaded from inside the app.</summary>
public static class SoundFontLibrary
{
    private const string ReleaseUrl = "https://github.com/jonsolberg/Flygel/releases/download/soundfonts/";
    private const string FreePats = "https://freepats.zenvoid.org/Piano/";

    public static readonly PianoDownload[] Pianos =
    {
        new("Salamander Grand Piano",
            "Yamaha C5 concert grand, 16 velocity layers. Best sound, but a big download that needs plenty of memory.",
            ReleaseUrl + "SalamanderGrandPiano.zip",
            FreePats + "SalamanderGrandPiano/SalamanderGrandPiano-SF2-V3+20200602.tar.xz",
            "SalamanderGrandPiano"),
        new("YDP Grand Piano",
            "Yamaha Disklavier Pro grand. Smaller download, light on memory.",
            ReleaseUrl + "YDPGrandPiano.zip",
            FreePats + "YDP-GrandPiano/YDP-GrandPiano-SF2-20160804.tar.bz2",
            "YDPGrandPiano"),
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
        string target = Path.Combine(Folder, piano.Folder);

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Flygel");

        // The zip on GitHub is quickest to unpack; it isn't reachable while the repository is private.
        string url = piano.ZipUrl;
        var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            url = piano.FreePatsUrl;
            response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        }

        string archive = Path.Combine(Folder, piano.Folder + ".download");
        using (response)
        {
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? -1;
            await using var input = await response.Content.ReadAsStreamAsync(cancel);
            await using var output = File.Create(archive);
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
            Directory.CreateDirectory(target);
            try
            {
                if (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ZipFile.ExtractToDirectory(archive, target);
                }
                else
                {
                    using var file = File.OpenRead(archive);
                    using Stream tar = url.EndsWith(".xz", StringComparison.OrdinalIgnoreCase)
                        ? new XZStream(file)
                        : BZip2Stream.Create(file, SharpCompress.Compressors.CompressionMode.Decompress, false);
                    TarFile.ExtractToDirectory(tar, target, overwriteFiles: true);
                }
            }
            finally
            {
                File.Delete(archive);
            }
        }, cancel);

        return FindInstalled(piano) ?? throw new InvalidDataException("The download did not contain a SoundFont (.sf2).");
    }
}
