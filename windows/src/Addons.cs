using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.MediaFoundation;

namespace Rewind;

/// What an add-on is and what it wants, from its addon.json (github.com/browneie/rewind-addons explains every field).
/// (The Mac app's Addons.swift has the same rules.)
sealed record Addon(string Id, string Name, string Version, string Author, string Description, string Place)
{
    public sealed record File(string Url, string Sha256, long Size);
    public string? Button { get; init; }
    public string? Icon { get; init; }
    public string? Input { get; init; }
    public string? Extension { get; init; }
    public int? Width { get; init; }
    public double? Fps { get; init; }
    public double? MaxSeconds { get; init; }
    public bool Copy { get; init; }
    /// Formats of Rewind's own converter that this adds to Trim. An add-on with these has no program.
    public string[]? Formats { get; init; }
    /// A part of Rewind that only exists once this is installed. An add-on with this has no program either.
    public string? Feature { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool HasProgram => Formats == null && Feature == null;
    public static readonly string[] Features = { "keys", "phone", "recap", "obs" };
    /// Only in the online list, and only for the systems it works on.
    public File? Windows { get; init; }

    /// Its id and extension become parts of file names, so nothing else gets through.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Regex.IsMatch(Id ?? "", @"\A[a-z0-9][a-z0-9-]{0,39}\z") && !string.IsNullOrEmpty(Name) && Version != null && Author != null && Description != null && (Place == "settings" ? Features.Contains(Feature) : Place is "clip" or "trim" && Feature == null &&
        (Formats != null || Regex.IsMatch(Extension ?? "", @"\A[a-z0-9]{1,5}\z") && Input is "clip" or "frames" or "sound" && !string.IsNullOrEmpty(Button) &&
         (Width ?? 480) is >= 16 and <= 3840 && (Fps ?? 30) is >= 1 and <= 240 && (MaxSeconds ?? 1) > 0));

    [System.Text.Json.Serialization.JsonIgnore] public string Label => Button ?? Name;
    [System.Text.Json.Serialization.JsonIgnore] public Sym Symbol => Icon switch { "music" => Sym.Music, "picture" => Sym.Camera, "film" => Sym.Film, "text" => Sym.Rename, "share" => Sym.Copy, _ => Sym.App };
}

/// Add-ons are programs of their own that Rewind downloads and runs, so one that breaks can't take a recording with it.
/// One in .NET is a small run.dll that Rewind.exe hosts in a second process; anything else is a run.exe.
static class AddonProgram
{
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rewind", "addons");
    const string Downloads = "https://raw.githubusercontent.com/browneie/rewind-addons/main/downloads/";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static List<Addon> Installed(string? folder = null)
    {
        var found = new List<Addon>();
        if (!Directory.Exists(folder ?? Folder)) return found;
        foreach (var dir in Directory.GetDirectories(folder ?? Folder))
            try
            {
                var file = Path.Combine(dir, "addon.json");
                if (File.Exists(file) && JsonSerializer.Deserialize<Addon>(File.ReadAllText(file), Json) is { IsValid: true } a && a.Id == Path.GetFileName(dir)) found.Add(a);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Log.Error("add-on " + Path.GetFileName(dir), e); }
        return found.OrderBy(a => a.Name).ToList();
    }

    sealed record AddonList(Addon[]? Addons);
    /// The ones in the online list that work on Windows.
    public static List<Addon> Listed(string json) => (JsonSerializer.Deserialize<AddonList>(json, Json)?.Addons ?? Array.Empty<Addon>())
        .Where(a => a is { IsValid: true, Windows: { Url: { } url, Sha256: not null } } && url.StartsWith(Downloads, StringComparison.Ordinal) && !url.Contains("..")).ToList();

    public static async Task Install(Addon a, string? folder = null)
    {
        var from = a.Windows ?? throw new RewindException($"{a.Name} isn't made for Windows.");
        var work = Directory.CreateTempSubdirectory("Rewind-addon-").FullName;
        try
        {
            var zip = Path.Combine(work, "download.zip");
            await Updater.Fetch(new Uri(from.Url), zip);
            if (!Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zip))).Equals(from.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RewindException("The download isn't the one on the list. Nothing was installed.");
            string unpacked = Path.Combine(work, "new", a.Id), place = Path.Combine(folder ?? Folder, a.Id);
            ZipFile.ExtractToDirectory(zip, unpacked);
            if (Installed(Path.Combine(work, "new")).FirstOrDefault() is not { } made || made.Version != a.Version || made.HasProgram && Program(unpacked) == null)
                throw new RewindException("The download isn't a working add-on.");
            if (Directory.Exists(place)) Directory.Delete(place, true); // an older version
            Directory.CreateDirectory(place);
            foreach (var file in Directory.GetFiles(unpacked, "*", SearchOption.AllDirectories)) // the temporary folder can be on another drive
            {
                var to = Path.Combine(place, Path.GetRelativePath(unpacked, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("removing an add-on's download", e); }
        }
    }

    static string? Program(string dir) => new[] { "run.exe", "run.dll" }.Select(f => Path.Combine(dir, f)).FirstOrDefault(File.Exists);

    /// Rewind.exe --addon run.dll …: runs a .NET add-on with the .NET that's inside Rewind.
    public static int Host(string dll, string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8; // Rewind reads it as that
            var context = new AssemblyLoadContext("add-on");
            string Beside(string file) => Path.Combine(Path.GetDirectoryName(dll)!, file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? file : file + ".dll");
            context.Resolving += (c, name) => File.Exists(Beside(name.Name!)) ? c.LoadFromAssemblyPath(Beside(name.Name!)) : null;
            context.ResolvingUnmanagedDll += (_, name) => File.Exists(Beside(name)) ? System.Runtime.InteropServices.NativeLibrary.Load(Beside(name)) : IntPtr.Zero;
            var main = context.LoadFromAssemblyPath(dll).EntryPoint ?? throw new RewindException("The add-on has no program in it.");
            return main.Invoke(null, main.GetParameters().Length == 0 ? null : new object[] { args }) switch
            {
                int code => code, Task<int> t => t.GetAwaiter().GetResult(), Task t => Wait(t), _ => 0,
            };
        }
        catch (Exception e) { Console.Error.WriteLine((e as TargetInvocationException)?.InnerException?.Message ?? e.Message); return 1; }
        static int Wait(Task t) { t.GetAwaiter().GetResult(); return 0; }
    }

    static Process? running;
    /// Rewind is quitting.
    public static void Stop() { try { running?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }

    /// Runs an add-on on part of a clip and puts what it made at `dest`. Off the UI thread.
    public static void Run(Addon a, string clip, double start, double end, string dest, Action<double> progress, string? folder = null)
    {
        if (a.MaxSeconds is { } most && end - start > most + 0.05) throw new RewindException($"{a.Label} can be up to {most:0} seconds. Drag the handles closer together.");
        var made = Path.Combine(Path.GetDirectoryName(dest)!, $".addon-{Guid.NewGuid():N}.{a.Extension}");
        double last = 0;
        void Report(double p) { if (p - last >= 0.02) { last = p; progress(Math.Min(p, 1)); } }
        static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        var program = Program(Path.Combine(folder ?? Folder, a.Id)) ?? throw new RewindException($"{a.Name} isn't installed properly. Remove it and install it again.");
        try
        {
            switch (a.Input)
            {
                case "frames":
                    var v = Mp4Reader.Open(clip).Video ?? throw new RewindException("This clip has no video.");
                    double scale = Math.Min((a.Width ?? v.Width) / (double)v.Width, 1), fps = a.Fps ?? 30;
                    int width = (int)(v.Width * scale / 2) * 2, height = (int)(v.Height * scale / 2) * 2, count = Math.Max((int)((end - start) * fps + 0.001), 1);
                    Start(program, new[] { "--width", $"{width}", "--height", $"{height}", "--fps", N(fps), "--count", $"{count}", "--output", made }, Report,
                          input => Frames(clip, start, end, width, height, fps, count, input, Report));
                    break;
                case "sound":
                    Sound(clip, start, end, (channels, feed) => Start(program, new[] { "--rate", $"{Audio.Rate}", "--channels", $"{channels}", "--output", made }, Report, feed), Report);
                    break;
                default:
                    Start(program, new[] { "--clip", clip, "--start", N(start), "--end", N(end), "--output", made }, Report, _ => { });
                    break;
            }
            if (!File.Exists(made) || new FileInfo(made).Length == 0) throw new RewindException($"{a.Name} didn't make a file.");
            File.Move(made, dest);
        }
        finally { try { File.Delete(made); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("removing an add-on's temporary file", e); } }
    }

    /// Starts the program, lets `feed` write to it, and waits for it. "progress 0.5" on its output counts too; what it says
    /// on its error output is why it failed.
    static void Start(string program, string[] args, Action<double> progress, Action<Stream> feed)
    {
        bool hosted = program.EndsWith(".dll");
        var info = new ProcessStartInfo(hosted ? Environment.ProcessPath! : program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(program)!,
        };
        foreach (var x in (hosted ? new[] { "--addon", program } : Array.Empty<string>()).Concat(args)) info.ArgumentList.Add(x);
        using var p = Process.Start(info) ?? throw new RewindException("Windows didn't start the add-on.");
        running = p;
        try
        {
            var said = new List<string>();
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lock (said) { said.Add(e.Data); if (said.Count > 40) said.RemoveAt(0); } };
            p.OutputDataReceived += (_, e) => { if (e.Data?.StartsWith("progress ") == true && double.TryParse(e.Data[9..], CultureInfo.InvariantCulture, out var at)) progress(at); };
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            try { using var input = p.StandardInput.BaseStream; feed(input); }
            catch (IOException) { } // it stopped reading: done, or broken, and then it says why itself
            catch { p.Kill(entireProcessTree: true); throw; }
            p.WaitForExit();
            if (p.ExitCode == 0) return;
            lock (said)
            {
                Log.Info($"add-on {Path.GetFileName(Path.GetDirectoryName(program))} ended with {p.ExitCode}: {string.Join("\n", said)}");
                throw new RewindException(said.LastOrDefault() ?? "The add-on stopped working.");
            }
        }
        finally { running = null; }
    }

    /// Pictures at a steady rate, as rows of blue, green, red and an unused byte.
    static void Frames(string clip, double start, double end, int width, int height, double fps, int count, Stream to, Action<double> progress)
    {
        int done = 0;
        var picture = new byte[width * height * 4];
        ClipConverter.ReadFrames(clip, start, end, (_, until, read) =>
        {
            // Screen recordings only have frames when something moved: each is sent for as many ticks as it lasted.
            int upTo = Math.Min((int)Math.Ceiling((until - start) * fps - 0.01), count);
            if (upTo <= done) return; // gone before the next tick
            Pixels(read(), width, height, picture);
            for (; done < upTo; done++) to.Write(picture);
            progress(done / (double)count);
        });
        if (done == 0) throw new RewindException("Couldn't read the clip.");
        for (; done < count; done++) to.Write(picture);
    }

    static void Pixels(BitmapSource full, int width, int height, byte[] into)
    {
        BitmapSource small = new TransformedBitmap(full, new ScaleTransform(width / (double)full.PixelWidth, height / (double)full.PixelHeight));
        if (small.Format != PixelFormats.Bgr32 && small.Format != PixelFormats.Bgra32) small = new FormatConvertedBitmap(small, PixelFormats.Bgr32, null, 0);
        small.CopyPixels(new System.Windows.Int32Rect(0, 0, Math.Min(width, small.PixelWidth), Math.Min(height, small.PixelHeight)), into, width * 4, 0);
    }

    /// The clip's own sound track, the one that plays, as 32-bit floats at 48 kHz.
    static void Sound(string clip, double start, double end, Action<int, Action<Stream>> run, Action<double> progress)
    {
        MF.Startup();
        using var reader = MediaFactory.MFCreateSourceReaderFromURL(clip, null);
        // The first audio stream is the clip's own sound.
        int stream = -1;
        for (int i = 0; stream < 0; i++)
        {
            IMFMediaType native;
            try { native = reader.GetNativeMediaType(i, 0); }
            catch (SharpGen.Runtime.SharpGenException) { break; } // no more streams
            using (native) if (native.GetGUID(MediaTypeAttributeKeys.MajorType) == MediaTypeGuids.Audio) stream = i;
        }
        if (stream < 0) throw new RewindException("This clip has no sound.");
        reader.SetStreamSelection(unchecked((int)0xFFFFFFFE), false); // all streams off
        reader.SetStreamSelection(stream, true);
        const int channels = 2, frame = 4 * channels;
        using (var t = MediaFactory.MFCreateMediaType())
        {
            t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
            t.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Float);
            t.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)Audio.Rate);
            t.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)channels);
            t.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 32u);
            t.Set(MediaTypeAttributeKeys.AudioBlockAlignment, (uint)frame);
            t.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)(frame * Audio.Rate));
            try { reader.SetCurrentMediaType(stream, t); }
            catch (SharpGen.Runtime.SharpGenException e) { throw new RewindException("Couldn't decode the clip's sound: " + e.Message); }
        }
        long total = (long)((end - start) * Audio.Rate), done = 0;
        run(channels, to =>
        {
            while (done < total)
            {
                using var sample = reader.ReadSample(stream, 0, out _, out var flags, out long time);
                if (((int)flags & 1) != 0) throw new RewindException("Couldn't decode the clip's sound.");
                if (sample != null)
                {
                    using var buffer = sample.ConvertToContiguousBuffer();
                    buffer.Lock(out var at, out _, out int length);
                    try
                    {
                        int frames = length / frame, skip = (int)Math.Clamp(Math.Round((start - time / 1e7) * Audio.Rate), 0, frames);
                        int take = (int)Math.Min(frames - skip, total - done);
                        unsafe { to.Write(new ReadOnlySpan<byte>((byte*)at + skip * frame, take * frame)); }
                        done += take;
                    }
                    finally { buffer.Unlock(); }
                    progress(done / (double)total);
                }
                if (((int)flags & 2) != 0) break; // end of stream
            }
        });
    }
}

/// The add-ons that are installed and the ones that can be, for the settings page, Trim and the clip buttons. On the UI thread.
static class AddonStore
{
    public static List<Addon> Installed { get; private set; } = AddonProgram.Installed();
    public static List<Addon> Listed { get; private set; } = new();
    /// The one being installed.
    public static string? Installing { get; private set; }
    public static string? Problem { get; private set; }
    static (string Clip, string Addon)? busy;
    static double progress;
    public static event Action? Changed;

    public static IEnumerable<Addon> ClipAddons => Installed.Where(a => a.Place == "clip" && a.HasProgram);
    /// What Trim's "Save as" gets from add-ons, besides formats of Rewind's own converter.
    public static IEnumerable<Addon> TrimAddons => Installed.Where(a => a.Place == "trim" && a.HasProgram);
    public static IEnumerable<ExportFormat> Formats =>
        Enum.GetValues<ExportFormat>().Where(f => f == ExportFormat.Original || Installed.Any(a => a.Formats?.Contains(f.ToString().ToLowerInvariant()) == true));
    public static IEnumerable<Addon> Missing => Listed.Where(l => Installed.All(a => a.Id != l.Id));
    public static Addon? Update(Addon a) => Listed.FirstOrDefault(l => l.Id == a.Id && Updater.IsNewer(l.Version, a.Version));

    public static async Task Refresh()
    {
        try { Listed = AddonProgram.Listed(await BlurRelease.List()); Problem = null; }
        catch (Exception e) { Log.Error("list of add-ons", e); Problem = "Couldn't get the list of add-ons. Check your connection."; }
        Changed?.Invoke();
    }

    /// Part of Rewind's own update check.
    public static async Task CheckForUpdates(bool tell)
    {
        if (Installed.Count == 0) return;
        await Refresh();
        var newer = Installed.Select(Update).OfType<Addon>().Select(a => a.Name).ToList();
        if (tell && newer.Count > 0) Toast.Show("Add-ons have updates: " + string.Join(", ", newer), "Update them in Settings, Add-ons.", Sym.Download, Theme.Accent, duration: 12);
    }

    public static async Task Install(Addon a)
    {
        if (Installing != null) return;
        Installing = a.Id;
        Changed?.Invoke();
        try { await Task.Run(() => AddonProgram.Install(a)); Toast.Show($"{a.Name} is installed", a.Description, Sym.Check, Theme.Accent); }
        catch (Exception e) { Log.Error("installing " + a.Id, e); Toast.Error($"Couldn't install {a.Name}", e); }
        Installing = null;
        bool fresh = !Installed.Any(x => x.Id == a.Id);
        Installed = AddonProgram.Installed();
        if (fresh && a.Feature is { } f && Has(f)) Turn(f, true);
        Changed?.Invoke();
    }

    public static void Remove(Addon a)
    {
        try { Directory.Delete(Path.Combine(AddonProgram.Folder, a.Id), true); }
        catch (Exception e) { Log.Error("removing " + a.Id, e); Toast.Error($"Couldn't remove {a.Name}", e); }
        Installed = AddonProgram.Installed();
        TurnOffMissing();
        Changed?.Invoke();
    }

    public static bool Has(string feature) => Installed.Any(a => a.Feature == feature);

    /// Parts of Rewind whose add-on isn't installed are off. At launch, and after removing one.
    public static void TurnOffMissing() { foreach (var f in Addon.Features.Where(f => !Has(f))) Turn(f, false); }

    static void Turn(string feature, bool on)
    {
        var s = Settings.Shared;
        switch (feature)
        {
            case "keys": s.RecordInputs = on; break;
            case "phone": s.PhoneAccess = on; PhoneServer.Update(); break;
            case "recap": s.SessionRecap = on; break;
            case "obs": s.GameCapture = on && ObsGameCapture.Available; break; // without OBS Studio, its switch in Settings asks to install that
        }
    }

    /// How far an add-on is with that clip, while it's working on it.
    public static string? Percent(Addon a, string clip) => busy is { } b && b.Addon == a.Id && b.Clip.Equals(clip, StringComparison.OrdinalIgnoreCase) ? $"{(int)(progress * 100)}%" : null;
    /// "Save as MP3", or "Save as MP3… 43%".
    public static string Title(Addon a, string clip) => Percent(a, clip) is { } p ? $"{a.Label}… {p}" : a.Label;

    /// A clip button was clicked: the add-on gets the whole clip.
    public static async void Run(Addon a, string clip)
    {
        if (busy != null) return;
        busy = (clip, a.Id);
        progress = 0;
        Changed?.Invoke();
        var ui = System.Windows.Application.Current.Dispatcher;
        try
        {
            string bare = Path.Combine(Path.GetDirectoryName(clip)!, Path.GetFileNameWithoutExtension(clip)), dest = $"{bare}.{a.Extension}";
            for (int n = 2; File.Exists(dest); n++) dest = $"{bare} {n}.{a.Extension}";
            await Task.Run(() => AddonProgram.Run(a, clip, 0, Mp4Reader.Open(clip).Video?.PresentedDuration ?? 0, dest, p => ui.BeginInvoke(() => { progress = p; Changed?.Invoke(); })));
            Saved(a, dest);
        }
        catch (Exception e) { Log.Error("add-on " + a.Id, e); Toast.Error($"{a.Name} didn't work", e); }
        busy = null;
        Changed?.Invoke();
    }

    public static void Saved(Addon a, string dest)
    {
        bool copied = a.Copy && ClipSharer.Put(dest);
        Toast.Show(copied ? "Saved and copied" : "Saved", $"{Path.GetFileName(dest)} · {Controller.SizeText(new FileInfo(dest).Length)} · next to the clip", a.Symbol, Theme.Accent, duration: 6,
            button: ("Show in Explorer", () => { OverlayController.Hide(); Controller.Reveal(dest); }));
    }
}
