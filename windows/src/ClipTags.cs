namespace Rewind;

/// Rewind's notes on a clip, kept in small NTFS alternate data streams on the file ("Replay ….mp4:rewind.game"),
/// so they stay with it when it's renamed or moved on the same drive: which game it's from, and (for renamed
/// clips) what kind of clip it is. Drives without NTFS (FAT, exFAT) just don't keep them.
static class ClipTags
{
    public const string Game = "rewind.game", Kind = "rewind.kind", Shrunk = "rewind.shrunk";
    /// "1" on favourites (kept by auto-cleanup and Free up space), and the keys pressed during the clip (InputTrack).
    public const string Favorite = "rewind.favorite", Inputs = "rewind.inputs";

    public static string? Get(string path, string key)
    {
        try
        {
            var value = File.ReadAllText(path + ":" + key).Trim();
            return value.Length > 0 ? value : null;
        }
        catch { return null; }
    }

    public static void Set(string path, string key, string? value)
    {
        try
        {
            // Writing a stream counts as changing the file; keep its date so cleanup and "4m ago" don't move.
            var written = File.GetLastWriteTimeUtc(path);
            if (string.IsNullOrEmpty(value)) File.Delete(path + ":" + key);
            else File.WriteAllText(path + ":" + key, value);
            File.SetLastWriteTimeUtc(path, written);
        }
        catch (Exception e) { Log.Error($"clip note {key}", e); }
    }

    /// A trimmed or converted copy keeps its source's game, and the keys pressed in `part` (seconds) if they weren't
    /// drawn on it.
    public static void Copy(string from, string to, (double Start, double End)? part = null)
    {
        Set(to, Game, Get(from, Game));
        if (part is { } p && InputTrack.Parse(Get(from, Inputs))?.Part(p.Start, p.End) is { } keys) Set(to, Inputs, keys.Text);
    }
}
