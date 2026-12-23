using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;

namespace Rewind;

/// Settings → Saving → "Back up favourites": copies starred clips to another folder (a second drive, or one that OneDrive,
/// Google Drive and the like keep in sync). It only ever adds files there. (The Mac app's Backup.swift is the same.)
static class Backup
{
    const string Unfinished = ".rewind-backup-";

    /// Copies one clip, unless its note says it's there already. Under a temporary name first, so a pulled drive can't
    /// leave half a clip that looks whole.
    public static void Copy(string clip, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var note = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())), 0, 8);
        if (ClipTags.Get(clip, ClipTags.Backup) == note) return;
        // Never made here: with the drive unplugged, that would fill the main one instead.
        if (!Directory.Exists(folder)) throw new RewindException($"{folder} isn't there. Is its drive connected?");
        if (IsSame(folder, Path.GetDirectoryName(clip)!)) throw new RewindException("That's the folder your clips are in.");

        string name = Path.GetFileNameWithoutExtension(clip), ext = Path.GetExtension(clip);
        var dest = Path.Combine(folder, name + ext);
        for (int n = 2; File.Exists(dest); n++)
        {
            if (SameContent(clip, dest)) { ClipTags.Set(clip, ClipTags.Backup, note); return; }
            dest = Path.Combine(folder, $"{name} {n}{ext}");
        }
        var tmp = Path.Combine(folder, Unfinished + Guid.NewGuid().ToString("N"));
        try
        {
            File.Copy(clip, tmp); // Rewind's notes go with it where the drive can keep them
            if (new FileInfo(tmp).Length != new FileInfo(clip).Length) throw new RewindException("The copy came out incomplete.");
            File.SetCreationTimeUtc(tmp, File.GetCreationTimeUtc(clip));
            File.Move(tmp, dest); // refuses to overwrite
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
        ClipTags.Set(clip, ClipTags.Backup, note);
    }

    public static bool IsSame(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    static bool SameContent(string a, string b)
    {
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        if (x.Length != y.Length) return false;
        byte[] p = new byte[1 << 20], q = new byte[1 << 20];
        while (true)
        {
            int n = x.ReadAtLeast(p, p.Length, throwOnEndOfStream: false), m = y.ReadAtLeast(q, q.Length, throwOnEndOfStream: false);
            if (!p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
            if (n < p.Length) return true;
        }
    }

    static bool running, again, told;
    static DispatcherTimer? retry;

    /// Copies every favourite that isn't backed up yet. Waits while a game is in front, and tries again after a problem.
    /// Call on the UI thread.
    public static async void Run()
    {
        var s = Settings.Shared;
        retry?.Stop();
        if (!s.BackupFavorites || s.BackupFolder.Length == 0) return;
        if (running) { again = true; return; }
        running = true;
        string folder = s.BackupFolder, dir = s.OutputDirectory;
        var busy = Controller.Shared.Router.Recorder?.Path;
        var prefixes = s.AppPrefixes.ToList();
        Exception? problem = null;
        bool waiting = false;
        try
        {
            var clips = await Task.Run(() =>
            {
                // Left by a drive pulled mid-copy.
                if (Directory.Exists(folder))
                    foreach (var f in Directory.GetFiles(folder, Unfinished + "*")) try { File.Delete(f); } catch { }
                return ClipLibrary.Scan(dir, busy, prefixes, ClipLibrary.FavoritesOnly, int.MaxValue).Items;
            });
            foreach (var clip in clips)
            {
                if (Controller.Shared.Playing) { waiting = true; break; }
                try { await Task.Run(() => Copy(clip.FilePath, folder)); } catch (Exception e) { problem = e; } // the others may still work
            }
        }
        catch (Exception e) { problem = e; }
        running = false;
        if (problem != null)
        {
            Log.Error("backing up favourites", problem);
            if (!told) Toast.Show("Couldn't back up your favourites", problem.Message + " Rewind keeps trying.", Sym.Warning, Theme.Orange, duration: 8);
            told = true;
        }
        else if (!waiting) told = false;
        if (again) { again = false; Run(); }
        else if (waiting || problem != null)
        {
            retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(waiting ? 1 : 10) };
            retry.Tick += (t, _) => { ((DispatcherTimer)t!).Stop(); Run(); };
            retry.Start();
        }
    }
}
