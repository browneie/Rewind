using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rewind;

/// Save frame: the frame on screen as a full-size PNG next to the clip.
static class FrameSaver
{
    public static async void Save(ClipItem item, double time)
    {
        try
        {
            var path = await Task.Run(() => Write(item.FilePath, time));
            if (item.IsRenamed) ClipTags.Set(path, ClipTags.Kind, "screenshot"); // its name can't say it's Rewind's
            ClipTags.Set(path, ClipTags.Game, item.Game);
            ClipLibrary.RefreshIfShown();
            Toast.Show("Frame saved", Path.GetFileName(path), Sym.Camera, Theme.Screenshot, duration: 5,
                onClick: () => OverlayController.Show(path), button: ("Copy", () => ClipSharer.Copy(path)));
        }
        catch (Exception e) { Log.Error("save frame", e); Toast.Error("Couldn't save the frame", e); }
    }

    public static string Write(string clip, double time)
    {
        BitmapSource? frame = null;
        ClipConverter.ReadFrames(clip, time, time + 0.0005, (_, _, read) => frame = read());
        if (frame == null) throw new RewindException("That frame can't be read.");
        time = Math.Max(time, 0);
        var path = ClipTrimmer.OutputPath(clip, FormattableString.Invariant($"frame {(int)time / 60}.{time % 60:00.00}"), ".png");
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(frame));
        using var f = File.Create(path);
        png.Save(f);
        return path;
    }
}

/// Saves part of a clip as a looping, silent GIF, small enough to post: 480 pixels wide at about 14 fps.
static class GifMaker
{
    public const double MaxSeconds = 20;
    const int Width = 480, Hundredths = 7; // GIF times are in hundredths of a second

    public static void Make(string source, double start, double end, string dest, Action<double> progress)
    {
        if (end - start > MaxSeconds + 0.05) throw new RewindException($"GIFs can be up to {MaxSeconds:0} seconds. Drag the handles closer together.");
        int total = Math.Max((int)((end - start) * 100 / Hundredths), 1), done = 0;
        var tmp = Path.Combine(Path.GetDirectoryName(dest)!, $".gif-{Guid.NewGuid():N}.gif");
        try
        {
            using (var gif = new BinaryWriter(File.Create(tmp)))
            {
                ClipConverter.ReadFrames(source, start, end, (_, until, read) =>
                {
                    // Screen recordings only have frames when something moved: each is shown for as many ticks as it lasted.
                    int upTo = Math.Min((int)Math.Ceiling((until - start) * 100 / Hundredths - 0.01), total);
                    if (upTo <= done) return; // gone before the next tick
                    var full = read();
                    double scale = Math.Min(Width / (double)full.PixelWidth, 1);
                    var small = new TransformedBitmap(full, new ScaleTransform(scale, scale));
                    if (done == 0) Header(gif, small.PixelWidth, small.PixelHeight);
                    Frame(gif, small, (upTo - done) * Hundredths);
                    done = upTo;
                    progress(done / (double)total);
                });
                if (done == 0) throw new RewindException("Couldn't read the clip.");
                gif.Write((byte)0x3B);
            }
            File.Move(tmp, dest);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    static void Header(BinaryWriter g, int w, int h)
    {
        g.Write("GIF89a"u8);
        g.Write((ushort)w);
        g.Write((ushort)h);
        g.Write(new byte[] { 0x70, 0, 0 });
        g.Write(new byte[] { 0x21, 0xFF, 11 });
        g.Write("NETSCAPE2.0"u8);
        g.Write(new byte[] { 3, 1, 0, 0, 0 }); // loop forever
    }

    /// WPF can only write still GIFs, so each frame is encoded as one and its colors and picture are moved over.
    static void Frame(BinaryWriter g, BitmapSource picture, int delay)
    {
        var indexed = new FormatConvertedBitmap(picture, PixelFormats.Indexed8, new BitmapPalette(picture, 256), 0);
        var encoder = new GifBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(indexed));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        var (table, bits, image) = Parse(ms.ToArray());
        g.Write(new byte[] { 0x21, 0xF9, 4, 1 << 2 });
        g.Write((ushort)delay);
        g.Write(new byte[] { 0, 0, 0x2C, 0, 0, 0, 0 });
        g.Write((ushort)picture.PixelWidth);
        g.Write((ushort)picture.PixelHeight);
        g.Write((byte)(0x80 | bits));
        g.Write(table);
        g.Write(image);
    }

    /// The color table, its size (as GIF writes it: 2^(bits+1) colors) and the compressed picture of a one-frame GIF.
    public static (byte[] Table, int Bits, byte[] Image) Parse(byte[] gif)
    {
        int at = 13, bits = gif[10] & 7;
        var table = Array.Empty<byte>();
        if ((gif[10] & 0x80) != 0) { table = gif[at..(at + (3 << (bits + 1)))]; at += table.Length; }
        int Blocks(int i) { while (gif[i] != 0) i += gif[i] + 1; return i + 1; }
        while (gif[at] == 0x21) at = Blocks(at + 2);
        if (gif[at] != 0x2C) throw new RewindException("Couldn't make the GIF.");
        int packed = gif[at + 9];
        at += 10;
        if ((packed & 0x80) != 0) { bits = packed & 7; table = gif[at..(at + (3 << (bits + 1)))]; at += table.Length; }
        return (table, bits, gif[at..Blocks(at + 1)]);
    }
}
