namespace Rewind;

/// Rewind's notes on a clip, kept in small NTFS alternate data streams on the file ("Replay ….mp4:rewind.game"),
/// so they stay with it when it's renamed or moved on the same drive: which game it's from, and (for renamed
/// clips) what kind of clip it is. Drives without NTFS (FAT, exFAT) just don't keep them.
static class ClipTags
{
    public const string Game = "rewind.game", Kind = "rewind.kind", Shrunk = "rewind.shrunk";
    /// "1" on favourites (kept by auto-cleanup and Free up space), and the keys pressed during the clip (InputTrack).
    public const string Favorite = "rewind.favorite", Inputs = "rewind.inputs";
    /// When its footage starts and ends (ClipSpan).
    public const string Span = "rewind.span";
    /// The parts that were also saved as replays, highlighted in the player (ClipMarks).
    public const string Marks = "rewind.marks";
    /// Which folder it's backed up in (Backup), so a renamed clip isn't copied twice.
    public const string Backup = "rewind.backup";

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

    /// A trimmed or converted copy of `part` (seconds) keeps its source's game and times, and the keys pressed in it if
    /// they weren't drawn on it. `replaces`: it takes its source's place (Free up space).
    public static void Copy(string from, string to, (double Start, double End) part, bool inputs = true, bool replaces = false)
    {
        Set(to, Game, Get(from, Game));
        if (ClipSpan.Parse(Get(from, Span)) is { } span) Set(to, Span, (replaces ? span : span.Part(part.Start, part.End)).Text);
        if (ClipMarks.Parse(Get(from, Marks))?.Part(part.Start, part.End) is { } marks) Set(to, Marks, marks.Text);
        if (inputs && InputTrack.Parse(Get(from, Inputs))?.Part(part.Start, part.End) is { } keys) Set(to, Inputs, keys.Text);
    }
}

/// When a clip's footage starts and ends, in milliseconds since 1970, and whether it was made from another clip (a trim
/// or conversion). Kept in the clip's `span` note as "start-end", with "-copy" after it for those.
/// (The Mac app's ClipTags.swift has the same rules.)
sealed record ClipSpan(long Start, long End, bool IsCopy = false)
{
    public static ClipSpan? Parse(string? text)
    {
        var p = text?.Split('-');
        return p != null && (p.Length == 2 || p.Length == 3 && p[2] == "copy") && long.TryParse(p[0], out var s) && long.TryParse(p[1], out var e) && s >= 0 && e > s
            ? new ClipSpan(s, e, p.Length == 3) : null;
    }

    public string Text => $"{Start}-{End}{(IsCopy ? "-copy" : "")}";

    public ClipSpan Part(double from, double to) => new(Start + (long)(from * 1000), Math.Min(End, Start + (long)(to * 1000)), true);

    /// How much footage two clips share, in milliseconds.
    public long Shared(ClipSpan other) => Math.Max(0, Math.Min(End, other.End) - Math.Max(Start, other.Start));

    /// They share at least half of the longer one: likely the same moment saved twice. Never for a clip made from another,
    /// or for a short clip inside a much longer one.
    public bool IsMostlySame(ClipSpan other) => !IsCopy && !other.IsCopy && Shared(other) * 2 >= Math.Max(End - Start, other.End - other.Start);

    /// This one was made from (part of) `other`: its times are inside it, give or take a second for keyframes.
    public bool IsMadeFrom(ClipSpan other) => IsCopy && !other.IsCopy && Start >= other.Start - 1000 && End <= other.End + 1000;
}

/// The highlighted parts of a clip, in milliseconds from its start. Kept in its `marks` note as "start-end,start-end".
/// (The Mac app's ClipTags.swift has the same rules.)
sealed record ClipMarks(List<(long Start, long End)> Parts)
{
    public static ClipMarks? Parse(string? text)
    {
        var parts = new List<(long, long)>();
        foreach (var part in (text ?? "").Split(','))
        {
            var p = part.Split('-');
            if (p.Length == 2 && long.TryParse(p[0], out var s) && long.TryParse(p[1], out var e) && s >= 0 && e > s) parts.Add((s, e));
        }
        return parts.Count > 0 ? new(parts) : null;
    }

    public string Text => string.Join(",", Parts.Select(p => $"{p.Start}-{p.End}"));

    /// What's left of them in a clip cut from `from` to `to` (seconds). null: none.
    public ClipMarks? Part(double from, double to)
    {
        long a = (long)(from * 1000), b = to * 1000 < long.MaxValue ? (long)(to * 1000) : long.MaxValue;
        var left = Parts.Select(p => (Start: Math.Max(p.Start, a) - a, End: Math.Min(p.End, b) - a)).Where(p => p.Start < p.End).ToList();
        return left.Count > 0 ? new(left) : null;
    }

    /// Where a click at `t` goes: to the start of a highlight when it's within `reach`, as they're thin in a long clip.
    public double Snap(double t, double reach) =>
        Parts.Select(p => p.Start / 1000.0).Where(s => Math.Abs(s - t) <= reach).OrderBy(s => Math.Abs(s - t)).DefaultIfEmpty(t).First();
}

/// Another clip with the same footage: which one, and what to say about it.
sealed record ClipTwin(ClipItem Other, string Label)
{
    public static ClipTwin? Of(ClipItem item, ClipSpan span, List<(ClipItem Item, ClipSpan Span)> all)
    {
        if (all.FirstOrDefault(c => span.IsMadeFrom(c.Span)).Item is { } source) return new(source, "Made from " + source.DisplayName);
        var same = all.Where(c => c.Item != item && span.IsMostlySame(c.Span)).OrderByDescending(c => span.Shared(c.Span)).FirstOrDefault();
        return same.Item is { } other ? new(other, "Mostly the same as " + other.DisplayName) : null;
    }
}
