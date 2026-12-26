using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Rewind;

/// The keys the input overlay knows; Settings → Add-ons picks which of them are looked at. A clip's notes keep these bits, so
/// new ones go at the end. (The Mac app's InputLog.swift is the same.)
[Flags]
enum InputKeys : uint
{
    None = 0, Q = 1, W = 2, E = 4, R = 8, A = 16, S = 32, D = 64, F = 128, Shift = 256, Ctrl = 512, Space = 1024, Left = 2048, Right = 4096,
    Z = 1 << 13, X = 1 << 14, C = 1 << 15, V = 1 << 16, T = 1 << 17, G = 1 << 18, B = 1 << 19, Tab = 1 << 20, Alt = 1 << 21,
    One = 1 << 22, Two = 1 << 23, Three = 1 << 24, Four = 1 << 25, Five = 1 << 26, Middle = 1 << 27, Back = 1 << 28, Forward = 1 << 29,
}

/// Where on the clip the keys are drawn.
enum InputPlace { BottomLeft, BottomMiddle, BottomRight, TopLeft, TopRight }

static class InputLabels
{
    public const InputKeys Usual = (InputKeys)0x1FFF; // Q to Right
    public static readonly InputKeys[] Mouse = { InputKeys.Left, InputKeys.Right, InputKeys.Middle, InputKeys.Back, InputKeys.Forward };

    public static string Label(this InputKeys k) => k switch
    {
        InputKeys.One => "1", InputKeys.Two => "2", InputKeys.Three => "3", InputKeys.Four => "4", InputKeys.Five => "5",
        InputKeys.Left => "Left click", InputKeys.Right => "Right click", InputKeys.Middle => "Middle click",
        _ => k.ToString(),
    };

    public static string Label(this InputPlace p) => p switch
    {
        InputPlace.BottomLeft => "Bottom left", InputPlace.BottomMiddle => "Bottom middle", InputPlace.BottomRight => "Bottom right",
        InputPlace.TopLeft => "Top left", _ => "Top right",
    };

    /// The top left corner of a `w`×`h` picture in a frame, `margin` from the edges.
    public static (int X, int Y) Corner(this InputPlace p, int w, int h, int frameW, int frameH, int margin) =>
        (p switch { InputPlace.BottomLeft or InputPlace.TopLeft => margin, InputPlace.BottomMiddle => (frameW - w) / 2, _ => frameW - w - margin },
         p is InputPlace.TopLeft or InputPlace.TopRight ? margin : frameH - h - margin);
}

/// Where each key sits, in keys from the top left, for whichever ones are shown. (The Mac app has the same rule.)
sealed class InputLayout
{
    public readonly record struct Key(InputKeys K, double X, double Y, double Width);
    public List<Key> Keys { get; } = new();
    public double Columns { get; }
    public double Rows { get; }
    public bool Mouse { get; }

    static readonly InputKeys[][] Letters =
    {
        new[] { InputKeys.One, InputKeys.Two, InputKeys.Three, InputKeys.Four, InputKeys.Five },
        new[] { InputKeys.Q, InputKeys.W, InputKeys.E, InputKeys.R, InputKeys.T },
        new[] { InputKeys.A, InputKeys.S, InputKeys.D, InputKeys.F, InputKeys.G },
        new[] { InputKeys.Z, InputKeys.X, InputKeys.C, InputKeys.V, InputKeys.B },
    };

    public InputLayout(InputKeys shown)
    {
        bool Has(InputKeys k) => (shown & k) != 0;
        Mouse = InputLabels.Mouse.Any(Has);
        bool shiftUp = Letters[3].Any(Has); // Shift is beside Z when that row is there, else beside Ctrl
        var grid = new List<List<Key>>();
        for (int y = 0; y < Letters.Length; y++)
        {
            var line = Letters[y].Select((k, x) => new Key(k, x, 0, 1)).Where(k => Has(k.K)).ToList();
            if (y == 1 && Has(InputKeys.Tab)) line.Insert(0, new(InputKeys.Tab, -1, 0, 1));
            if (y == 3 && shiftUp && Has(InputKeys.Shift)) line.Insert(0, new(InputKeys.Shift, -1, 0, 1));
            if (line.Count > 0) grid.Add(line);
        }
        double left = grid.SelectMany(r => r).Select(k => k.X).DefaultIfEmpty(0).Min();
        Columns = grid.SelectMany(r => r).Select(k => k.X - left + 1).DefaultIfEmpty(0).Max();
        var last = new List<Key>();
        foreach (var k in new[] { InputKeys.Shift, InputKeys.Ctrl, InputKeys.Alt })
            if (Has(k) && !(k == InputKeys.Shift && shiftUp)) last.Add(new(k, left + last.Count, 0, 1));
        if (Has(InputKeys.Space)) last.Add(new(InputKeys.Space, left + last.Count, 0, Math.Max(2, Columns - last.Count)));
        if (last.Count > 0) grid.Add(last);
        Columns = Math.Max(Columns, last.Select(k => k.X - left + k.Width).DefaultIfEmpty(0).Max());
        Rows = grid.Count;
        for (int y = 0; y < grid.Count; y++) Keys.AddRange(grid[y].Select(k => k with { X = k.X - left, Y = y }));
    }
}

/// What to draw on a saved clip, and where.
sealed record InputOverlay(InputTrack Track, InputKeys Keys = InputLabels.Usual, InputPlace Place = InputPlace.BottomLeft);

/// What was held down during a clip, as changes: at `T` seconds into it, the keys became `Keys`.
/// Kept in the clip's `inputs` note as "milliseconds since the last change.keys", in base 36.
sealed class InputTrack(List<(double T, InputKeys Keys)> changes)
{
    public List<(double T, InputKeys Keys)> Changes { get; } = changes;

    public static InputTrack? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        long ms = 0;
        var list = new List<(double, InputKeys)>();
        foreach (var part in text.Split(','))
        {
            var p = part.Split('.');
            if (p.Length != 2 || From36(p[0]) is not { } d || From36(p[1]) is not { } k || k > uint.MaxValue) return null;
            ms += d;
            list.Add((ms / 1000.0, (InputKeys)k));
        }
        return new InputTrack(list);
    }

    public string Text
    {
        get
        {
            long last = 0;
            return string.Join(",", Changes.Select(c =>
            {
                long ms = Math.Max((long)Math.Round(c.T * 1000), last), d = ms - last;
                last = ms;
                return To36(d) + "." + To36((long)c.Keys);
            }));
        }
    }

    const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
    static string To36(long v)
    {
        if (v == 0) return "0";
        var s = "";
        for (; v > 0; v /= 36) s = Digits[(int)(v % 36)] + s;
        return s;
    }
    static long? From36(string s)
    {
        if (s.Length is 0 or > 10) return null;
        long v = 0;
        foreach (var ch in s) { int d = Digits.IndexOf(ch); if (d < 0) return null; v = v * 36 + d; }
        return v;
    }

    public InputKeys At(double t)
    {
        int lo = 0, hi = Changes.Count; // the last change at or before t
        while (lo < hi) { int m = (lo + hi) / 2; if (Changes[m].T <= t + 0.0005) lo = m + 1; else hi = m; }
        return lo == 0 ? InputKeys.None : Changes[lo - 1].Keys;
    }

    /// The part from `start` to `end`, timed from `start`. Null when nothing was pressed in it.
    /// The same keys for a part that starts at `from` and plays `speed` times as fast.
    public InputTrack Paced(double from, double speed) => new(Changes.Select(c => ((c.T - from) / speed, c.Keys)).ToList());

    public InputTrack? Part(double start, double end)
    {
        var part = new List<(double T, InputKeys Keys)> { (0, At(start)) };
        part.AddRange(Changes.Where(c => c.T > start && c.T < end).Select(c => (c.T - start, c.Keys)));
        return part.All(c => c.Keys == InputKeys.None) ? null : new InputTrack(part);
    }
}

/// Notes which of the chosen keys are down while a game is in front (Settings → Add-ons). It asks Windows for the keys'
/// state instead of hooking the keyboard.
sealed class InputRecorder
{
    public static InputRecorder Shared { get; } = new();
    readonly object gate = new();
    readonly List<(double T, InputKeys Keys)> changes = new(); // timed on the capture clock
    Thread? thread;
    volatile bool running, watching;
    volatile InputKeys chosen = InputLabels.Usual;
    double keepSeconds = 120, keepSince = double.MaxValue;

    /// A game is in front (and the overlay isn't): off, everything counts as released.
    public bool Watching { set => watching = value; }

    /// The only keys that are looked at.
    public InputKeys Keys { set => chosen = value; }

    /// What a save can still ask for: this many seconds back, and everything since a recording started.
    public void Keep(double seconds, double? since) { lock (gate) { keepSeconds = seconds; keepSince = since ?? double.MaxValue; } }

    public void Start()
    {
        if (running) return;
        running = true;
        thread = new Thread(() => { while (running) { Note(Pressed(chosen), Clock.Seconds(Clock.Now)); Thread.Sleep(8); } })
            { IsBackground = true, Name = "Rewind inputs", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        thread?.Join(200);
        lock (gate) changes.Clear();
    }

    public void Note(InputKeys keys, double t)
    {
        lock (gate)
        {
            if (!watching) keys = InputKeys.None;
            if (keys == (changes.Count > 0 ? changes[^1].Keys : InputKeys.None)) return;
            changes.Add((t, keys));
            if (changes.Count % 256 != 0) return;
            double old = Math.Min(t - keepSeconds - 30, keepSince);
            int i = changes.FindLastIndex(c => c.T <= old);
            if (i > 0) changes.RemoveRange(0, i);
        }
    }

    public InputTrack? Track(double start, double end)
    {
        lock (gate) return new InputTrack(changes.ToList()).Part(start, end);
    }

    /// Everything noted so far, timed on the capture clock.
    public InputTrack All() { lock (gate) return new InputTrack(changes.ToList()); }

    static readonly (int Vk, InputKeys Key)[] Codes =
    {
        (0x51, InputKeys.Q), (0x57, InputKeys.W), (0x45, InputKeys.E), (0x52, InputKeys.R), (0x41, InputKeys.A), (0x53, InputKeys.S), (0x44, InputKeys.D),
        (0x46, InputKeys.F), (0x10, InputKeys.Shift), (0x11, InputKeys.Ctrl), (0x20, InputKeys.Space), (0x01, InputKeys.Left), (0x02, InputKeys.Right),
        (0x5A, InputKeys.Z), (0x58, InputKeys.X), (0x43, InputKeys.C), (0x56, InputKeys.V), (0x54, InputKeys.T), (0x47, InputKeys.G), (0x42, InputKeys.B),
        (0x09, InputKeys.Tab), (0x12, InputKeys.Alt), (0x31, InputKeys.One), (0x32, InputKeys.Two), (0x33, InputKeys.Three), (0x34, InputKeys.Four),
        (0x35, InputKeys.Five), (0x04, InputKeys.Middle), (0x05, InputKeys.Back), (0x06, InputKeys.Forward),
    };

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    static InputKeys Pressed(InputKeys keys)
    {
        var k = InputKeys.None;
        foreach (var (vk, key) in Codes) if ((keys & key) != 0 && GetAsyncKeyState(vk) < 0) k |= key;
        return k;
    }

    /// Windows doesn't say what's a game: the app being captured, or anything filling its screen, counts.
    public static bool GameInFront(string captureAppId)
    {
        var hwnd = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId || Native.ProcessPath(pid) is not { } path || AppTarget.Key(path) == "explorer.exe") return false;
        return AppTarget.Key(path) == captureAppId || Native.FillsMonitor(hwnd);
    }
}

/// The programs Windows itself has noted as games (for its Game Bar). It has them by path, so Minecraft's Java counts
/// without every other Java program counting too.
static class WindowsGames
{
    public static bool Contains(string path, string store = @"System\GameConfigStore\Children")
    {
        using var games = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(store);
        foreach (var name in games?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            using var game = games!.OpenSubKey(name);
            if (path.Equals(game?.GetValue("MatchedExeFullPath") as string, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// Draws the keys onto NV12 video frames on the graphics card.
sealed class InputPainter : IDisposable
{
    readonly Gpu gpu;
    readonly InputOverlay overlay;
    readonly int unit, margin;
    readonly Dictionary<InputKeys, (PointerPainter Luma, PointerPainter Chroma, int W, int H)> pictures = new();
    readonly int width, height;

    public InputPainter(Gpu gpu, InputOverlay overlay, int width, int height)
    {
        this.gpu = gpu;
        this.overlay = overlay;
        this.width = width;
        this.height = height;
        unit = Math.Max(Math.Min(width, height) / 20, 8);
        margin = unit * 8 / 10 & ~1;
    }

    /// Draws the keys held at `t` on `frame`.
    public void Paint(IMFSample frame, double t)
    {
        if (overlay.Keys == InputKeys.None) return;
        var keys = overlay.Track.At(t) & overlay.Keys;
        if (!pictures.TryGetValue(keys, out var pic)) pictures[keys] = pic = Upload(keys);
        using var buffer = frame.GetBufferByIndex(0);
        using var dxgi = buffer.QueryInterface<IMFDXGIBuffer>();
        using var tex = new ID3D11Texture2D(dxgi.GetResource(typeof(ID3D11Texture2D).GUID));
        bool array = tex.Description.ArraySize > 1;
        // An NV12 texture has two planes: brightness at full size, and color at half size. The view's format picks one.
        ID3D11RenderTargetView Plane(Vortice.DXGI.Format format) => gpu.Device.CreateRenderTargetView(tex,
            new RenderTargetViewDescription(tex, array ? RenderTargetViewDimension.Texture2DArray : RenderTargetViewDimension.Texture2D, format, 0,
                array ? dxgi.SubresourceIndex : 0, 1));
        var (x, y) = overlay.Place.Corner(pic.W, pic.H, width, height, margin);
        (x, y) = (x & ~1, y & ~1);
        using (var luma = Plane(Vortice.DXGI.Format.R8_UNorm)) pic.Luma.Draw(luma, x, y);
        using (var chroma = Plane(Vortice.DXGI.Format.R8G8_UNorm)) pic.Chroma.Draw(chroma, x / 2, y / 2);
    }

    (PointerPainter, PointerPainter, int, int) Upload(InputKeys keys)
    {
        var (px, w, h) = Picture(keys, overlay.Keys, unit);
        var luma = new byte[w * h * 4];
        var chroma = new byte[w / 2 * (h / 2) * 4];
        for (int i = 0; i < w * h; i++)
        {
            int a = px[i * 4 + 3], gray = a == 0 ? 0 : Math.Min(px[i * 4] * 255 / a, 255); // the picture is gray, premultiplied
            luma[i * 4 + 2] = (byte)(16 + gray * 219 / 255); // red is what a one-channel plane takes
            luma[i * 4 + 3] = (byte)a;
        }
        for (int y = 0; y < h / 2; y++)
            for (int x = 0; x < w / 2; x++)
            {
                int o = (y * (w / 2) + x) * 4, i = (y * 2 * w + x * 2) * 4 + 3;
                chroma[o + 1] = chroma[o + 2] = 128; // no color
                chroma[o + 3] = (byte)((px[i] + px[i + 4] + px[i + w * 4] + px[i + w * 4 + 4]) / 4);
            }
        var l = new PointerPainter(gpu);
        l.SetPicture(luma, w, h);
        var c = new PointerPainter(gpu);
        c.SetPicture(chroma, w / 2, h / 2);
        return (l, c, w, h);
    }

    /// The keys in `shown`, with the ones in `keys` pressed, and a mouse if any of its buttons are shown. `u` is one key's size.
    public static (byte[] Pixels, int W, int H) Picture(InputKeys keys, InputKeys shown, double u)
    {
        double gap = u * 0.12, step = u + gap, inset = u * 0.03;
        var layout = new InputLayout(shown);
        double rows = Math.Max(layout.Rows, layout.Mouse ? 2 : 0), top = (rows - layout.Rows) / 2 * step;
        int w = (int)Math.Ceiling((step * layout.Columns + (layout.Mouse ? u * 1.5 : 0)) / 2) * 2, h = (int)Math.Ceiling(step * rows / 2) * 2;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            Brush on = Gray(255, 0.92), off = Gray(0, 0.45), black = Gray(0, 1), white = Gray(255, 0.95);
            var edge = new Pen(Gray(255, 0.55), u * 0.04);
            edge.Freeze();
            var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            foreach (var k in layout.Keys)
            {
                bool down = (keys & k.K) != 0;
                var r = new Rect(k.X * step + inset, top + k.Y * step + inset, k.Width * step - gap, u);
                dc.DrawRoundedRectangle(down ? on : off, edge, r, u * 0.18, u * 0.18);
                var label = k.K.Label();
                var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, label.Length > 1 ? u * 0.3 : u * 0.5, down ? black : white, 1);
                dc.DrawText(text, new Point(r.X + (r.Width - text.Width) / 2, r.Y + (u - text.Height) / 2));
            }
            if (layout.Mouse)
            {
                // Mouse: a rounded body whose top halves are the buttons.
                var body = new Rect(step * layout.Columns + gap, step * Math.Min(0.35, (rows - 1.9) / 2), u * 1.3, step * 1.9);
                var shape = new RectangleGeometry(body, u * 0.62, u * 0.62);
                double half = body.Height * 0.42, middle = body.X + body.Width / 2;
                dc.DrawGeometry(off, null, shape);
                dc.PushClip(shape);
                void Button(InputKeys key, Rect r, Brush? up = null) { if ((shown & key) != 0) dc.DrawRectangle((keys & key) != 0 ? on : up, edge, r); }
                Button(InputKeys.Left, new Rect(body.X, body.Y, body.Width / 2, half));
                Button(InputKeys.Right, new Rect(middle, body.Y, body.Width / 2, half));
                // The side buttons, on the left below the others, and the wheel between them.
                Button(InputKeys.Forward, new Rect(body.X, body.Y + half + u * 0.1, u * 0.28, u * 0.36));
                Button(InputKeys.Back, new Rect(body.X, body.Y + half + u * 0.52, u * 0.28, u * 0.36));
                Button(InputKeys.Middle, new Rect(middle - u * 0.13, body.Y + half - u * 0.58, u * 0.26, u * 0.46), Gray(0, 0.8));
                dc.Pop();
                dc.DrawGeometry(null, edge, shape);
            }
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        return (px, w, h);
    }

    static Brush Gray(byte v, double alpha)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(alpha * 255), v, v, v));
        b.Freeze();
        return b;
    }

    public void Dispose()
    {
        foreach (var (l, c, _, _) in pictures.Values) { l.Dispose(); c.Dispose(); }
        pictures.Clear();
    }
}
