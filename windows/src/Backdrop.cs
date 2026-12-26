using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace Rewind;

/// A blurred picture of the screen, for the Text layout to draw behind its words. Windows can't blur only part of what's
/// behind a transparent window.
/// shortcut: a still, taken as the overlay opens; a live blur if it looks wrong over a game that keeps moving.
static class Backdrop
{
    const int Shrink = 8;

    /// null when the screen can't be read (it's locked, say).
    public static BitmapSource? Capture(Native.RECT screen)
    {
        try
        {
            using var shot = new Drawing.Bitmap(screen.Width, screen.Height, Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var g = Drawing.Graphics.FromImage(shot)) g.CopyFromScreen(screen.Left, screen.Top, 0, 0, shot.Size);
            var data = shot.LockBits(new Drawing.Rectangle(0, 0, shot.Width, shot.Height), Drawing.Imaging.ImageLockMode.ReadOnly, shot.PixelFormat);
            try { return Blurred(BitmapSource.Create(shot.Width, shot.Height, 96, 96, PixelFormats.Bgr32, null, data.Scan0, data.Stride * shot.Height, data.Stride)); }
            finally { shot.UnlockBits(data); }
        }
        catch (Exception e) { Log.Error("overlay backdrop", e); return null; }
    }

    /// Small, as nothing sharp is left in it: stretch it back over the screen.
    public static BitmapSource Blurred(BitmapSource picture)
    {
        var small = new FormatConvertedBitmap(new TransformedBitmap(picture, new ScaleTransform(1.0 / Shrink, 1.0 / Shrink)), PixelFormats.Bgr32, null, 0);
        int w = small.PixelWidth, h = small.PixelHeight;
        var pixels = new byte[w * h * 4];
        small.CopyPixels(pixels, w * 4, 0);
        Blur(pixels, w, h, radius: 4);
        return Theme.Frozen(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4));
    }

    /// Averaging each pixel with its neighbours three times over comes close to a Gaussian blur. Past the edges the
    /// outermost pixels repeat, so the edges don't darken.
    public static void Blur(byte[] pixels, int w, int h, int radius)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            Average(pixels, lines: h, lineStep: w * 4, length: w, step: 4, radius);
            Average(pixels, lines: w, lineStep: 4, length: h, step: w * 4, radius);
        }
    }

    static void Average(byte[] pixels, int lines, int lineStep, int length, int step, int radius)
    {
        var line = new byte[length];
        int count = radius * 2 + 1;
        for (int l = 0; l < lines; l++)
            for (int color = 0; color < 3; color++)
            {
                int at = l * lineStep + color, sum = 0;
                for (int i = 0; i < length; i++) line[i] = pixels[at + i * step];
                for (int i = -radius; i <= radius; i++) sum += line[Math.Clamp(i, 0, length - 1)];
                for (int i = 0; i < length; i++)
                {
                    pixels[at + i * step] = (byte)((sum + radius) / count);
                    sum += line[Math.Min(i + radius + 1, length - 1)] - line[Math.Max(i - radius, 0)];
                }
            }
    }
}
