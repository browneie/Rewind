using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Rewind;

/// Settings → Add-ons → Motion blur, as f0e blur's own "blur amount", "blur output fps" (0: the clip's own), "interpolated fps"
/// and "blur weighting".
sealed record BlurOptions(double Amount = 1.6, int Fps = 0, int Smoothness = 1200, string Style = "gaussian_sym")
{
    public const double Most = 4;
    public static readonly (string Label, string Value)[] Styles = { ("Soft", "gaussian_sym"), ("Even", "equal"), ("Pyramid", "pyramid"), ("Vegas", "vegas") };
}

/// One version of f0e blur: where its installer is and what it has to be.
sealed record BlurRelease(string Version, BlurRelease.File[] Windows)
{
    public sealed record File(string Url, string Sha256, long Size);

    /// The version this Rewind was tested with. rewind-addons lists newer ones.
    public static readonly BlurRelease Known = new("2.45", new[]
    {
        new File("https://github.com/f0e/blur/releases/download/v2.45/blur-Windows-Installer-x64.exe", "fe9c30fefae035c4edb1ef22fea2792e0cf69cccdf952f864f5305a61f40892b", 180_252_910),
    });

    /// The list of add-ons Rewind can download, in a repo of its own so a new version doesn't need a new Rewind.
    const string ListUrl = "https://raw.githubusercontent.com/browneie/rewind-addons/main/addons.json";
    static readonly string[] Places = { "https://github.com/f0e/blur/releases/download/", "https://github.com/browneie/rewind-addons/releases/download/" };
    sealed record AddonList(BlurRelease Blur);

    public static async Task<BlurRelease> Newest() => Newest(await Updater.Text(new Uri(ListUrl)));

    /// The listed version, or the known one when that's newer. Only files from f0e's releases or Rewind's own count.
    public static BlurRelease Newest(string json)
    {
        var listed = JsonSerializer.Deserialize<AddonList>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))?.Blur;
        if (listed?.Windows is not { Length: 1 } files || files.Any(f => !Places.Any(p => f.Url.StartsWith(p, StringComparison.Ordinal)) || f.Url.Contains("..")))
            throw new RewindException("The list of add-ons points somewhere Rewind doesn't download from.");
        return Updater.IsNewer(listed.Version, Known.Version) ? listed : Known;
    }
}

/// f0e's blur (github.com/f0e/blur), as its own program: it's GPL-3.0, so nothing of it is in Rewind. Asking for it runs the
/// official installer, the only form it comes in on Windows, after checking it against BlurRelease. (The Mac app's Blur.swift has the same rules.)
static class F0eBlur
{
    public static bool Installed => Folder() != null;

    /// A newer version than the one installed.
    public static BlurRelease? Update { get; private set; }

    /// Part of Rewind's own update check. True when there's a newer version.
    public static async Task<bool> CheckForUpdate()
    {
        if (!Installed) return false;
        try
        {
            var newest = await BlurRelease.Newest();
            // blur's installer always says 2.0, so Rewind remembers what it installed.
            Update = Updater.IsNewer(newest.Version, Settings.Shared.BlurVersion) ? newest : null;
        }
        catch (Exception e) { Log.Error("add-on update check", e); }
        return Update != null;
    }

    static string? Folder()
    {
        var dirs = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "blur") };
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{D283CF94-CD1F-432D-B4BE-0516562C258B}_is1");
                if (key?.GetValue("InstallLocation") is string dir) dirs.Add(dir);
            }
        return dirs.FirstOrDefault(d => File.Exists(Path.Combine(d, "blur-cli.exe")) && File.Exists(Ffmpeg(d)));
    }

    static string Ffmpeg(string dir) => Path.Combine(dir, "lib", "ffmpeg", "ffmpeg.exe");

    public static async Task Install()
    {
        var work = Directory.CreateTempSubdirectory("Rewind-blur-").FullName;
        try
        {
            var release = BlurRelease.Known;
            try { release = await BlurRelease.Newest(); }
            catch (Exception e) { Log.Error("list of add-ons, using the version Rewind knows", e); }
            var file = Path.Combine(work, "blur-setup.exe");
            await Updater.Fetch(new Uri(release.Windows[0].Url), file);
            string sum;
            await using (var f = File.OpenRead(file)) sum = Convert.ToHexString(await SHA256.HashDataAsync(f));
            if (!sum.Equals(release.Windows[0].Sha256, StringComparison.OrdinalIgnoreCase)) throw new RewindException("The download isn't the blur release Rewind knows. Nothing was installed.");
            using var p = Process.Start(new ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART") { UseShellExecute = true })!;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0 || !Installed) throw new RewindException($"blur's installer didn't finish (it ended with {p.ExitCode}).");
            Settings.Shared.BlurVersion = release.Version;
            Update = null;
        }
        finally { Remove(work); }
    }

    /// What's written for blur to follow.
    public static string Config(BlurOptions o, int clipFps) => string.Join("\n", new[]
    {
        "[blur v2.45]", "blur: true", string.Create(CultureInfo.InvariantCulture, $"blur amount: {o.Amount:F2}"),
        $"blur output fps: {(o.Fps > 0 ? Math.Min(o.Fps, clipFps) : clipFps)}", $"blur weighting: {o.Style}",
        "interpolate: true", $"interpolated fps: {Math.Max(o.Smoothness, clipFps)}", "interpolation method: svp",
        "deduplicate: true", "deduplicate method: svp", "timescale: false", "preview: false", "advanced: true", "video container: mp4",
        // Without B-frames, which Rewind's own reader doesn't know.
        "custom ffmpeg filters: -c:v libx264 -preset veryfast -crf 10 -bf 0", "debug: false",
    }) + "\n";

    /// The rate frames come at while the picture moves: the usual gap between two.
    public static int SteadyFps(IEnumerable<double> times)
    {
        var t = times.Order().ToList();
        var gaps = t.Skip(1).Zip(t, (b, a) => b - a).Where(g => g > 0.001).Order().ToList();
        return gaps.Count == 0 ? 60 : Math.Clamp((int)Math.Round(1 / gaps[gaps.Count / 2]), 10, 240);
    }

    /// The last "28.3% complete" in what blur says, as 0 to 1.
    public static double? Fraction(string text)
    {
        int end = text.LastIndexOf("% complete", StringComparison.Ordinal);
        if (end < 0) return null;
        int start = end;
        while (start > 0 && (char.IsAsciiDigit(text[start - 1]) || text[start - 1] == '.')) start--;
        return double.TryParse(text[start..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v / 100 : null;
    }

    /// Blurs `start` to `end` of a clip and gives `use` a silent video of it that starts at 0.
    public static T Render<T>(string source, double start, double end, BlurOptions o, Action<double> progress, Func<string, T> use)
    {
        var dir = Folder() ?? throw new RewindException("f0e blur isn't installed. Get it in Settings, Add-ons.");
        var v = Mp4Reader.Open(source).Video ?? throw new RewindException("This clip has no video.");
        int fps = SteadyFps(Enumerable.Range(0, Math.Min(v.Count, 2000)).Select(v.Presented));
        var work = Directory.CreateTempSubdirectory("Rewind-blur-").FullName;
        try
        {
            string part = Path.Combine(work, "part.mp4"), config = Path.Combine(work, "blur.cfg"), blurred = Path.Combine(work, "blurred.mp4");
            string N(double x) => x.ToString("F4", CultureInfo.InvariantCulture);
            // Rewind's clips only have frames when something moved. blur counts on a steady rate, or it would play too fast.
            Run(Ffmpeg(dir), new[] { "-nostdin", "-loglevel", "error", "-ss", N(start), "-t", N(end - start), "-i", source, "-map", "0:v:0",
                                     "-vf", $"fps={fps}:start_time=0", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "8", part });
            File.WriteAllText(config, Config(o, fps));
            Run(Path.Combine(dir, "blur-cli.exe"), new[] { "-i", part, "-o", blurred, "-c", config }, progress);
            if (!File.Exists(blurred)) throw new RewindException("blur couldn't do this clip. Try a shorter part.");
            return use(blurred);
        }
        finally { Remove(work); }
    }

    static Process? running;
    /// Rewind is quitting.
    public static void Stop() { try { running?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }

    static void Run(string tool, string[] args, Action<double>? progress = null)
    {
        var info = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        running = p;
        try
        {
            var said = new StringBuilder();
            void Read(StreamReader r)
            {
                var buf = new char[1024];
                for (int n; (n = r.Read(buf, 0, buf.Length)) > 0;)
                {
                    var text = new string(buf, 0, n);
                    lock (said) { said.Append(text); if (said.Length > 4000) said.Remove(0, said.Length - 2000); }
                    if (Fraction(text) is { } f) progress?.Invoke(f);
                }
            }
            var errors = Task.Run(() => Read(p.StandardError));
            Read(p.StandardOutput);
            errors.Wait();
            p.WaitForExit();
            if (p.ExitCode == 0) return;
            Log.Info($"{Path.GetFileName(tool)} ended with {p.ExitCode}: {said}");
            throw new RewindException("blur couldn't do this clip. Rewind's log says why.");
        }
        finally { running = null; }
    }

    static void Remove(string work)
    {
        try { Directory.Delete(work, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("removing blur's temporary files", e); }
    }
}
