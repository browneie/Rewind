using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Rewind;

/// A saved replay, recording or screenshot in the clips folder.
sealed record ClipItem(string FilePath, DateTime Date)
{
    public enum Kinds { Replay, Recording, Screenshot, App }

    string Name => System.IO.Path.GetFileName(FilePath);
    public string? AppName => Cleanup.AppPrefix(Name);

    /// The game the clip is from: noted when it was saved, or the app it's named after.
    public string? Game => ClipTags.Get(FilePath, ClipTags.Game) ?? AppName;

    public Kinds Kind =>
        Name.StartsWith("Screenshot ") || System.IO.Path.GetExtension(Name).Equals(".png", StringComparison.OrdinalIgnoreCase) ? Kinds.Screenshot
        : Name.StartsWith("Recording ") ? Kinds.Recording
        : Name.StartsWith("Replay ") ? Kinds.Replay
        : ClipTags.Get(FilePath, ClipTags.Kind) is { } tag && Enum.TryParse<Kinds>(tag, true, out var kind) ? kind
        : Kinds.App;

    /// Renamed in the overlay ("insane clutch"): shown by its name, and kept by auto-cleanup.
    public bool IsRenamed => ClipTags.Get(FilePath, ClipTags.Kind) != null;

    public bool IsVideo => Kind != Kinds.Screenshot;
    public bool IsFavorite => ClipTags.Get(FilePath, ClipTags.Favorite) != null;

    /// "Replay 22.19.19", "Roblox 16.53.58 (trimmed)": the kind or app, and the time from the file name.
    public string DisplayName
    {
        get
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(FilePath);
            int at = name.IndexOf(" at ", StringComparison.Ordinal);
            if (at < 0 || IsRenamed) return name;
            return $"{(Kind == Kinds.Screenshot ? AppName ?? "Screenshot" : Title)} {name[(at + 4)..]}";
        }
    }

    public string Title => IsRenamed ? System.IO.Path.GetFileNameWithoutExtension(FilePath) : Kind switch
    {
        Kinds.Replay => "Replay",
        Kinds.Recording => "Recording",
        Kinds.Screenshot => AppName is { } a ? $"{a} screenshot" : "Screenshot",
        _ => AppName ?? "Clip",
    };

    public Sym Icon => Kind switch
    {
        Kinds.Replay => Sym.Replay,
        Kinds.Recording => Sym.Record,
        Kinds.Screenshot => Sym.Camera,
        _ => Sym.Gamepad,
    };

    public Color Tint => Kind switch
    {
        Kinds.Replay => Theme.Replay,
        Kinds.Recording => Theme.Record,
        Kinds.Screenshot => Theme.Screenshot,
        _ => Theme.Accent,
    };
}

/// The most recent clips, with thumbnails, lengths and sizes loaded in the background.
static class ClipLibrary
{
    /// How many clips are kept: enough for the Sidebar's "Earlier" list, or all of them while "View all" is open.
    public const int Limit = 12;
    public static List<ClipItem> Items { get; private set; } = new();
    /// Every clip (of the chosen game) instead of the newest few: the Sidebar's "View all".
    public static bool ShowAll { get; private set; }
    /// The starred clips' paths, for badges and the filter.
    public static HashSet<string> Favorites { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public const string FavoritesOnly = "\0favorites";
    /// How many clips there are (of the chosen game), shown or not.
    public static int Total { get; private set; }

    public static void SetShowAll(bool on, bool refresh = true)
    {
        if (ShowAll == on) return;
        ShowAll = on;
        if (refresh) Refresh();
    }
    /// The games clips were saved from, most recent first, and whether some clips aren't from any game.
    public static List<string> Games { get; private set; } = new();
    public static bool HasOther { get; private set; }
    /// Which game's clips to show: null for all, `Other` for clips without a game.
    public static string? GameFilter { get; private set; }
    public const string Other = "\0other";

    /// Renames a clip ("insane clutch.mp4"). It stays a Rewind clip (its kind and game go with it), and auto-cleanup,
    /// which only looks for Rewind's own names, leaves it alone. Returns the new path. Stop playing it first.
    public static string? Rename(ClipItem item, string name)
    {
        try
        {
            var dest = RenameFile(item, name);
            if (dest != null) Refresh();
            return dest;
        }
        catch (Exception e)
        {
            Log.Error("rename", e);
            Toast.Error("Couldn't rename the clip", e);
            return null;
        }
    }

    /// The rename itself (the self-test calls it directly): null if the name is empty or unchanged, throws if
    /// the file can't be moved.
    public static string? RenameFile(ClipItem item, string name)
    {
        var clean = string.Join("-", name.Trim().Split(System.IO.Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        var dir = System.IO.Path.GetDirectoryName(item.FilePath)!;
        var ext = System.IO.Path.GetExtension(item.FilePath);
        if (clean.Length == 0 || clean.StartsWith('.') || clean == System.IO.Path.GetFileNameWithoutExtension(item.FilePath)) return null;
        var dest = System.IO.Path.Combine(dir, clean + ext);
        for (int n = 2; File.Exists(dest); n++) dest = System.IO.Path.Combine(dir, $"{clean} {n}{ext}");
        // Noted before the move, so the file carries them: a new name can't say what kind of clip it is.
        var game = item.Game;
        bool wasRenamed = item.IsRenamed;
        ClipTags.Set(item.FilePath, ClipTags.Kind, item.Kind.ToString().ToLowerInvariant());
        if (game != null) ClipTags.Set(item.FilePath, ClipTags.Game, game);
        try { File.Move(item.FilePath, dest); }
        catch
        {
            if (!wasRenamed) ClipTags.Set(item.FilePath, ClipTags.Kind, null); // still under its Rewind name
            throw;
        }
        // Still to be recovered (Mp4Muxer.Recover): its index has to keep the same name.
        var index = item.FilePath + Mp4Muxer.JournalSuffix;
        if (File.Exists(index)) File.Move(index, dest + Mp4Muxer.JournalSuffix, overwrite: true);
        return dest;
    }

    public static void Filter(string? game)
    {
        if (GameFilter == game) return;
        GameFilter = game;
        Refresh();
    }
    public static readonly Dictionary<string, BitmapSource> Thumbs = new(StringComparer.OrdinalIgnoreCase);
    public static readonly Dictionary<string, double> Durations = new(StringComparer.OrdinalIgnoreCase);
    public static readonly Dictionary<string, (int W, int H)> Sizes = new(StringComparer.OrdinalIgnoreCase);
    /// "H.264", "HEVC", "AV1", "PNG"…
    public static readonly Dictionary<string, string> Codecs = new(StringComparer.OrdinalIgnoreCase);
    public static event Action? Changed;
    /// Clips here that share their footage with another one.
    public static Dictionary<string, ClipTwin> Twins { get; private set; } = new();
    static readonly Dictionary<string, DateTime> loaded = new(StringComparer.OrdinalIgnoreCase);
    static int generation;

    public static void RefreshIfShown()
    {
        if (OverlayController.IsVisible) Refresh();
    }

    public static void Refresh()
    {
        var dir = Settings.Shared.OutputDirectory;
        var busy = Controller.Shared.Router.Recorder?.Path;
        var prefixes = Settings.Shared.AppPrefixes.ToList();
        var filter = GameFilter;
        int limit = ShowAll ? int.MaxValue : Limit;
        var ui = System.Windows.Application.Current.Dispatcher;
        int gen = ++generation;
        // Shell thumbnails want an STA thread.
        var t = new Thread(() =>
        {
            var (found, games, other, total, favorites, twins) = Scan(dir, busy, prefixes, filter, limit);
            ui.BeginInvoke(() =>
            {
                if (gen != generation) return;
                Items = found;
                Total = total;
                Favorites = favorites;
                Twins = twins;
                Games = games;
                HasOther = other;
                if (GameFilter is { } g && g != Other && (g == FavoritesOnly ? favorites.Count == 0 : !games.Contains(g))) { GameFilter = null; Refresh(); return; } // its last clip is gone
                Changed?.Invoke();
            });
            foreach (var item in found)
            {
                if (gen != generation) return;
                lock (loaded) if (loaded.TryGetValue(item.FilePath, out var d) && d == item.Date) continue;
                var (thumb, duration, size) = Load(item);
                var codec = CodecOf(item);
                ui.BeginInvoke(() =>
                {
                    if (thumb != null) Thumbs[item.FilePath] = thumb;
                    if (codec != null) Codecs[item.FilePath] = codec;
                    if (duration is { } dur) Durations[item.FilePath] = dur;
                    if (size is { } sz) Sizes[item.FilePath] = sz;
                    lock (loaded) loaded[item.FilePath] = item.Date;
                    Changed?.Invoke();
                });
            }
        }) { IsBackground = true, Name = "Rewind clips" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    /// For --render-ui: loads a folder's clips right away instead of in the background.
    public static void LoadNow(string dir)
    {
        int total;
        (Items, Games, HasOther, total, Favorites, Twins) = Scan(dir, null, Settings.Shared.AppPrefixes, null, ShowAll ? int.MaxValue : Limit);
        Total = total;
        foreach (var item in Items)
        {
            var (thumb, duration, size) = Load(item);
            if (thumb != null) Thumbs[item.FilePath] = thumb;
            if (duration is { } d) Durations[item.FilePath] = d;
            if (size is { } s) Sizes[item.FilePath] = s;
            if (CodecOf(item) is { } c) Codecs[item.FilePath] = c;
        }
    }

    public static string? CodecOf(ClipItem item)
    {
        if (!item.IsVideo) return System.IO.Path.GetExtension(item.FilePath).TrimStart('.').ToUpperInvariant();
        try { return Mp4Reader.Open(item.FilePath).Video?.Codec.Short(); }
        catch { return null; }
    }

    /// "4m ago · 0:08 · 1600×1000 · HEVC · 11.3 MB": what's known about a clip so far.
    public static string Details(ClipItem item, bool ago = true)
    {
        var parts = new List<string>();
        if (ago) parts.Add(ClipThumb.TimeAgo(item.Date));
        if (Durations.TryGetValue(item.FilePath, out var d)) parts.Add(Format.Duration(d));
        if (Sizes.TryGetValue(item.FilePath, out var s)) parts.Add($"{s.W}×{s.H}");
        if (Codecs.TryGetValue(item.FilePath, out var c)) parts.Add(c);
        try { parts.Add(Controller.SizeText(new FileInfo(item.FilePath).Length)); } catch { }
        return string.Join(" · ", parts);
    }

    /// Shorter, for lists: length or format, codec, size and age.
    public static string RowDetails(ClipItem item)
    {
        var parts = new List<string>();
        if (Durations.TryGetValue(item.FilePath, out var d)) parts.Add(Format.Duration(d));
        if (Codecs.TryGetValue(item.FilePath, out var c)) parts.Add(c);
        try { parts.Add(Controller.SizeText(new FileInfo(item.FilePath).Length)); } catch { }
        parts.Add(ClipThumb.TimeAgo(item.Date));
        return string.Join(" · ", parts);
    }

    public static List<ClipItem> Recent(string dir, string? busy, IEnumerable<string> prefixes) => Scan(dir, busy, prefixes, null).Items;

    /// The newest clips (of one game, with `game`), and every game the folder has clips of.
    public static (List<ClipItem> Items, List<string> Games, bool HasOther, int Total, HashSet<string> Favorites, Dictionary<string, ClipTwin> Twins) Scan(string dir, string? busy, IEnumerable<string> prefixes,
                                                                                          string? game, int limit = Limit)
    {
        if (!Directory.Exists(dir)) return (new(), new(), false, 0, new(), new());
        var list = prefixes.ToList();
        var all = Directory.EnumerateFiles(dir)
            .Select(p => new FileInfo(p))
            .Where(f => (f.Attributes & FileAttributes.Hidden) == 0 &&
                        (Cleanup.IsRewindFile(f.Name, list) || ClipTags.Get(f.FullName, ClipTags.Kind) != null) &&
                        !string.Equals(f.FullName, busy, StringComparison.OrdinalIgnoreCase))
            .Select(f => new ClipItem(f.FullName, f.CreationTime))
            .OrderByDescending(c => c.Date)
            .ToList();
        var games = new List<string>();
        bool other = false;
        var gameOf = new Dictionary<ClipItem, string?>();
        foreach (var c in all)
        {
            var g = gameOf[c] = c.Game;
            if (g == null) other = true;
            else if (!games.Contains(g)) games.Add(g);
        }
        var favorites = all.Where(c => c.IsFavorite).Select(c => c.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shown = (game == null ? all : all.Where(c => game == Other ? gameOf[c] == null
            : game == FavoritesOnly ? favorites.Contains(c.FilePath) : gameOf[c] == game)).ToList();
        // View all puts favourites first; the short lists stay newest first, so a new clip is never pushed out.
        if (limit == int.MaxValue) shown = shown.OrderByDescending(c => favorites.Contains(c.FilePath)).ToList();
        var items = shown.Take(limit).ToList();
        var spans = new List<(ClipItem Item, ClipSpan Span)>();
        foreach (var c in all)
            if (ClipSpan.Parse(ClipTags.Get(c.FilePath, ClipTags.Span)) is { } span) spans.Add((c, span));
        var here = items.ToHashSet();
        var twins = new Dictionary<string, ClipTwin>(StringComparer.OrdinalIgnoreCase);
        foreach (var (c, span) in spans)
            if (here.Contains(c) && ClipTwin.Of(c, span, spans) is { } twin) twins[c.FilePath] = twin;
        return (items, games, other, shown.Count, favorites, twins);
    }

    static (BitmapSource? thumb, double? duration, (int, int)? size) Load(ClipItem item)
    {
        var thumb = ShellThumbnail(item.FilePath, 360);
        var (duration, size, _, _) = Probe(item);
        return (thumb, duration, size);
    }

    /// Length, pixel size, frame rate, and for trimmed clips how far into the file the clip starts (the frames
    /// before that are only there for the decoder), read from the file's header.
    public static (double? Duration, (int W, int H)? Size, double Fps, double LeadIn) Probe(ClipItem item)
    {
        try
        {
            if (item.IsVideo)
            {
                var v = Mp4Reader.Open(item.FilePath).Video;
                if (v == null) return (null, null, 60, 0);
                double fps = v.MediaDuration > 0 ? Math.Clamp((v.Count - 1) / v.MediaDuration, 1, 360) : 60;
                double leadIn = Math.Max(v.EditMediaTime / (double)v.Timescale - v.DelaySeconds, 0);
                return (v.PresentedDuration, (v.Width, v.Height), fps, leadIn);
            }
            var frame = BitmapDecoder.Create(new Uri(item.FilePath), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            return (null, (frame.PixelWidth, frame.PixelHeight), 0, 0);
        }
        catch { return (null, null, 60, 0); }
    }

    /// Loads one clip's thumbnail and details, for views that list clips the gallery isn't showing.
    public static void LoadSoon(ClipItem item)
    {
        if (Thumbs.ContainsKey(item.FilePath)) return;
        var ui = System.Windows.Application.Current.Dispatcher;
        var t = new Thread(() =>
        {
            var (thumb, duration, size) = Load(item);
            var codec = CodecOf(item);
            ui.BeginInvoke(() =>
            {
                if (thumb != null) Thumbs[item.FilePath] = thumb;
                if (codec != null) Codecs[item.FilePath] = codec;
                if (duration is { } d) Durations[item.FilePath] = d;
                if (size is { } s) Sizes[item.FilePath] = s;
                Changed?.Invoke();
            });
        }) { IsBackground = true, Name = "Rewind clip" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    public static void ToggleFavorite(ClipItem item)
    {
        bool on = !item.IsFavorite;
        ClipTags.Set(item.FilePath, ClipTags.Favorite, on ? "1" : null);
        if (on) { Favorites.Add(item.FilePath); Backup.Run(); } else Favorites.Remove(item.FilePath);
        Changed?.Invoke();
        Refresh();
    }

    public static void Trash(ClipItem item) => Trash(new List<ClipItem> { item });

    /// Moves clips to the Recycle Bin, with Undo on the notice.
    public static void Trash(List<ClipItem> items)
    {
        var moved = items.Select(i => i.FilePath).Where(Cleanup.Recycle).ToList();
        if (moved.Count < items.Count)
            Toast.Show("Couldn't move to the Recycle Bin", System.IO.Path.GetFileName(items.First(i => !moved.Contains(i.FilePath)).FilePath), Sym.Error, Theme.Red);
        if (moved.Count > 0)
            Toast.Show("Moved to the Recycle Bin", moved.Count == 1 ? System.IO.Path.GetFileName(moved[0]) : $"{moved.Count} clips", Sym.Trash, Theme.Gray,
                duration: 8, button: ("Undo", () =>
                {
                    int back = moved.Count(Cleanup.Restore);
                    if (back == moved.Count) Toast.Show(back == 1 ? "Clip restored" : $"{back} clips restored", null, Sym.Replay, Theme.Accent);
                    else Toast.Show("Couldn't restore everything", "Look for the clips in the Recycle Bin.", Sym.Error, Theme.Red);
                    Refresh();
                }));
        Refresh();
    }

    // MARK: Shell thumbnails (what Explorer shows)

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr bitmap); }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeSize { public int Cx, Cy; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr bindCtx, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    public static BitmapSource? ShellThumbnail(string path, int size)
    {
        try
        {
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory) < 0) return null;
            try
            {
                if (factory.GetImage(new NativeSize { Cx = size, Cy = size }, 0x1 | 0x8 /* bigger OK, thumbnail only */, out var hbmp) < 0) return null;
                try
                {
                    var img = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    img.Freeze();
                    return img;
                }
                finally { DeleteObject(hbmp); }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch { return null; }
    }
}

/// Cuts a time range out of a clip without re-encoding. Decoding has to start on a keyframe, so the new file
/// begins there and an edit list says where the clip really starts. Rewind's preview and most players honor
/// that; Windows' Photos and Media Player apps don't, and play from the keyframe.
static class ClipTrimmer
{
    /// "Replay … (trimmed).mp4", "(HEVC)", "(trimmed, H.264)", or with " 2" etc. if that exists.
    public static string OutputPath(string source, string label = "trimmed", string? extension = null)
    {
        var dir = Path.GetDirectoryName(source)!;
        var ext = extension ?? (Path.GetExtension(source) is { Length: > 0 } e ? e : ".mp4");
        var name = Path.GetFileNameWithoutExtension(source);
        var path = Path.Combine(dir, $"{name} ({label}){ext}");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{name} ({label} {n}){ext}");
        return path;
    }

    /// `start` and `end` are in seconds from the start of the clip as it's shown (edit lists applied).
    public static Task<double> TrimAsync(string source, double start, double end, string dest, int[]? audio = null,
                                         IReadOnlyDictionary<int, int>? volumes = null) =>
        Task.Run(() => Trim(source, start, end, dest, audio, volumes));

    /// `audio`: which sound tracks to keep, as from ClipAudio.Choose (null keeps them all).
    public static double Trim(string source, double start, double end, string dest, int[]? audio = null,
                              IReadOnlyDictionary<int, int>? volumes = null)
    {
        var r = Mp4Reader.Open(source);
        var v = r.Video ?? throw new RewindException("This clip has no video.");
        int fps = (int)Math.Clamp(Math.Round((v.Count - 1) / Math.Max(v.MediaDuration, 0.001)), 1, 360);
        var cfg = new CodecConfig { Codec = v.Codec, Width = v.Width, Height = v.Height, Fps = fps, Vps = v.Vps, Sps = v.Sps, Pps = v.Pps, SequenceHeader = v.SequenceHeader };
        if (!cfg.Ready || v.Count == 0)
            throw new RewindException("This clip's video can't be read.");
        if (end <= start) throw new RewindException("Choose a part to keep first.");

        // k: the keyframe decoding has to start from; f: the frame on screen at `start`; e: one past the last frame kept.
        int k = 0;
        for (int i = 0; i < v.Count && v.Presented(i) <= start + 1e-4; i++) if (v.IsSync(i)) k = i;
        int f = k;
        while (f + 1 < v.Count && v.Presented(f + 1) <= start + 1e-4) f++;
        int e = f + 1;
        while (e < v.Count && v.Presented(e) < end - 1e-4) e++;
        double t0 = v.Presented(k), shownFrom = v.Presented(f);

        using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] Read(long off, int size)
        {
            var buf = new byte[size];
            src.Position = off;
            src.ReadExactly(buf);
            return buf;
        }

        using var mp4 = new Mp4Muxer(dest, fastStart: true);
        int vt = mp4.AddVideo(cfg, editMediaTime: (long)Math.Round((shownFrom - t0) * Mp4Muxer.VideoTimescale));
        var samples = new List<(double time, int track, int size, long dts, bool sync, Func<byte[]> load)>();
        for (int i = k; i < e; i++)
        {
            var (off, size) = (v.Offsets[i], v.Sizes[i]);
            samples.Add((v.Presented(i) - t0, vt, size, (long)Math.Round((v.Presented(i) - t0) * Mp4Muxer.VideoTimescale), v.IsSync(i), () => Read(off, size)));
        }

        foreach (var a in ClipAudio.Pick(source, r, audio, end + 0.1, volumes))
        {
            if (a.Count == 0 || a.AudioConfig == null) continue;
            // Audio starts at the packet nearest the keyframe as players that ignore edit lists see them, so those
            // stay in sync too; the edit list then lines both up at the cut for the rest.
            double raw = (v.Dts[k] - v.Dts[0]) / (double)v.Timescale;
            double Raw(int j) => (a.Dts[j] - a.Dts[0]) / (double)a.Timescale;
            int j0 = 0;
            for (int j = 1; j < a.Count; j++)
                if (Math.Abs(Raw(j) - raw) < Math.Abs(Raw(j0) - raw)) j0 = j;
            long lead = (long)Math.Round((shownFrom - a.Presented(j0)) * a.Timescale);
            int at = mp4.AddAudio(a.SampleRate > 0 ? a.SampleRate : Audio.Rate, a.Channels > 0 ? a.Channels : Audio.Channels, Audio.Bitrate,
                                  a.AudioConfig, editMediaTime: Math.Max(lead, 0), delaySamples: Math.Max(-lead, 0), name: a.Name);
            double frame = Audio.AacFrame / (double)a.Timescale;
            for (int j = j0; j < a.Count && a.Presented(j) < end + frame; j++)
            {
                var (off, size, data) = (a.Offsets[j], a.Sizes[j], a.Data?[j]);
                samples.Add((Raw(j) - Raw(j0), at, size, a.Dts[j] - a.Dts[j0], true, data != null ? () => data : () => Read(off, size)));
            }
        }

        foreach (var s in samples.OrderBy(s => s.time))
            mp4.Write(s.track, s.size, s.dts, s.sync, s.load);
        mp4.Finish();
        return Math.Min(end, v.Presented(e - 1) + 1.0 / fps) - shownFrom;
    }
}

// MARK: - Views

/// Colors the clip pane and its controls are drawn in: white on the dark overlay, or a layout's own palette.
sealed record PanePalette(Color Text, Color Muted, Color Line, Color Wash, Color Bg, bool Dark)
{
    public static PanePalette Overlay => Theme.Light ? OverlayLight : OverlayDark;
    public static readonly PanePalette OverlayLight = new(Theme.Hex(0x1B1B19), Theme.Hex(0x6B6A64), Color.FromArgb(34, 0, 0, 0), Colors.Black, Theme.Hex(0xF3F1EC), false);
    public static readonly PanePalette ConsoleLight = new(Theme.Hex(0x1B1B19), Theme.Hex(0x6B6A64), Theme.Hex(0xD9D6CE), Colors.Black, Theme.Hex(0xF3F1EC), false);
    public static readonly PanePalette OverlayDark = new(Colors.White, Color.FromArgb(148, 255, 255, 255), Color.FromArgb(23, 255, 255, 255), Colors.White, Theme.PanelBase, true);
    public static readonly PanePalette Console = new(Color.FromRgb(0xEC, 0xEB, 0xE7), Theme.Hex(0x7D7E79), Theme.Hex(0x2A2B29), Colors.White, Theme.Hex(0x0F100F), true);
    public static readonly PanePalette SidebarLight = new(Theme.Hex(0x1B1B19), Theme.Hex(0x6B6A64), Theme.Hex(0xD9D6CE), Colors.Black, Theme.Hex(0xF3F1EC), false);
    public static readonly PanePalette SidebarDark = new(Theme.Hex(0xECEBE7), Theme.Hex(0x8E8D88), Theme.Hex(0x2E2D2A), Colors.White, Theme.Hex(0x171716), true);

    public Brush TextBrush => Theme.Brush(Text);
    public Brush MutedBrush => Theme.Brush(Muted);
    public Brush LineBrush => Theme.Brush(Line);
    public Brush WashBrush(double alpha) => Theme.Brush(Wash, alpha);
}

/// How a layout shows the clip pane: Split and Classic's header and thumbnails, Console's header row and
/// filmstrip, or Sidebar's details under the player and "Earlier" list. Text has the details without the list.
enum PaneStyle { Standard, Console, Sidebar, Classic, Text }

/// Plain text that acts as a button: brighter on hover.
sealed class TextLink : TextBlock
{
    public TextLink(string text, Brush brush, double size, Action action, bool underline = false, string? tip = null)
    {
        Text = text;
        Foreground = brush;
        FontFamily = Theme.Font;
        FontSize = size;
        Opacity = 0.8;
        Cursor = Cursors.Hand;
        ToolTip = tip;
        VerticalAlignment = VerticalAlignment.Center;
        if (underline) TextDecorations = System.Windows.TextDecorations.Underline;
        Background = Brushes.Transparent;
        MouseEnter += (_, _) => { if (IsEnabled) Opacity = 1; };
        MouseLeave += (_, _) => Opacity = IsEnabled ? 0.8 : 0.4;
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 0.8 : 0.4;
        MouseLeftButtonDown += (_, e) => e.Handled = true;
        MouseLeftButtonUp += (_, e) => { e.Handled = true; if (IsEnabled) action(); };
    }
}

/// The overlay's player: the selected clip (newest by default) with Trim, Explorer and Recycle Bin, and the
/// recent clips. Every layout has one, drawn in the layout's style.
sealed class ClipPane : StackPanel
{
    const string PlayHint = "Space to play or pause · ← → to step a frame";
    /// The clip selected last, so it stays selected when the overlay is rebuilt or reopened.
    static string? lastSelected;
    readonly Action close;
    readonly Size screen;
    readonly double width, reservedHeight;
    readonly double? fixedMediaHeight;
    readonly bool showsClose;
    readonly PaneStyle style;
    readonly PanePalette p;
    readonly DockPanel header = new() { LastChildFill = true };
    readonly Grid stageHost = new();
    readonly TextBlock hint;
    readonly StackPanel info = new();
    /// Console and Classic: "Mostly the same as…", under the player.
    readonly Border twinHost = new();
    readonly Panel thumbs;
    /// The game filter's place, just above the thumbnails (see GameFilterRow).
    readonly Border filterHost = new();
    /// Sidebar: "Earlier" and "View all", above the list.
    readonly DockPanel earlierHead = new() { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
    /// Sidebar: the filter, heading and scrolling list of other clips, for the overlay to put in the room left
    /// under the player.
    public FrameworkElement? SidebarEarlier { get; private set; }
    /// Sidebar's "View all".
    public Action? OnViewAll;
    /// Text shows one clip, picked in its menu: called when that clip is deleted, instead of selecting another.
    public Action? OnGone;
    /// Renaming the selected clip: its name is a text box until Enter (save) or Esc (cancel).
    bool renaming;
    public bool IsRenaming => renaming;
    // Thumbnails keep one size whatever the player size.
    readonly double gap = Theme.S(7), thumbW = Theme.S(88);
    ClipView? view;
    string? pending;

    public ClipItem? Item => view?.Item;
    public bool IsTrimming => view?.IsTrimming == true;
    public bool IsSaving => view is { IsSaving: true };
    public bool IsBusy => IsTrimming || IsSaving;
    /// Console shows the header in its own row; the other styles keep it in the pane.
    public FrameworkElement Header => header;

    /// `fixedWidth` for Console and Sidebar; otherwise Settings → Player size, kept on screen. `reservedWidth` and
    /// `reservedHeight` are the room the rest of the layout takes, so the pane always fits.
    public ClipPane(Action close, Size screen, double? fixedWidth, double reservedWidth, double reservedHeight, bool showsClose,
                    PaneStyle style = PaneStyle.Standard, PanePalette? palette = null, double? mediaHeight = null)
    {
        this.close = close;
        this.screen = screen;
        this.reservedHeight = reservedHeight;
        this.showsClose = showsClose;
        this.style = style;
        p = palette ?? PanePalette.Overlay;
        fixedMediaHeight = mediaHeight;
        width = fixedWidth ?? Math.Min(Theme.S(Settings.Shared.PlayerSize),
            Math.Max(screen.Width - reservedWidth - Theme.S(90), Theme.S(Theme.MinPlayerSize)));
        hint = Theme.Text(" ", 10, brush: p.MutedBrush);
        hint.Margin = new Thickness(0, Theme.S(10), 0, 0);
        hint.Width = width;
        thumbs = style == PaneStyle.Sidebar ? new StackPanel() : new StackPanel { Orientation = Orientation.Horizontal };
        switch (style)
        {
            case PaneStyle.Standard:
                header.Margin = new Thickness(0, 0, 0, Theme.S(10));
                thumbs.Margin = new Thickness(0, Theme.S(10), 0, 0);
                Children.Add(header);
                Children.Add(stageHost);
                Children.Add(hint);
                Children.Add(filterHost);
                Children.Add(thumbs);
                break;
            case PaneStyle.Console:
                thumbs.Margin = new Thickness(0, 18, 0, 0);
                Children.Add(stageHost);
                Children.Add(twinHost);
                Children.Add(filterHost);
                Children.Add(thumbs);
                break;
            case PaneStyle.Classic:
                header.Margin = new Thickness(0, 0, 0, Theme.S(10));
                thumbs.Margin = new Thickness(0, Theme.S(12), 0, 0);
                Children.Add(header);
                Children.Add(stageHost);
                Children.Add(twinHost);
                Children.Add(filterHost);
                Children.Add(thumbs);
                break;
            case PaneStyle.Sidebar:
            {
                Children.Add(stageHost);
                Children.Add(info);
                var earlier = new DockPanel { LastChildFill = true };
                DockPanel.SetDock(filterHost, Dock.Top);
                DockPanel.SetDock(earlierHead, Dock.Top);
                earlier.Children.Add(filterHost);
                earlier.Children.Add(earlierHead);
                earlier.Children.Add(SidebarScroll(thumbs));
                SidebarEarlier = earlier;
                break;
            }
            case PaneStyle.Text:
                Children.Add(stageHost);
                Children.Add(info);
                break;
        }
        ClipLibrary.Changed += OnLibrary;
        // While the pane is on screen, Copy's "Fitting… %" follows along.
        Loaded += (_, _) =>
        {
            ClipSharer.Changed -= RefreshChrome; ClipSharer.Changed += RefreshChrome;
            AddonStore.Changed -= RefreshChrome; AddonStore.Changed += RefreshChrome;
        };
        Unloaded += (_, _) => { ClipSharer.Changed -= RefreshChrome; AddonStore.Changed -= RefreshChrome; };
        OnLibrary();
    }

    /// Selects a clip and plays it; waits for the library if the file isn't there yet.
    public void Show(string path)
    {
        if (File.Exists(path)) Select(ItemFor(path), play: true);
        else pending = path;
    }

    static ClipItem ItemFor(string path) =>
        ClipLibrary.Items.FirstOrDefault(i => string.Equals(i.FilePath, path, StringComparison.OrdinalIgnoreCase))
        ?? new ClipItem(path, File.GetCreationTime(path));

    void OnLibrary()
    {
        if (pending != null && File.Exists(pending))
        {
            var p = pending;
            pending = null;
            Select(ItemFor(p), play: true);
        }
        // Loads the last selected (or newest) clip, paused, when nothing is selected or the selection was removed.
        else if (Item == null || (!ClipLibrary.Items.Contains(Item) && !File.Exists(Item.FilePath)))
        {
            if (style == PaneStyle.Text)
            {
                if (Item != null) OnGone?.Invoke();
                return;
            }
            var last = lastSelected != null && File.Exists(lastSelected) ? ItemFor(lastSelected) : null;
            if (last != null && Item == null) Select(last, play: false);
            else if (ClipLibrary.Items.Count > 0) Select(ClipLibrary.Items[0], play: false);
            else ShowEmpty();
        }
        else RefreshChrome();
        RebuildThumbs();
    }

    /// Like clicking a thumbnail: the selected clip plays or pauses, another one opens.
    void Select(ClipItem item, bool play)
    {
        if (Item == item)
        {
            if (play) view!.TogglePlay();
            return;
        }
        if (view is { IsSaving: true }) return; // finish converting first
        renaming = false;
        view?.Stop();
        lastSelected = item.FilePath;
        var (duration, size, _, _) = ClipLibrary.Probe(item);
        if (duration is { } d) ClipLibrary.Durations[item.FilePath] = d;
        if (size is { } sz) ClipLibrary.Sizes[item.FilePath] = sz;
        if (!ClipLibrary.Codecs.ContainsKey(item.FilePath) && ClipLibrary.CodecOf(item) is { } c) ClipLibrary.Codecs[item.FilePath] = c;
        view = new ClipView(item, width, MediaHeight(item), play, RefreshChrome, p, style);
        stageHost.Children.Clear();
        stageHost.Children.Add(view);
        RefreshChrome();
        RebuildThumbs();
    }

    void ShowEmpty()
    {
        view?.Stop();
        view = null;
        stageHost.Children.Clear();
        var message = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var icon = Icons.Make(Sym.Film, Theme.S(26), Theme.Muted);
        icon.Margin = new Thickness(0, 0, 0, Theme.S(6));
        message.Children.Add(icon);
        message.Children.Add(Theme.Text("Clips and screenshots you save show up here.", 11.5, brush: Theme.Muted));
        stageHost.Children.Add(ClipView.Stage(width, MediaHeight(null), message, p));
        RefreshChrome();
    }

    /// Height for the pane's width, following the clip's shape within a sane range.
    double MediaHeight(ClipItem? item)
    {
        if (fixedMediaHeight is { } fixedH) return fixedH - (item != null && ClipLibrary.Twins.ContainsKey(item.FilePath) ? 26 : 0); // room for twinHost
        var natural = item != null && ClipLibrary.Sizes.TryGetValue(item.FilePath, out var s) ? s : (W: 16, H: 10);
        double aspect = natural.W > 0 && natural.H > 0 ? natural.W / (double)natural.H : 1.6;
        if (style == PaneStyle.Sidebar) return Math.Min(Math.Max(width / aspect, width * 9 / 21), width * 3 / 4);
        // Room left after the rest of the layout, the pane's header, transport, hint line and thumbnails.
        double room = screen.Height - reservedHeight - Theme.S(190) - thumbW * 9 / 16;
        return Math.Max(Math.Min(Math.Min(Math.Max(width / aspect, width * 9 / 21), width * 3 / 4), room), Theme.S(140));
    }

    void RefreshChrome()
    {
        switch (style)
        {
            case PaneStyle.Console: ConsoleHeader(); break;
            case PaneStyle.Sidebar or PaneStyle.Text: SidebarInfo(); break;
            case PaneStyle.Classic: ClassicHeader(); break;
            default: StandardHeader(); break;
        }
        twinHost.Child = style is PaneStyle.Console or PaneStyle.Classic && !IsBusy ? TwinLink(8) : null;
        hint.Text = Item?.IsVideo == true && !IsBusy ? PlayHint : " ";
        if (style == PaneStyle.Classic && view != null) view.ToolTip = Item?.IsVideo == true ? PlayHint : null;
        hint.Visibility = IsBusy ? Visibility.Collapsed : Visibility.Visible;
        thumbs.Visibility = ClipLibrary.Items.Count > 0 && !(style != PaneStyle.Standard && IsBusy) ? Visibility.Visible : Visibility.Collapsed;
        earlierHead.Visibility = thumbs.Visibility == Visibility.Visible && earlierHead.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// Scrolls with the wheel, without a scroll bar taking the rows' width.
    public static ScrollViewer SidebarScroll(UIElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Focusable = false, PanningMode = PanningMode.VerticalOnly,
    };

    /// "Mostly the same as Replay 22.19.19 · Compare": opens the other clip, so the one that isn't needed can be deleted.
    TextLink? TwinLink(double top) => Item is { } item && ClipLibrary.Twins.TryGetValue(item.FilePath, out var twin)
        ? new TextLink(twin.Label + " · Compare", p.MutedBrush, 12, () => Select(twin.Other, play: true), tip: "Shows the other clip. Delete the one you don't need.")
            { Margin = new Thickness(0, top, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis }
        : null;

    void StandardHeader()
    {
        header.Children.Clear();
        var item = Item;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item != null && view != null)
        {
            if (item.IsVideo)
            {
                var trim = new Chip(view.IsWaiting ? "Saving…" : "Trim", Sym.Scissors, view.BeginTrim);
                if (view.IsTrimming || view.IsWaiting) { trim.IsEnabled = false; trim.Opacity = 0.5; }
                actions.Children.Add(trim);
            }
            actions.Children.Add(new Chip(ClipSharer.IsBusy(item.FilePath) ? $"{(int)(ClipSharer.Progress * 100)}%" : null, Sym.Copy,
                    () => ClipSharer.Copy(item.FilePath))
                { ToolTip = "Copy to paste into Discord or anywhere", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
            foreach (var a in item.IsVideo ? AddonStore.ClipAddons : Array.Empty<Addon>())
                actions.Children.Add(new Chip(AddonStore.Percent(a, item.FilePath), a.Symbol, () => AddonStore.Run(a, item.FilePath))
                    { ToolTip = $"{a.Label}: {a.Description}", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
            if (item.IsVideo)
                actions.Children.Add(new Chip(null, Sym.Camera, view.SaveFrame) { ToolTip = "Save this frame as a picture", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
            actions.Children.Add(new Chip(null, Star(item), () => ClipLibrary.ToggleFavorite(item)) { ToolTip = StarTip(item), Margin = new Thickness(Theme.S(8), 0, 0, 0) });
            actions.Children.Add(new Chip(null, Sym.Rename, BeginRename) { ToolTip = "Rename", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
            actions.Children.Add(new Chip(null, Sym.Folder, () => { var path = item.FilePath; close(); Controller.Reveal(path); })
                { ToolTip = "Show in Explorer", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
            actions.Children.Add(new Chip(null, Sym.Trash, () => Delete(item))
                { ToolTip = "Move to Recycle Bin", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
        }
        if (showsClose) actions.Children.Add(new CircleButton(Sym.Close, close) { ToolTip = "Close (Esc)", Margin = new Thickness(Theme.S(8), 0, 0, 0) });
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);

        if (item != null)
        {
            var icon = Icons.Make(item.Icon, Theme.S(13), Theme.Brush(item.Tint));
            icon.VerticalAlignment = VerticalAlignment.Center;
            icon.Margin = new Thickness(0, 0, Theme.S(8), 0);
            DockPanel.SetDock(icon, Dock.Left);
            header.Children.Add(icon);
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Theme.S(8), 0) };
            titles.Children.Add(NameOf(item, Theme.Text(item.Title, 13, FontWeights.SemiBold)));
            titles.Children.Add(Theme.Text(ClipLibrary.Details(item), 10.5, brush: Theme.Muted));
            if (TwinLink(0) is { } twin) titles.Children.Add(twin);
            header.Children.Add(titles);
        }
        else
        {
            var title = Theme.Text("Recent clips", 13, FontWeights.SemiBold);
            title.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(title);
        }
    }

    public void BeginRename()
    {
        if (Item == null || IsBusy) return;
        renaming = true;
        RefreshChrome();
    }

    void EndRename(string? text)
    {
        if (!renaming) return;
        renaming = false;
        if (text != null && Item is { } item && view != null)
        {
            // The player holds the file open; let go of it, rename, and show it again under its new name.
            view.Stop();
            view = null;
            lastSelected = null;
            var dest = ClipLibrary.Rename(item, text);
            Select(dest != null ? new ClipItem(dest, item.Date) : item, play: false);
            if (dest != null) lastSelected = dest;
            return;
        }
        RefreshChrome();
    }

    /// The clip's name, or a text box while it's being renamed.
    FrameworkElement NameOf(ClipItem item, TextBlock shown)
    {
        if (!renaming || item != Item) return shown;
        var box = new TextBox
        {
            Text = item.IsRenamed ? item.Title : item.DisplayName, FontSize = shown.FontSize, FontWeight = shown.FontWeight,
            MinWidth = Theme.S(160), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Enter to save, Esc to cancel",
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; EndRename(box.Text); }
            else if (e.Key == Key.Escape) { e.Handled = true; EndRename(null); }
        };
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return box;
    }

    void Delete(ClipItem item)
    {
        if (view is { IsSaving: true }) return;
        view?.Stop();
        lastSelected = null;
        ClipLibrary.Trash(item);
    }

    static Sym Star(ClipItem item) => ClipLibrary.Favorites.Contains(item.FilePath) ? Sym.StarFill : Sym.Star;
    static string StarTip(ClipItem item) => ClipLibrary.Favorites.Contains(item.FilePath) ? "Remove from favourites"
        : "Favourite: auto-cleanup and Free up space leave it alone";

    /// The star on a favourite's thumbnail.
    public static void Badge(Grid picture, ClipItem item)
    {
        if (!ClipLibrary.Favorites.Contains(item.FilePath)) return;
        picture.Children.Add(new Border
        {
            Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = Theme.Brush(Colors.Black, 0.6), Margin = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Child = Icons.Make(Sym.StarFill, 9, Brushes.Gold),
        });
    }

    /// Text-button actions for Console, Sidebar and Text.
    List<FrameworkElement> Links(ClipItem item, Brush brush, bool underline)
    {
        var list = new List<FrameworkElement>();
        if (item.IsVideo && view != null)
        {
            var trim = new TextLink(view.IsWaiting ? "Saving…" : "Trim", brush, 13, view.BeginTrim, underline);
            trim.IsEnabled = !view.IsTrimming && !view.IsWaiting;
            list.Add(trim);
        }
        list.Add(new TextLink(ClipSharer.ButtonTitle(item.FilePath), brush, 13, () => ClipSharer.Copy(item.FilePath), underline,
            "Copy to paste into Discord or anywhere"));
        foreach (var a in item.IsVideo ? AddonStore.ClipAddons : Array.Empty<Addon>())
            list.Add(new TextLink(AddonStore.Title(a, item.FilePath), brush, 13, () => AddonStore.Run(a, item.FilePath), underline, a.Description));
        if (item.IsVideo && view != null) list.Add(new TextLink("Save frame", brush, 13, view.SaveFrame, underline, "Save this frame as a picture"));
        list.Add(new TextLink(ClipLibrary.Favorites.Contains(item.FilePath) ? "★ Favourite" : "☆ Favourite", brush, 13, () => ClipLibrary.ToggleFavorite(item), underline, StarTip(item)));
        list.Add(new TextLink("Rename", brush, 13, BeginRename, underline) { IsEnabled = !IsBusy });
        list.Add(new TextLink("Show in Explorer", brush, 13, () => { var path = item.FilePath; close(); Controller.Reveal(path); }, underline));
        var del = new TextLink("Delete", brush, 13, () => Delete(item), underline, "Move to the Recycle Bin");
        del.IsEnabled = view is not { IsSaving: true };
        list.Add(del);
        return list;
    }

    void ConsoleHeader()
    {
        header.Children.Clear();
        header.Height = 52;
        header.Margin = new Thickness(18, 0, 18, 0);
        var item = Item;
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item != null)
            foreach (var l in Links(item, Theme.Brush(Theme.Hex(0xB5B6B1)), underline: false))
            {
                l.Margin = new Thickness(20, 0, 0, 0);
                right.Children.Add(l);
            }
        var x = new TextLink("", p.MutedBrush, 11, close, tip: "Close (Esc)") { FontFamily = Theme.Symbols, Margin = new Thickness(20, 0, 0, 0) };
        right.Children.Add(x);
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item != null)
        {
            left.Children.Add(NameOf(item, Plain(item.DisplayName, 15, p.TextBrush)));
            var d = Plain(ClipLibrary.Details(item), 12, p.MutedBrush, Theme.Mono);
            d.Margin = new Thickness(20, 0, 10, 0);
            left.Children.Add(d);
        }
        else left.Children.Add(Plain("Recent clips", 15, p.TextBrush));
        header.Children.Add(left);
    }

    /// Classic: the clip's name and details on one line, plain text actions on the right.
    void ClassicHeader()
    {
        header.Children.Clear();
        var item = Item;
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item != null && view != null)
        {
            // Square icon buttons (the shape of Classic's panels); the names are in the tooltips.
            Chip Square(string? title, Sym icon, Action action, string tip)
            {
                var b = new Chip(title, icon, action) { ToolTip = tip, CornerRadius = new CornerRadius(0), Margin = new Thickness(Theme.S(6), 0, 0, 0) };
                return b;
            }
            if (item.IsVideo)
            {
                var trim = Square(view.IsWaiting ? "Saving…" : null, Sym.Scissors, view.BeginTrim, "Trim");
                if (view.IsTrimming || view.IsWaiting) { trim.IsEnabled = false; trim.Opacity = 0.5; }
                right.Children.Add(trim);
            }
            right.Children.Add(Square(ClipSharer.IsBusy(item.FilePath) ? $"{(int)(ClipSharer.Progress * 100)}%" : null, Sym.Copy,
                () => ClipSharer.Copy(item.FilePath), "Copy to paste into Discord or anywhere"));
            foreach (var a in item.IsVideo ? AddonStore.ClipAddons : Array.Empty<Addon>())
                right.Children.Add(Square(AddonStore.Percent(a, item.FilePath), a.Symbol, () => AddonStore.Run(a, item.FilePath), $"{a.Label}: {a.Description}"));
            if (item.IsVideo) right.Children.Add(Square(null, Sym.Camera, view.SaveFrame, "Save this frame as a picture"));
            right.Children.Add(Square(null, Star(item), () => ClipLibrary.ToggleFavorite(item), StarTip(item)));
            right.Children.Add(Square(null, Sym.Rename, BeginRename, "Rename"));
            right.Children.Add(Square(null, Sym.Folder, () => { var path = item.FilePath; close(); Controller.Reveal(path); }, "Show in Explorer"));
            var del = Square(null, Sym.Trash, () => Delete(item), "Move to the Recycle Bin");
            if (view.IsSaving) { del.IsEnabled = false; del.Opacity = 0.5; }
            right.Children.Add(del);
        }
        if (showsClose)
            right.Children.Add(new TextLink("", p.TextBrush, Theme.S(9), close, tip: "Close (Esc)")
                { FontFamily = Theme.Symbols, Margin = new Thickness(Theme.S(18), 0, 0, 0) });
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(right);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item != null)
        {
            var name = Theme.Text(item.DisplayName, 12, FontWeights.SemiBold, p.TextBrush);
            name.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(NameOf(item, name));
            var d = Theme.Text(ClipLibrary.Details(item), 10, brush: p.MutedBrush);
            d.VerticalAlignment = VerticalAlignment.Center;
            d.Margin = new Thickness(Theme.S(12), 0, Theme.S(10), 0);
            left.Children.Add(d);
        }
        else left.Children.Add(Theme.Text("Gallery", 12, FontWeights.SemiBold, p.TextBrush));
        header.Children.Add(left);
    }

    void SidebarInfo()
    {
        info.Children.Clear();
        var item = Item;
        if (item == null || IsBusy) return;
        var name = Plain(item.DisplayName, 14, p.TextBrush);
        name.FontWeight = FontWeights.SemiBold;
        var shown = NameOf(item, name);
        shown.Margin = new Thickness(0, 10, 0, 0);
        info.Children.Add(shown);
        var details = Plain(ClipLibrary.Details(item), 12, p.MutedBrush, Theme.Mono);
        details.Margin = new Thickness(0, 3, 0, 0);
        info.Children.Add(details);
        if (TwinLink(3) is { } twin) info.Children.Add(twin);
        var links = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; // wraps when the Sidebar is narrow
        bool plain = style == PaneStyle.Text;
        foreach (var l in Links(item, plain ? p.TextBrush : p.MutedBrush, underline: !plain))
        {
            l.Margin = new Thickness(0, 0, 18, 4);
            links.Children.Add(l);
        }
        info.Children.Add(links);
    }

    /// "All · Roblox · Minecraft · Other": which game's clips the gallery shows. Only there once clips come from
    /// more than one game (or a filter is on). In the horizontal galleries it sits above the thumbnails.
    FrameworkElement? GameFilterRow() => FilterRow(p, width, square: style is PaneStyle.Console or PaneStyle.Classic or PaneStyle.Sidebar);

    public static FrameworkElement? FilterRow(PanePalette p, double width, bool square)
    {
        var choices = new List<(string? Value, string Label)> { (null, "All") };
        choices.AddRange(ClipLibrary.Games.Select(g => ((string?)g, g)));
        if (ClipLibrary.HasOther) choices.Add((ClipLibrary.Other, "Other"));
        if (ClipLibrary.Favorites.Count > 0) choices.Insert(1, (ClipLibrary.FavoritesOnly, "★ Favourites"));
        if (choices.Count <= 2 && ClipLibrary.GameFilter == null) return null;
        var row = new WrapPanel { Margin = new Thickness(0, Theme.S(10), 0, 0) };
        foreach (var (value, label) in choices)
        {
            bool on = ClipLibrary.GameFilter == value;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(square ? 0 : Theme.S(10)), Margin = new Thickness(0, 0, Theme.S(4), Theme.S(4)),
                Padding = new Thickness(Theme.S(8), Theme.S(2.5), Theme.S(8), Theme.S(2.5)), BorderThickness = new Thickness(1),
                Background = on ? Theme.Brush(Theme.Accent, 0.25) : p.WashBrush(0.06),
                BorderBrush = on ? Theme.Brush(Theme.Accent, 0.9) : Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = Theme.Text(label, 10.5, FontWeights.SemiBold, on ? p.TextBrush : p.MutedBrush),
                ToolTip = value == null ? "Clips from every game" : value == ClipLibrary.Other ? "Clips not from a game" : value == ClipLibrary.FavoritesOnly ? "Starred clips" : $"Only {label} clips",
            };
            var v = value;
            chip.MouseLeftButtonDown += (_, e) => e.Handled = true;
            chip.MouseLeftButtonUp += (_, e) => { e.Handled = true; ClipLibrary.Filter(v); };
            row.Children.Add(chip);
        }
        row.Width = width;
        return row;
    }

    public static TextBlock Plain(string text, double size, Brush brush, FontFamily? family = null) => new()
    {
        Text = text, FontSize = size, Foreground = brush, FontFamily = family ?? Theme.Font,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    void RebuildThumbs()
    {
        thumbs.Children.Clear();
        filterHost.Child = GameFilterRow();
        switch (style)
        {
            case PaneStyle.Console:
            {
                double w = 150, h = 94;
                int fits = Math.Max(1, (int)((width + 2) / (w + 2)));
                foreach (var item in ClipLibrary.Items.Take(fits))
                    thumbs.Children.Add(new ConsoleThumb(item, w, h, item == Item, p, i => Select(i, play: true)) { Margin = new Thickness(0, 0, 2, 0) });
                break;
            }
            case PaneStyle.Classic:
            {
                double w = Theme.S(104), h = w * 9 / 16, g = Theme.S(6);
                int fits = Math.Max(1, (int)((width + g) / (w + g)));
                foreach (var item in ClipLibrary.Items.Take(fits))
                    thumbs.Children.Add(new ConsoleThumb(item, w, h, item == Item, p, i => Select(i, play: true), mono: false) { Margin = new Thickness(0, 0, g, 0) });
                break;
            }
            case PaneStyle.Sidebar:
            {
                // As many as there's room for (the list scrolls), and "View all" when the folder has more.
                earlierHead.Children.Clear();
                var others = ClipLibrary.Items.Where(i => i != Item).ToList();
                if (others.Count == 0) break;
                int shown = others.Count + (Item != null && ClipLibrary.Items.Contains(Item) ? 1 : 0);
                if (ClipLibrary.Total > shown)
                {
                    var all = new TextLink($"View all {ClipLibrary.Total} →", p.MutedBrush, 12, () => OnViewAll?.Invoke(), underline: true);
                    DockPanel.SetDock(all, Dock.Right);
                    earlierHead.Children.Add(all);
                }
                earlierHead.Children.Add(Plain("Earlier", 12, p.MutedBrush));
                foreach (var item in others) thumbs.Children.Add(new SidebarClipRow(item, width, p, i => Select(i, play: true)));
                break;
            }
            case PaneStyle.Text: break; // the menu has them
            default:
            {
                int fits = Math.Max(1, (int)((width + gap) / (thumbW + gap)));
                foreach (var item in ClipLibrary.Items.Take(fits))
                    thumbs.Children.Add(new ClipThumb(item, thumbW, item == Item, i => Select(i, play: true))
                        { Margin = new Thickness(0, 0, gap, 0) });
                break;
            }
        }
        RefreshChrome();
    }

    public void TogglePlay() => view?.TogglePlay();
    public void Step(int frames) => view?.Step(frames);
    public void CancelTrim() => view?.CancelTrim();
    public void ConfirmTrim() => view?.ConfirmTrim();

    public void Stop()
    {
        ClipLibrary.Changed -= OnLibrary;
        view?.Stop();
    }
}

/// Console's filmstrip tile: a square-cornered thumbnail with its length, and how long ago it was saved.
sealed class ConsoleThumb : StackPanel
{
    /// `mono: false` for Classic, which uses the regular font throughout.
    public ConsoleThumb(ClipItem item, double w, double h, bool selected, PanePalette p, Action<ClipItem> open, bool mono = true)
    {
        var family = mono ? Theme.Mono : Theme.Font;
        var picture = new Grid { Width = w, Height = h, ClipToBounds = true, Background = Theme.Brush(Theme.Wash, 0.05) };
        if (ClipLibrary.Thumbs.TryGetValue(item.FilePath, out var img))
            picture.Children.Add(new Image { Source = img, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        string tag = item.IsVideo ? (ClipLibrary.Durations.TryGetValue(item.FilePath, out var d) ? Format.Duration(d) : "")
                                  : (ClipLibrary.Codecs.TryGetValue(item.FilePath, out var c) ? c : "PNG");
        if (tag.Length > 0)
            picture.Children.Add(new Border
            {
                Background = Theme.Brush(Colors.Black, 0.75), Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Child = ClipPane.Plain(tag, mono ? 11 : Theme.S(8.5), Brushes.White, family),
            });
        var frame = new Border
        {
            BorderThickness = new Thickness(2), IsHitTestVisible = false,
            BorderBrush = selected ? Theme.Brush(Theme.Accent) : Brushes.Transparent,
        };
        picture.Children.Add(frame);
        ClipPane.Badge(picture, item);
        Children.Add(picture);
        var when = ClipPane.Plain(ClipThumb.TimeAgo(item.Date), mono ? 11 : Theme.S(8.5), selected ? p.TextBrush : p.MutedBrush, family);
        when.Margin = new Thickness(0, 5, 0, 0);
        Children.Add(when);
        Width = w;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;
        ToolTip = Path.GetFileName(item.FilePath);
        MouseEnter += (_, _) => { if (!selected) frame.BorderBrush = Theme.Brush(Theme.Wash, 0.35); };
        MouseLeave += (_, _) => { if (!selected) frame.BorderBrush = Brushes.Transparent; };
        DragOut.Attach(this, item.FilePath, () => open(item));
    }
}

/// Sidebar's "View all": every clip (of the chosen game), newest first, kept up to date while it's on screen.
sealed class AllClipsList : StackPanel
{
    readonly double width;
    readonly PanePalette p;
    readonly string? selected;
    readonly Action<ClipItem> open;
    readonly Border filterHost = new();
    readonly StackPanel rows = new();
    readonly TextBlock count;

    public AllClipsList(double width, PanePalette p, string? selected, TextBlock count, Action<ClipItem> open)
    {
        this.width = width; this.p = p; this.selected = selected; this.count = count; this.open = open;
        Loaded += (_, _) => { ClipLibrary.Changed -= Fill; ClipLibrary.Changed += Fill; };
        Unloaded += (_, _) => ClipLibrary.Changed -= Fill;
        Fill();
    }

    /// The filter goes above the scrolling part, so it's handed out separately.
    public FrameworkElement Filter => filterHost;

    void Fill()
    {
        filterHost.Child = ClipPane.FilterRow(p, width, square: true);
        count.Text = ClipLibrary.Total.ToString();
        rows.Children.Clear();
        foreach (var item in ClipLibrary.Items)
            rows.Children.Add(new SidebarClipRow(item, width, p, open,
                selected: string.Equals(item.FilePath, selected, StringComparison.OrdinalIgnoreCase)));
        if (rows.Parent == null) Children.Add(rows);
    }
}

/// Sidebar's "Earlier" row: thumbnail, name and a short line of details.
sealed class SidebarClipRow : Border
{
    public SidebarClipRow(ClipItem item, double width, PanePalette p, Action<ClipItem> open, bool selected = false)
    {
        var picture = new Grid { Width = 84, Height = 52, ClipToBounds = true, Background = p.WashBrush(0.06) };
        if (ClipLibrary.Thumbs.TryGetValue(item.FilePath, out var img))
            picture.Children.Add(new Image { Source = img, Stretch = Stretch.UniformToFill });
        ClipPane.Badge(picture, item);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        var name = ClipPane.Plain(item.DisplayName, 14, p.TextBrush);
        name.FontWeight = FontWeights.SemiBold;
        texts.Children.Add(name);
        var details = ClipPane.Plain(ClipLibrary.RowDetails(item), 12, p.MutedBrush, Theme.Mono);
        details.Margin = new Thickness(0, 3, 0, 0);
        texts.Children.Add(details);
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(picture, Dock.Left);
        row.Children.Add(picture);
        row.Children.Add(texts);
        Child = row;
        Width = width;
        Padding = new Thickness(0, 8, 0, 8);
        BorderThickness = new Thickness(0, 1, 0, 0);
        BorderBrush = p.LineBrush;
        Brush rest = selected ? p.WashBrush(0.08) : Brushes.Transparent;
        Background = rest;
        Cursor = Cursors.Hand;
        ToolTip = Path.GetFileName(item.FilePath);
        MouseEnter += (_, _) => { if (!selected) Background = p.WashBrush(0.04); };
        MouseLeave += (_, _) => Background = rest;
        DragOut.Attach(this, item.FilePath, () => open(item));
    }
}

/// Text's clips: a small picture, the name and how long ago, in one or more columns. Kept up to date while on screen.
sealed class TextClips : WrapPanel
{
    readonly int columns, most;
    readonly string? selected;
    readonly Action<ClipItem> open;
    readonly Action filled;

    /// `filled` runs each time the clips are filled in, for what's shown around them.
    public TextClips(double width, int columns, int most, string? selected, Action<ClipItem> open, Action filled)
    {
        Width = width;
        this.columns = columns; this.most = most; this.selected = selected; this.open = open; this.filled = filled;
        Loaded += (_, _) => { ClipLibrary.Changed -= Fill; ClipLibrary.Changed += Fill; };
        Unloaded += (_, _) => ClipLibrary.Changed -= Fill;
        Fill();
    }

    void Fill()
    {
        Children.Clear();
        foreach (var item in ClipLibrary.Items.Take(most)) Children.Add(Row(item));
        filled();
    }

    Border Row(ClipItem item)
    {
        bool on = string.Equals(item.FilePath, selected, StringComparison.OrdinalIgnoreCase);
        double w = Theme.S(68), h = Theme.S(42);
        var picture = new Grid { Width = w, Height = h, Background = Theme.Brush(Colors.White, 0.06), Clip = new RectangleGeometry(new Rect(0, 0, w, h), 7, 7) };
        if (ClipLibrary.Thumbs.TryGetValue(item.FilePath, out var img))
            picture.Children.Add(new Image { Source = img, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        if (on) picture.Children.Add(new Border { CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(2), BorderBrush = Theme.Brush(Theme.Accent) });
        ClipPane.Badge(picture, item);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        texts.Children.Add(Theme.Text(item.DisplayName, 11, FontWeights.Medium));
        texts.Children.Add(Theme.Text(ClipThumb.TimeAgo(item.Date), 10, brush: Theme.Muted));
        var row = new DockPanel();
        DockPanel.SetDock(picture, Dock.Left);
        row.Children.Add(picture);
        row.Children.Add(texts);
        var box = new Border
        {
            Child = row, Width = Math.Floor(Width / columns), Padding = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent,
            Cursor = Cursors.Hand, Opacity = on ? 1 : 0.85, ToolTip = Path.GetFileName(item.FilePath),
        };
        box.MouseEnter += (_, _) => box.Opacity = 1;
        box.MouseLeave += (_, _) => box.Opacity = on ? 1 : 0.85;
        DragOut.Attach(box, item.FilePath, () => open(item));
        return box;
    }
}

sealed class ClipThumb : StackPanel
{
    public ClipThumb(ClipItem item, double width, bool selected, Action<ClipItem> open)
    {
        double height = width * 9 / 16;
        var radius = new CornerRadius(Theme.S(7));
        var picture = new Grid { Width = width, Height = height, ClipToBounds = true };
        picture.Clip = new RectangleGeometry(new Rect(0, 0, width, height), radius.TopLeft, radius.TopLeft);
        picture.Children.Add(new Border { Background = Theme.Brush(Theme.Wash, 0.06) });
        if (ClipLibrary.Thumbs.TryGetValue(item.FilePath, out var img))
            picture.Children.Add(new Image { Source = img, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        else
            picture.Children.Add(Icons.Make(item.Icon, Theme.S(14), Theme.Muted));
        var hoverShade = new Border { Background = Theme.Brush(Colors.Black, 0.3), Visibility = Visibility.Collapsed };
        hoverShade.Child = Icons.Make(item.IsVideo ? Sym.Play : Sym.Eye, Theme.S(14), Brushes.White);
        picture.Children.Add(hoverShade);
        picture.Children.Add(new Border
        {
            Width = Theme.S(14), Height = Theme.S(14), CornerRadius = new CornerRadius(Theme.S(7)), Background = Theme.Brush(Colors.Black, 0.55),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(Theme.S(3)),
            Child = Icons.Make(item.Icon, Theme.S(7.5), Theme.Brush(item.Tint)),
        });
        if (ClipLibrary.Durations.TryGetValue(item.FilePath, out var dur))
            picture.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(Theme.S(7)), Background = Theme.Brush(Colors.Black, 0.6), Padding = new Thickness(Theme.S(3.5), Theme.S(1), Theme.S(3.5), Theme.S(1)),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(Theme.S(3)),
                Child = Theme.Text(Format.Duration(dur), 8, FontWeights.Bold, Brushes.White, Theme.Mono),
            });
        ClipPane.Badge(picture, item);
        Brush idle = selected ? Theme.Brush(item.Tint) : Theme.Line;
        var frame = new Border { CornerRadius = radius, BorderThickness = new Thickness(selected ? Theme.S(1.5) : 1), BorderBrush = idle, IsHitTestVisible = false };
        var tile = new Grid();
        tile.Children.Add(picture);
        tile.Children.Add(frame);
        Children.Add(tile);
        var when = Theme.Text(TimeAgo(item.Date), 9.5, brush: selected ? Theme.InkBrush : Theme.Muted);
        when.Margin = new Thickness(0, Theme.S(4), 0, 0);
        Children.Add(when);

        Width = width;
        Cursor = Cursors.Hand;
        ToolTip = Path.GetFileName(item.FilePath);
        Background = Brushes.Transparent;
        MouseEnter += (_, _) => { if (!selected) { hoverShade.Visibility = Visibility.Visible; frame.BorderBrush = Theme.Brush(item.Tint, 0.6); } };
        MouseLeave += (_, _) => { hoverShade.Visibility = Visibility.Collapsed; frame.BorderBrush = idle; };
        DragOut.Attach(this, item.FilePath, () => open(item));
    }

    public static string TimeAgo(DateTime date)
    {
        var s = (DateTime.Now - date).TotalSeconds;
        if (s < 60) return "Just now";
        if (s < 3600) return $"{(int)(s / 60)}m ago";
        if (s < 86400) return $"{(int)(s / 3600)}h ago";
        return $"{(int)(s / 86400)}d ago";
    }
}

/// One clip in the pane: the video with play, frame steps, a timeline and trimming, or a screenshot.
sealed class ClipView : StackPanel
{
    public ClipItem Item { get; }
    public bool IsTrimming { get; private set; }
    public bool IsSaving { get; private set; }
    readonly Action changed;
    readonly bool autoplay;
    readonly PanePalette p;
    readonly Image? picture;
    readonly TimelineBar? timeline;
    readonly TextBlock? clock;
    readonly StackPanel? trimButtons;
    readonly Chip? confirmButton;
    readonly CircleButton? playButton;
    readonly SaveAsRow? saveAs;
    readonly DispatcherTimer ticker = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly double mediaW, mediaH, fps = 60, leadIn;
    ClipPlayer? player;
    SoundPreview? preview;

    /// Blurring or converting a clip. It goes on when the overlay closes, so any video that's open shows it, with a button to stop it.
    sealed class Job(string doing)
    {
        public readonly string Doing = doing;
        public readonly CancellationTokenSource Stop = new();
        public double Done;
    }
    static Job? job;
    static event Action? JobChanged;
    bool showsJob;
    /// One clip is saved at a time.
    public bool IsWaiting => IsSaving || job != null;

    void ShowJob()
    {
        if (job is { } now)
        {
            saveAs!.ShowProgress(now.Doing, now.Done, now.Stop.Cancel);
            saveAs.Visibility = Visibility.Visible;
        }
        else if (showsJob) saveAs!.Visibility = Visibility.Collapsed;
        if (showsJob == (job != null)) return;
        showsJob = job != null;
        changed();
    }

    InputTrack? inputs;
    bool playing, stopped;

    /// The black rounded frame media sits in (square-cornered in Console and Sidebar).
    public static Grid Stage(double w, double h, UIElement content, PanePalette? palette = null)
    {
        double r = palette == null || palette == PanePalette.Overlay ? Theme.S(12) : 0;
        var stage = new Grid { Width = w, Height = h, Background = Brushes.Black };
        stage.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        stage.Children.Add(content);
        return new Grid { Children = { stage, new Border { Width = w, Height = h, CornerRadius = new CornerRadius(r), BorderThickness = new Thickness(1), BorderBrush = Theme.Line, IsHitTestVisible = false } } };
    }

    public ClipView(ClipItem item, double w, double h, bool autoplay, Action changed, PanePalette? palette = null,
                    PaneStyle style = PaneStyle.Standard)
    {
        Item = item;
        this.changed = changed;
        this.autoplay = autoplay;
        p = palette ?? PanePalette.Overlay;
        mediaW = w;
        mediaH = h;
        var (_, _, probedFps, probedLeadIn) = ClipLibrary.Probe(item);
        if (probedFps > 0) fps = probedFps;
        leadIn = probedLeadIn;

        if (!item.IsVideo)
        {
            var image = new Image { Stretch = Stretch.Uniform };
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(item.FilePath);
                bmp.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked (it may be moved to the bin)
                bmp.DecodePixelWidth = (int)Math.Min(w * 2, 3840);
                bmp.EndInit();
                bmp.Freeze();
                image.Source = bmp;
            }
            catch { }
            Children.Add(Stage(w, h, image, p));
            return;
        }

        // Until the first frame arrives, Explorer's thumbnail stands in for it.
        picture = new Image { Stretch = Stretch.Uniform, Source = ClipLibrary.Thumbs.TryGetValue(item.FilePath, out var thumb) ? thumb : null };
        var stage = Stage(w, h, picture, p);
        stage.Cursor = Cursors.Hand;
        stage.MouseLeftButtonUp += (_, e) => { e.Handled = true; TogglePlay(); };
        stage.MouseLeftButtonDown += (_, e) => e.Handled = true;
        Children.Add(stage);

        timeline = new TimelineBar(p) { Height = Theme.S(24), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Theme.S(10), 0, Theme.S(10), 0),
            Marks = ClipMarks.Parse(ClipTags.Get(item.FilePath, ClipTags.Marks)) };
        if (timeline.Marks != null) timeline.ToolTip = "Highlighted: the replays you saved. Click the start of one to jump to it.";
        timeline.Seek += t => { Pause(); if (player != null) player.Position = t; UpdateClock(); };
        playButton = new CircleButton(Sym.Play, TogglePlay, p) { ToolTip = "Play or pause (Space)" };
        var stepBack = new CircleButton(Sym.StepBack, () => Step(-1), p) { ToolTip = "Back a frame (←)", Margin = new Thickness(Theme.S(6), 0, 0, 0) };
        var stepFwd = new CircleButton(Sym.StepForward, () => Step(1), p) { ToolTip = "Forward a frame (→)", Margin = new Thickness(Theme.S(6), 0, 0, 0) };
        clock = Theme.Text("0:00", 10.5, FontWeights.SemiBold, p.MutedBrush, Theme.Mono);
        clock.VerticalAlignment = VerticalAlignment.Center;
        trimButtons = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(Theme.S(10), 0, 0, 0) };
        confirmButton = new Chip("Trim", Sym.Scissors, ConfirmTrim, p) { Margin = new Thickness(0, 0, Theme.S(6), 0), ToolTip = "Save the part between the handles (Enter)" };
        trimButtons.Children.Add(confirmButton);
        trimButtons.Children.Add(new Chip("Cancel", Sym.Close, CancelTrim, p) { ToolTip = "Cancel (Esc)" });
        var transport = new DockPanel { Margin = new Thickness(0, Theme.S(8), 0, 0), Width = w };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(playButton); left.Children.Add(stepBack); left.Children.Add(stepFwd);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(clock); right.Children.Add(trimButtons);
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        transport.Children.Add(left);
        transport.Children.Add(right);
        transport.Children.Add(timeline);
        Children.Add(transport);

        saveAs = new SaveAsRow(w, p, UpdateConfirm, square: style is not (PaneStyle.Standard or PaneStyle.Text)) { Visibility = Visibility.Collapsed, Margin = new Thickness(0, Theme.S(8), 0, 0) };
        Children.Add(saveAs);

        ticker.Tick += (_, _) => UpdateClock();
        Loaded += (_, _) => { if (!stopped) { JobChanged -= ShowJob; JobChanged += ShowJob; ShowJob(); } StartPlayer(); };
        Unloaded += (_, _) => Stop();
    }

    void UpdateConfirm()
    {
        if (confirmButton == null) return;
        confirmButton.Label = Settings.Shared.ExportAddon is { } a ? "Save " + a.Label : Settings.Shared.ExportFormat == ExportFormat.Original ? "Trim" : "Convert";
        PreviewSounds();
    }

    void StartPlayer()
    {
        if (player != null || stopped) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double? length = ClipLibrary.Durations.TryGetValue(Item.FilePath, out var d) ? d : null;
        try { player = new ClipPlayer(Item.FilePath, (int)(mediaW * dpi.DpiScaleX), (int)(mediaH * dpi.DpiScaleY), leadIn, length); }
        catch (Exception e)
        {
            Log.Error("clip player", e);
            ShowProblem("Couldn't play this clip. Show it in Explorer to open it in another player.");
            return;
        }
        player.Opened += () =>
        {
            picture!.Source = player.Frame;
            timeline!.Duration = player.Duration;
            if (autoplay) Play();
            else player.Position = 0; // shows the first frame, paused
        };
        player.Ended += () => { playing = false; UpdatePlayButton(); };
        player.Failed += ShowProblem;
        CompositionTarget.Rendering += OnRendering;
        ticker.Start();
    }

    void OnRendering(object? sender, EventArgs e)
    {
        if (player == null) return;
        player.Update();
        if (!IsTrimming) return;
        // Playing while trimming goes round the part that's kept.
        if (playing && player.Position >= timeline!.TrimEnd - 0.02) player.Position = timeline.TrimStart;
        preview?.At(player.Position, playing);
    }

    public void SaveFrame()
    {
        if (player == null) return;
        Pause();
        FrameSaver.Save(Item, player.Position);
    }

    /// Plays the sounds that are switched on at their volumes, like the saved clip will.
    void PreviewSounds()
    {
        if (player == null || saveAs == null) return;
        var choice = IsTrimming ? saveAs.AudioChoice : null;
        if (choice != null && preview == null && player.Duration <= SoundPreview.MaxSeconds) preview = new SoundPreview(Item.FilePath);
        var volumes = saveAs.Volumes;
        preview?.Choose((choice ?? Array.Empty<int>()).ToDictionary(t => t, t => volumes.GetValueOrDefault(t, 100) / 100f));
        player.Muted = choice != null && preview != null;
    }

    void ShowProblem(string message)
    {
        if (picture?.Parent is not Grid stage) return;
        var text = Theme.Text(message, 12, brush: Theme.Muted);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextAlignment = TextAlignment.Center;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new Thickness(Theme.S(30));
        stage.Children.Add(text);
    }

    public void TogglePlay() { if (playing) Pause(); else Play(); }

    void Play()
    {
        if (player == null) return;
        if (IsTrimming && (player.Position < timeline!.TrimStart || player.Position >= timeline.TrimEnd - 0.05)) player.Position = timeline.TrimStart;
        if (player.Duration > 0 && player.Position >= player.Duration - 0.05) player.Position = 0;
        player.Play();
        playing = true;
        UpdatePlayButton();
    }

    void Pause()
    {
        if (player == null) return;
        player.Pause();
        playing = false;
        UpdatePlayButton();
    }

    public void Step(int frames)
    {
        if (player == null) return;
        Pause();
        player.Step(frames, fps);
        UpdateClock();
    }

    void UpdatePlayButton()
    {
        if (playButton == null) return;
        playButton.Child = Icons.Make(playing ? Sym.Pause : Sym.Play, Theme.S(10), p.TextBrush);
    }

    void UpdateClock()
    {
        if (player == null || timeline == null || clock == null) return;
        double pos = player.Position;
        timeline.Position = pos;
        clock.Text = IsTrimming
            ? $"{Format.Duration(timeline.TrimEnd - timeline.TrimStart)} kept"
            : $"{Format.Duration(pos)} / {Format.Duration(timeline.Duration)}";
    }

    public void Stop()
    {
        stopped = true;
        JobChanged -= ShowJob;
        ticker.Stop();
        CompositionTarget.Rendering -= OnRendering;
        preview?.Dispose();
        preview = null;
        player?.Dispose();
        player = null;
    }

    // MARK: Trimming

    public void BeginTrim()
    {
        if (player == null || timeline == null || IsWaiting || IsTrimming || timeline.Duration <= 0) return;
        Pause();
        IsTrimming = true;
        timeline.BeginTrim();
        trimButtons!.Visibility = Visibility.Visible;
        List<ClipSound> sounds;
        try { sounds = ClipAudio.Sources(Mp4Reader.Open(Item.FilePath)); }
        catch (Exception e) { Log.Error("clip sounds", e); sounds = new(); }
        inputs = InputTrack.Parse(ClipTags.Get(Item.FilePath, ClipTags.Inputs));
        saveAs!.ShowSounds(sounds, hasKeys: inputs != null);
        saveAs.ShowChoices();
        saveAs.Visibility = Visibility.Visible;
        UpdateConfirm();
        UpdateClock();
        changed();
    }

    public void CancelTrim()
    {
        if (!IsTrimming) return;
        IsTrimming = false;
        Pause();
        preview?.Dispose();
        preview = null;
        PreviewSounds();
        timeline!.EndTrim();
        trimButtons!.Visibility = Visibility.Collapsed;
        saveAs!.Visibility = Visibility.Collapsed;
        UpdateClock();
        changed();
    }

    public async void ConfirmTrim()
    {
        if (!IsTrimming || timeline == null) return;
        double start = timeline.TrimStart, end = timeline.TrimEnd, duration = timeline.Duration;
        var s = Settings.Shared;
        var format = s.ExportFormat;
        var addon = s.ExportAddon;
        int quality = s.ExportQuality;
        int[]? audio = saveAs!.AudioChoice;
        var volumes = saveAs.Volumes;
        var keys = saveAs.DrawKeys && addon == null && inputs != null ? new InputOverlay(inputs, s.InputKeys, s.InputPlace) : null;
        var blur = s.Blur && SaveAsRow.AddBlur && F0eBlur.Installed && addon == null ? s.BlurNow : null;
        string doing = addon != null ? addon.Name : blur != null ? "Blurring" : keys != null ? "Drawing your keys" : $"Converting to {format.Label()}";
        bool sound = audio is not { Length: 0 };
        string with = audio is { Length: > 0 } ? " with " + saveAs.ChosenNames : sound ? "" : " without sound";
        CancelTrim();
        IsSaving = true;
        var source = Item.FilePath;
        long before = 0;
        try { before = new FileInfo(source).Length; } catch { }
        Job? mine = null;
        if (addon != null)
        {
            saveAs!.ShowProgress(doing, 0);
            saveAs.Visibility = Visibility.Visible;
        }
        else if (format != ExportFormat.Original || keys != null || blur != null)
        {
            job = mine = new Job(doing);
            JobChanged?.Invoke();
        }
        changed();
        try
        {
            if (addon != null)
            {
                var dest = ClipTrimmer.OutputPath(source, addon.Label, "." + addon.Extension);
                await Task.Run(() => AddonProgram.Run(addon, source, start, end, dest, pr => Dispatcher.BeginInvoke(() => saveAs?.ShowProgress(doing, pr))));
                AddonStore.Saved(addon, dest);
                ClipLibrary.Refresh();
                Finish();
            }
            else if (format == ExportFormat.Original && keys == null && blur == null)
            {
                var dest = ClipTrimmer.OutputPath(source, sound ? "trimmed" : "trimmed, no sound");
                double length = await ClipTrimmer.TrimAsync(source, start, end, dest, audio, volumes);
                ClipTags.Copy(source, dest, (start, end));
                ClipLibrary.Refresh();
                Toast.Show("Trimmed clip saved" + with, $"{Format.Duration(length)} · {Path.GetFileName(dest)}", Sym.Scissors, Theme.Accent,
                    onClick: () => OverlayController.Show(dest));
                Finish();
                OverlayController.Show(dest);
            }
            else
            {
                bool whole = start < 0.05 && end > duration - 0.05;
                // Changing the picture means re-encoding: "Original" keeps the clip's own format and bitrate.
                bool original = format == ExportFormat.Original;
                if (original)
                {
                    format = await Task.Run(() => Mp4Reader.Open(source).Video?.Codec) switch { VideoCodec.Hevc => ExportFormat.Hevc, VideoCodec.Av1 => ExportFormat.Av1, _ => ExportFormat.H264 };
                    quality = 100;
                }
                var added = string.Join(", ", new[] { keys != null ? "keys" : null, blur != null ? "blur" : null }.OfType<string>());
                var dest = added == "" ? ClipConverter.OutputPath(source, format, whole, sound)
                    : ClipTrimmer.OutputPath(source, (whole ? "" : "trimmed, ") + (original ? "" : format.Label() + ", ") + added);
                var ui = Dispatcher;
                await ClipConverter.ConvertAsync(source, start, end, format, quality, dest,
                    pr => ui.BeginInvoke(() => { mine!.Done = pr; if (job == mine) JobChanged?.Invoke(); }), audio, volumes, keys, blur, mine!.Stop.Token);
                ClipTags.Copy(source, dest, (start, end), inputs: keys == null && (blur?.Speed ?? 1) == 1);
                if (blur != null && blur.Speed != 1) ClipTags.Set(dest, ClipTags.Marks, null); // their times are off now
                ClipLibrary.Refresh();
                long after = 0;
                try { after = new FileInfo(dest).Length; } catch { }
                Toast.Show($"Saved as {format.Label()}{with}", $"{Controller.SizeText(after)} (was {Controller.SizeText(before)}) · {Path.GetFileName(dest)}",
                    Sym.Sync, Theme.Accent, onClick: () => OverlayController.Show(dest));
                Finish();
                OverlayController.Show(dest);
            }
        }
        catch (OperationCanceledException) when (mine?.Stop.IsCancellationRequested == true) { Finish(); }
        catch (Exception e)
        {
            Log.Error(addon != null ? "add-on " + addon.Id : format == ExportFormat.Original ? "trim" : "convert", e);
            Toast.Error(addon != null ? $"{addon.Name} didn't work" : format == ExportFormat.Original ? "Couldn't trim the clip" : "Couldn't convert the clip", e);
            Finish();
        }

        void Finish()
        {
            if (!IsSaving) return;
            IsSaving = false;
            if (mine != null) { job = null; JobChanged?.Invoke(); }
            if (saveAs != null) saveAs.Visibility = Visibility.Collapsed;
            changed();
        }
    }
}

/// Under the player while trimming: what to save the trimmed part as, and how hard to compress it. While
/// converting, a progress bar.
sealed class SaveAsRow : StackPanel
{
    readonly Settings s = Settings.Shared;
    readonly PanePalette p;
    readonly Action changed;
    readonly WrapPanel choices = new();
    readonly StackPanel formats = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(Theme.S(8), 0, Theme.S(12), 0) };
    readonly StackPanel qualityRow = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    readonly QualitySlider slider;
    readonly TextBlock word, note;
    readonly Grid progress = new();
    readonly Border bar, fill;
    readonly TextBlock progressText;
    readonly Chip stopButton;
    Action? stop;

    // Which of the clip's sounds go into the saved part. Each new trim starts with the clip's sound as it is.
    readonly DockPanel soundRow = new() { LastChildFill = true, Margin = new Thickness(0, 0, 0, Theme.S(7)) };
    readonly WrapPanel soundChips = new();
    readonly StackPanel volumeRows = new();
    readonly Dictionary<int, int> volumes = new();
    readonly StackPanel keysRow = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, Theme.S(6)) };
    bool hasKeys;
    /// Draw the noted keys and clicks on what's saved.
    public bool DrawKeys { get; private set; }
    readonly WrapPanel blurRow = new() { Margin = new Thickness(0, 0, 0, Theme.S(6)) };
    /// Blur what's saved (Settings → Add-ons → Motion blur). Remembered while Rewind is open.
    public static bool AddBlur { get; private set; }
    readonly TextBlock soundNote;
    List<ClipSound> sounds = new();
    readonly HashSet<int> soundsOn = new();
    readonly bool square;

    /// The tracks to save (see ClipAudio.Choose): null keeps the clip's sound as it is.
    public int[]? AudioChoice => sounds.Count == 0 ? null : ClipAudio.Choose(sounds, soundsOn, volumes);
    /// Percent per sound track (100 when missing), as it is now.
    public Dictionary<int, int> Volumes => new(volumes);
    public string ChosenNames => string.Join(" + ", sounds.Where(x => soundsOn.Contains(x.Track)).Select(x => x.Name));

    /// `square`: square corners, for the layouts whose panels are square (Console, Sidebar, Classic).
    public SaveAsRow(double width, PanePalette palette, Action changed, bool square = false)
    {
        p = palette;
        this.changed = changed;
        this.square = square;
        Width = width;
        var label = RowLabel("Save as");
        var first = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, Theme.S(6)) };
        first.Children.Add(label);
        first.Children.Add(formats);
        formats.Margin = new Thickness(0, 0, Theme.S(12), 0);

        var soundLabel = RowLabel("Sound");
        soundLabel.VerticalAlignment = VerticalAlignment.Top;
        soundLabel.Margin = new Thickness(0, Theme.S(5), 0, 0);
        DockPanel.SetDock(soundLabel, Dock.Left);
        soundRow.Children.Add(soundLabel);
        soundNote = Theme.Text("", 9.5, brush: p.MutedBrush);
        soundNote.VerticalAlignment = VerticalAlignment.Center;
        soundNote.Margin = new Thickness(Theme.S(4), 0, 0, Theme.S(4));
        soundRow.Children.Add(soundChips);
        Children.Add(soundRow);
        Children.Add(volumeRows);
        Children.Add(keysRow);
        Children.Add(blurRow);
        choices.Children.Add(first);
        slider = new QualitySlider(p) { Width = Theme.S(140), Height = Theme.S(20), VerticalAlignment = VerticalAlignment.Center };
        slider.Changed += v => { s.ExportQuality = v; ShowWord(); };
        word = Theme.Text("", 10.5, FontWeights.SemiBold, p.TextBrush);
        word.VerticalAlignment = VerticalAlignment.Center;
        word.Margin = new Thickness(Theme.S(8), 0, 0, 0);
        qualityRow.Children.Add(slider);
        qualityRow.Children.Add(word);
        qualityRow.Margin = new Thickness(0, 0, 0, Theme.S(6));
        choices.Children.Add(qualityRow);
        note = Theme.Text("", 9.5, brush: p.MutedBrush);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextTrimming = TextTrimming.None;

        fill = new Border { Background = Theme.Brush(Theme.Accent), CornerRadius = new CornerRadius(Theme.S(2)), HorizontalAlignment = HorizontalAlignment.Left };
        bar = new Border { Height = Theme.S(4), CornerRadius = new CornerRadius(Theme.S(2)), Background = p.WashBrush(0.12), Child = fill, VerticalAlignment = VerticalAlignment.Center };
        progressText = Theme.Text("", 10.5, brush: p.MutedBrush, family: Theme.Mono);
        progressText.HorizontalAlignment = HorizontalAlignment.Right;
        progress.ColumnDefinitions.Add(new ColumnDefinition());
        progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progressText.Margin = new Thickness(Theme.S(10), 0, 0, 0);
        Grid.SetColumn(progressText, 1);
        progress.Children.Add(bar);
        progress.Children.Add(progressText);
        stopButton = new Chip("Stop", Sym.Close, () => stop?.Invoke(), p) { ToolTip = "Stop without saving. The original clip stays as it is.", Margin = new Thickness(Theme.S(10), 0, 0, 0) };
        progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(stopButton, 2);
        progress.Children.Add(stopButton);

        Children.Add(choices);
        Children.Add(note);
        Children.Add(progress);
        ShowChoices();
    }

    /// "Sound" and "Save as" are as wide as each other, so the chips after them line up.
    TextBlock RowLabel(string text)
    {
        var t = Theme.Text(text, 10.5, FontWeights.SemiBold, p.MutedBrush);
        t.VerticalAlignment = VerticalAlignment.Center;
        t.Width = Theme.S(52);
        return t;
    }

    CornerRadius Round(double r) => new(square ? 0 : Theme.S(r));

    /// A new trim: the clip's sounds, the ones in its own mix switched on, and Keys if some were noted.
    public void ShowSounds(List<ClipSound> list, bool hasKeys)
    {
        this.hasKeys = hasKeys;
        DrawKeys = false;
        sounds = list;
        soundsOn.Clear();
        volumes.Clear();
        foreach (var x in list) if (x.On) soundsOn.Add(x.Track);
        ShowSoundChips();
    }

    void ShowSoundChips()
    {
        soundRow.Visibility = sounds.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        soundChips.Children.Clear();
        foreach (var x in sounds)
        {
            bool on = soundsOn.Contains(x.Track);
            var ink = on ? p.TextBrush : p.MutedBrush;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = Icons.Make(x.IsMic ? (on ? Sym.Mic : Sym.MicOff) : (on ? Sym.Volume : Sym.Mute), Theme.S(10.5), on ? Theme.Brush(Theme.Accent) : p.MutedBrush);
            icon.Margin = new Thickness(0, 0, Theme.S(5), 0);
            row.Children.Add(icon);
            var name = Theme.Text(x.Name, 10, FontWeights.SemiBold, ink);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.MaxWidth = Theme.S(120);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            if (!on) name.TextDecorations = TextDecorations.Strikethrough;
            row.Children.Add(name);
            var chip = new Border
            {
                CornerRadius = Round(10), Padding = new Thickness(Theme.S(7), Theme.S(3), Theme.S(8), Theme.S(3)),
                Margin = new Thickness(0, 0, Theme.S(4), Theme.S(4)), BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
                Background = on ? Theme.Brush(Theme.Accent, 0.22) : p.WashBrush(0.04),
                BorderBrush = on ? Theme.Brush(Theme.Accent, 0.9) : p.LineBrush,
                Child = row,
                ToolTip = on ? $"Leave {x.Name} out of the saved clip" : $"Put {x.Name} in the saved clip",
            };
            var idle = chip.Background;
            chip.MouseEnter += (_, _) => chip.Background = on ? Theme.Brush(Theme.Accent, 0.32) : p.WashBrush(0.1);
            chip.MouseLeave += (_, _) => chip.Background = idle;
            int track = x.Track;
            chip.MouseLeftButtonDown += (_, e) => e.Handled = true;
            chip.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (!soundsOn.Remove(track)) soundsOn.Add(track);
                ShowSoundChips();
                changed();
            };
            soundChips.Children.Add(chip);
        }
        ShowSoundNote();
        soundChips.Children.Add(soundNote);
        ShowVolumes();
    }

    void ShowSoundNote()
    {
        var choice = AudioChoice;
        soundNote.Text = choice == null ? "as recorded" : choice.Length == 0 ? "no sound"
            : choice.Any(t => volumes.GetValueOrDefault(t, 100) != 100) ? "volume changed"
            : choice.Length == 1 ? "only this" : "mixed when saved";
    }

    /// One slider per switched-on sound: how loud it is in the saved clip, 0 to 200%, snapping to 100.
    void ShowVolumes()
    {
        volumeRows.Visibility = soundRow.Visibility;
        volumeRows.Children.Clear();
        foreach (var x in sounds.Where(x => soundsOn.Contains(x.Track)))
        {
            int track = x.Track, value = volumes.GetValueOrDefault(track, 100);
            var name = RowLabel(x.Name);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var percent = Theme.Text($"{value}%", 10.5, FontWeights.SemiBold, p.TextBrush);
            percent.VerticalAlignment = VerticalAlignment.Center;
            percent.Margin = new Thickness(Theme.S(8), 0, 0, 0);
            // The quality slider runs 0 to 100, so half of the volume.
            var bar = new QualitySlider(p) { Width = Theme.S(140), Height = Theme.S(20), Value = value / 2, ToolTip = $"How loud {x.Name} is in the saved clip" };
            bar.Changed += v =>
            {
                int to = (int)Math.Round(v * 2 / 5.0) * 5;
                if (Math.Abs(to - 100) <= 5) to = 100;
                volumes[track] = to;
                bar.Value = to / 2;
                percent.Text = $"{to}%";
                ShowSoundNote();
                changed();
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, Theme.S(4)) };
            row.Children.Add(name);
            row.Children.Add(bar);
            row.Children.Add(percent);
            volumeRows.Children.Add(row);
        }
    }

    public void ShowChoices()
    {
        choices.Visibility = note.Visibility = Visibility.Visible;
        var addon = s.ExportAddon; // it gets the clip as it is
        soundRow.Visibility = volumeRows.Visibility = sounds.Count == 0 || addon != null ? Visibility.Collapsed : Visibility.Visible;
        keysRow.Visibility = hasKeys && addon == null ? Visibility.Visible : Visibility.Collapsed;
        progress.Visibility = Visibility.Collapsed;
        formats.Children.Clear();
        foreach (var f in AddonStore.Formats)
        {
            var choice = f;
            Pill(formats, f.Label(), addon == null && s.ExportFormat == f, f == ExportFormat.Original ? "Keep the original video, no re-encoding"
                : f == ExportFormat.Av1 && !VideoEncoder.HasHardwareEncoder(VideoCodec.Av1) ? "This PC can't encode AV1. " + ClipConverter.Av1Needs
                : $"Re-encode as {f.Label()}", () => s.ExportFormat = choice);
        }
        foreach (var a in AddonStore.TrimAddons) Pill(formats, a.Label, addon == a, a.Description, () => s.ExportAddon = a);
        keysRow.Children.Clear();
        keysRow.Children.Add(RowLabel("Keys"));
        Pill(keysRow, "Show keys and clicks", DrawKeys, "Draws the keys and mouse buttons you pressed on the saved clip", () => DrawKeys = !DrawKeys);
        blurRow.Visibility = s.Blur && addon == null ? Visibility.Visible : Visibility.Collapsed;
        blurRow.Children.Clear();
        blurRow.Children.Add(RowLabel("Blur"));
        Pill(blurRow, "Motion blur", AddBlur, "Blurs what moves in the saved clip. Change its presets in Settings, Add-ons", () => AddBlur = !AddBlur);
        if (s.Blur && AddBlur)
            foreach (var preset in s.BlurPresets)
                Pill(blurRow, preset.Name, s.BlurNow == preset, "Use this blur preset", () => s.PickBlur(preset.Name));

        void Pill(Panel row, string label, bool on, string tip, Action click)
        {
            var pill = new Border
            {
                CornerRadius = Round(10), Padding = new Thickness(Theme.S(7), Theme.S(2.5), Theme.S(7), Theme.S(2.5)),
                Margin = new Thickness(0, 0, Theme.S(3), 0), BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
                Background = on ? Theme.Brush(Theme.Accent, 0.3) : p.WashBrush(0.08),
                BorderBrush = on ? Theme.Brush(Theme.Accent) : Brushes.Transparent,
                Child = Theme.Text(label, 10, FontWeights.SemiBold, p.TextBrush), ToolTip = tip,
            };
            pill.MouseLeftButtonDown += (_, e) => e.Handled = true;
            pill.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); ShowChoices(); changed(); };
            row.Children.Add(pill);
        }
        bool convert = addon == null && s.ExportFormat.Codec() != null;
        qualityRow.Visibility = convert ? Visibility.Visible : Visibility.Collapsed;
        slider.Value = s.ExportQuality;
        ShowWord();
        note.Text = addon != null ? $"Drag the handles around {(addon.MaxSeconds is { } most ? $"up to {most:0} seconds" : "the part you want")}, then click Save {addon.Label}. The original is kept."
            : s.ExportFormat == ExportFormat.Av1 && !VideoEncoder.HasHardwareEncoder(VideoCodec.Av1)
            ? "This PC's graphics card can't encode AV1, so converting will fail. " + ClipConverter.Av1Needs
            : s.Blur && AddBlur && !F0eBlur.Installed ? "Blur needs f0e blur, which isn't installed yet. Get it in Settings, Add-ons. Until then clips are saved without blur."
            : s.Blur && AddBlur ? "Drag the handles, then click Trim. Blurring takes a while, often much longer than the clip itself; the original is kept."
            : DrawKeys && !convert ? "Drag the handles, then click Trim. Drawing the keys re-encodes the video at its own quality; the original is kept."
            : convert
            ? "Drag the handles (or leave them at the ends for the whole clip), then click Convert. Re-encodes into a new file; the original is kept."
            : "Drag the handles, then click Trim. Saves without re-encoding; the original is kept.";
    }

    void ShowWord() => word.Text = ClipConverter.Word(s.ExportQuality);

    public void ShowProgress(string doing, double fraction, Action? stop = null)
    {
        this.stop = stop;
        stopButton.Visibility = stop != null ? Visibility.Visible : Visibility.Collapsed;
        blurRow.Visibility = keysRow.Visibility = choices.Visibility = note.Visibility = soundRow.Visibility = volumeRows.Visibility = Visibility.Collapsed;
        progress.Visibility = Visibility.Visible;
        double w = Math.Max(Width - Theme.S(stop != null ? 290 : 200), Theme.S(60));
        bar.Width = w;
        fill.Width = Math.Clamp(fraction, 0, 1) * w;
        progressText.Text = $"{doing}… {(int)(fraction * 100)}%";
    }
}

/// The quality slider: a thin track filled in the accent color up to a round knob.
sealed class QualitySlider : FrameworkElement
{
    readonly PanePalette p;
    int value;
    bool dragging;
    public event Action<int>? Changed;
    public int Value { get => value; set { this.value = Math.Clamp(value, 0, 100); InvalidateVisual(); } }

    public QualitySlider(PanePalette palette)
    {
        p = palette;
        Cursor = Cursors.Hand;
        ToolTip = "From a much smaller file up to the original's quality";
    }

    double Knob => Theme.S(6);
    double X(int v) => Knob + (ActualWidth - 2 * Knob) * v / 100.0;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, mid = ActualHeight / 2, track = Theme.S(4);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        dc.DrawRoundedRectangle(p.WashBrush(0.15), null, new Rect(Knob, mid - track / 2, Math.Max(w - 2 * Knob, 0), track), track / 2, track / 2);
        dc.DrawRoundedRectangle(Theme.Brush(Theme.Accent), null, new Rect(Knob, mid - track / 2, Math.Max(X(value) - Knob, 0), track), track / 2, track / 2);
        dc.DrawEllipse(p.Dark ? Brushes.White : p.TextBrush, null, new Point(X(value), mid), Knob, Knob);
    }

    void Apply(double x)
    {
        int v = (int)Math.Round(Math.Clamp((x - Knob) / Math.Max(ActualWidth - 2 * Knob, 1), 0, 1) * 100);
        if (v == value) return;
        Value = v;
        Changed?.Invoke(v);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { e.Handled = true; dragging = true; CaptureMouse(); Apply(e.GetPosition(this).X); }
    protected override void OnMouseMove(MouseEventArgs e) { if (dragging) Apply(e.GetPosition(this).X); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { e.Handled = true; dragging = false; ReleaseMouseCapture(); }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        Value = value + Math.Sign(e.Delta) * 5;
        Changed?.Invoke(value);
    }
}

/// The preview's timeline: click or drag to seek; while trimming, two handles mark the part to keep.
sealed class TimelineBar : FrameworkElement
{
    public event Action<double>? Seek;
    public double Duration { get => duration; set { duration = value; InvalidateVisual(); } }
    public double Position { get => position; set { position = value; InvalidateVisual(); } }
    /// The parts that were also saved as replays.
    public ClipMarks? Marks { get; init; }
    public double TrimStart { get; private set; }
    public double TrimEnd { get; private set; }
    double duration, position;
    bool trimming;
    enum Drag { None, Seek, Start, End }
    Drag drag;

    readonly PanePalette p;
    public TimelineBar(PanePalette? palette = null) { p = palette ?? PanePalette.Overlay; Cursor = Cursors.Hand; }

    public void BeginTrim() { trimming = true; TrimStart = 0; TrimEnd = duration; InvalidateVisual(); }
    public void EndTrim() { trimming = false; InvalidateVisual(); }

    double X(double t) => duration <= 0 ? 0 : Math.Clamp(t / duration, 0, 1) * ActualWidth;
    double T(double x) => duration <= 0 ? 0 : Math.Clamp(x / Math.Max(ActualWidth, 1), 0, 1) * duration;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, mid = h / 2, track = Theme.S(4);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // hit area
        dc.DrawRoundedRectangle(p.WashBrush(0.15), null, new Rect(0, mid - track / 2, w, track), track / 2, track / 2);
        dc.DrawRoundedRectangle(p.WashBrush(0.7), null, new Rect(0, mid - track / 2, X(position), track), track / 2, track / 2);
        foreach (var (start, end) in Marks?.Parts ?? new())
        {
            double left = X(start / 1000.0), height = Theme.S(10);
            dc.DrawRoundedRectangle(Theme.Brush(Theme.Accent, 0.75), null,
                new Rect(left, mid - height / 2, Math.Max(X(end / 1000.0) - left, Theme.S(3)), height), Theme.S(2), Theme.S(2));
        }
        if (trimming)
        {
            // The part kept is a thicker bar in the accent color; the parts cut fade back. Each end has a handle
            // with a grip, and a thin playhead shows where the preview is.
            double a = X(TrimStart), b = X(TrimEnd), kept = Theme.S(6), hw = Theme.S(9);
            var accent = Theme.Brush(Theme.Accent);
            dc.DrawRoundedRectangle(p.WashBrush(0.08), null, new Rect(0, mid - track / 2, w, track), track / 2, track / 2);
            dc.DrawRectangle(Theme.Brush(Theme.Accent, 0.85), null, new Rect(a, mid - kept / 2, Math.Max(b - a, 0), kept));
            double px = X(Math.Clamp(position, TrimStart, TrimEnd));
            dc.DrawRectangle(p.Dark ? Brushes.White : p.TextBrush, null, new Rect(px - Theme.S(1), mid - kept, Theme.S(2), kept * 2));
            var grip = new Pen(Theme.Brush(Colors.Black, 0.45), Theme.S(1));
            foreach (var x in new[] { a, b })
            {
                var r = new Rect(Math.Clamp(x - hw / 2, 0, Math.Max(w - hw, 0)), 0, hw, h);
                dc.DrawRoundedRectangle(accent, new Pen(Theme.Brush(Colors.Black, 0.35), 1), r, Theme.S(3), Theme.S(3));
                double cx = r.X + r.Width / 2;
                for (int i = -1; i <= 1; i += 2)
                    dc.DrawLine(grip, new Point(cx + i * Theme.S(1.5), mid - Theme.S(4)), new Point(cx + i * Theme.S(1.5), mid + Theme.S(4)));
            }
        }
        else
        {
            dc.DrawEllipse(p.TextBrush, null, new Point(X(position), mid), Theme.S(6), Theme.S(6));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        double x = e.GetPosition(this).X;
        drag = Drag.Seek;
        if (trimming)
        {
            double grab = Theme.S(10);
            if (Math.Abs(x - X(TrimStart)) < grab) drag = Drag.Start;
            else if (Math.Abs(x - X(TrimEnd)) < grab) drag = Drag.End;
        }
        CaptureMouse();
        if (drag == Drag.Seek && Marks != null) x = X(Marks.Snap(T(x), Theme.S(6) / Math.Max(ActualWidth, 1) * duration));
        Apply(x);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag != Drag.None) Apply(e.GetPosition(this).X);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        drag = Drag.None;
        ReleaseMouseCapture();
    }

    void Apply(double x)
    {
        double t = T(x), gap = Math.Min(0.2, duration / 10);
        switch (drag)
        {
            case Drag.Start: TrimStart = Math.Min(t, TrimEnd - gap); Seek?.Invoke(TrimStart); break;
            case Drag.End: TrimEnd = Math.Max(t, TrimStart + gap); Seek?.Invoke(TrimEnd); break;
            case Drag.Seek: Seek?.Invoke(trimming ? Math.Clamp(t, TrimStart, TrimEnd) : t); break;
        }
        InvalidateVisual();
    }
}
