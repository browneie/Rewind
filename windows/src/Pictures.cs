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
