using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Rewind;

/// Another recorder's settings that Rewind has too (Settings → General). null for the ones it didn't say.
/// None of these programs document where they keep them, so anything that doesn't look right is skipped.
sealed record Recorder(string Name)
{
    public int? ReplaySeconds { get; init; }
    public int? Fps { get; init; }
    public int? Mbps { get; init; }
    public Resolution? Resolution { get; init; }
    public VideoCodec? Codec { get; init; }
    public EncoderPreset? Preset { get; init; }
    public string? Folder { get; init; }
    public Dictionary<HotkeyAction, Hotkey> Hotkeys { get; init; } = new();

    bool Empty => (ReplaySeconds ?? Fps ?? Mbps) == null && Resolution == null && Codec == null && Preset == null && Folder == null && Hotkeys.Count == 0;

    public const string NvidiaKey = @"Software\NVIDIA Corporation\Global\ShadowPlay\NVSPCAPS", AmdKey = @"Software\AMD\DVR",
                        GameBarKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    public static string ObsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio");

    /// The ones on this PC.
    public static List<Recorder> Find()
    {
        var found = new List<Recorder>();
        void Add(string name, Func<Recorder?> read)
        {
            try { if (read() is { Empty: false } r) found.Add(r); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException) { Log.Error($"reading {name}'s settings", e); }
        }
        Add("OBS", () => Obs(ObsFolder));
        Add("NVIDIA", () => FromKey(NvidiaKey, Nvidia));
        Add("AMD", () => FromKey(AmdKey, Amd));
        Add("Xbox Game Bar", () => FromKey(GameBarKey, GameBar));
        return found;
    }

    static Recorder? FromKey(string path, Func<Func<string, object?>, Recorder> read)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key == null ? null : read(name => key.GetValue(name));
    }

    /// Everything is bytes: numbers as 32 bits, the folder as UTF-16. Shortcuts are lists of keys.
    public static Recorder Nvidia(Func<string, object?> value)
    {
        int? Number(string name) => value(name) switch { byte[] { Length: >= 4 } b => BitConverter.ToInt32(b, 0), int i => i, _ => null };
        Hotkey? Keys(string name) => Number(name + "Count") is > 0 and <= 5 and var n ? Shortcut(Enumerable.Range(0, n).Select(i => (uint)(Number(name + i) ?? 0)).ToList()) : null;
        return new Recorder("NVIDIA (ShadowPlay)")
        {
            ReplaySeconds = Seconds(Number("DVRBufferLen")),
            Folder = Existing(value("DefaultPathW") is byte[] b ? System.Text.Encoding.Unicode.GetString(b).Split('\0')[0] : null),
            Hotkeys = Known((HotkeyAction.SaveReplay, Keys("DVRHKey")), (HotkeyAction.ToggleRecording, Keys("ManualHKey")), (HotkeyAction.ToggleReplay, Keys("IRToggleHKey"))),
        };
    }

    /// Shortcuts look like "Ctrl+Shift,S".
    public static Recorder Amd(Func<string, object?> value)
    {
        int? Number(string name) => int.TryParse(value(name)?.ToString(), out int n) ? n : null;
        Hotkey? Keys(string name) => value(name) is string { Length: < 60 } text
            && text.Split(new[] { '+', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Vk).ToList() is { Count: > 0 } keys ? Shortcut(keys) : null;
        return new Recorder("AMD Software (Adrenalin)")
        {
            ReplaySeconds = Seconds(Number("InstantReplayDuration")),
            Fps = Rate(Number("FileCustomFrameRate")),
            Folder = Existing(value("CaptureFileOutput") as string),
            Hotkeys = Known((HotkeyAction.SaveReplay, Keys("SaveInstantReplayHotkey")), (HotkeyAction.ToggleRecording, Keys("ToggleDvrRecordingHotkey"))),
        };
    }

    /// Its length is in seconds when the unit is 1, else in megabytes.
    public static Recorder GameBar(Func<string, object?> value) => new("Xbox Game Bar")
    {
        ReplaySeconds = value("HistoricalBufferLengthUnit") is 1 && value("HistoricalBufferLength") is int n ? Seconds(n) : null,
    };

    static Recorder? Obs(string folder)
    {
        string Text(string path) => File.Exists(path) ? File.ReadAllText(path) : "";
        // Newer versions keep what's picked in user.ini.
        var dir = new[] { "user.ini", "global.ini" }.Select(f => Ini(Text(Path.Combine(folder, f))).GetValueOrDefault("Basic/ProfileDir")).FirstOrDefault(d => !string.IsNullOrEmpty(d));
        if (dir == null || dir != Path.GetFileName(dir)) return null;
        var profile = Path.Combine(folder, "basic", "profiles", dir);
        return Obs(Text(Path.Combine(profile, "basic.ini")), Text(Path.Combine(profile, "recordEncoder.json")));
    }

    /// `encoder`: the advanced output's own file for the recording's encoder.
    public static Recorder Obs(string profile, string encoder)
    {
        var ini = Ini(profile);
        string? Get(string key) => ini.GetValueOrDefault(key);
        int? Number(string key) => int.TryParse(Get(key), out int n) ? n : null;
        bool advanced = Get("Output/Mode") == "Advanced";
        string part = advanced ? "AdvOut/" : "SimpleOutput/";
        // "Same as the stream" has no recording encoder of its own.
        bool own = advanced ? Get("AdvOut/RecEncoder") is { } e && e != "none" : Get("SimpleOutput/RecQuality") is { } q && q != "Stream";
        int? kbps = null;
        string? chosen = null;
        if (!advanced && !own) kbps = Number("SimpleOutput/VBitrate");
        else if (advanced && own && encoder.Length > 0)
        {
            using var json = JsonDocument.Parse(encoder);
            var root = json.RootElement;
            // OBS 31 calls it "preset", older versions "preset2".
            foreach (var name in new[] { "preset2", "preset" })
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String) chosen = p.GetString();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("bitrate", out var rate) && rate.TryGetInt32(out int n)
                && root.TryGetProperty("rate_control", out var how) && how.GetString() is "CBR" or "VBR") kbps = n;
        }
        var codec = own ? Get(part + "RecEncoder") ?? "" : "";
        // Only NVIDIA's are numbered, p1 (fastest) to p7. OBS leaves its own default, p5, out of its files.
        if (codec.Contains("nvenc")) chosen ??= "p5"; else chosen = null;
        double? fps = Number("Video/FPSType") switch
        {
            1 => Number("Video/FPSInt"),
            2 => Number("Video/FPSDen") is > 0 and var den ? Number("Video/FPSNum") / (double)den : null,
            _ => double.TryParse((Get("Video/FPSCommon") ?? "").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture, out var common) ? common : null,
        };
        return new Recorder("OBS Studio")
        {
            ReplaySeconds = Seconds(Number(part + "RecRBTime")),
            Fps = Rate(fps is { } f ? (int)Math.Round(f) : null),
            Mbps = kbps is >= 1000 and <= CaptureMath.MaxMbps * 1000 ? (int)Math.Round(kbps.Value / 1000.0) : null,
            Resolution = Number("Video/OutputCY") is { } height && Enum.IsDefined((Resolution)height) && height > 0 ? (Resolution)height : null,
            Codec = codec == "" ? null : codec.Contains("av1") ? VideoCodec.Av1 : codec.Contains("hevc") || codec.Contains("265") ? VideoCodec.Hevc : VideoCodec.H264,
            Preset = chosen switch { "p1" or "p2" => EncoderPreset.Fastest, "p3" or "p4" or "p5" => EncoderPreset.Balanced, "p6" or "p7" => EncoderPreset.Best, _ => null },
            Folder = Existing(Get(part + (advanced ? "RecFilePath" : "FilePath"))),
            Hotkeys = Known((HotkeyAction.SaveReplay, ObsKeys(Get("Hotkeys/ReplayBuffer"), "ReplayBuffer.Save")),
                            (HotkeyAction.ToggleRecording, ObsKeys(Get("Hotkeys/OBSBasic.StartRecording"), "bindings"))),
        };
    }

    /// {"bindings":[{"alt":true,"key":"OBS_KEY_F10"}]}
    static Hotkey? ObsKeys(string? json, string list)
    {
        if (string.IsNullOrEmpty(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(list, out var all) || all.ValueKind != JsonValueKind.Array || all.GetArrayLength() == 0) return null;
        var b = all[0];
        if (!b.TryGetProperty("key", out var key) || key.GetString() is not { } name || !name.StartsWith("OBS_KEY_")) return null;
        var keys = new List<uint>();
        foreach (var (word, vk) in new[] { ("control", 0x11u), ("alt", 0x12u), ("shift", 0x10u), ("command", 0x5Bu) })
            if (b.TryGetProperty(word, out var on) && on.ValueKind == JsonValueKind.True) keys.Add(vk);
        keys.Add(Vk(name["OBS_KEY_".Length..]));
        return Shortcut(keys);
    }

    static Dictionary<string, string> Ini(string text)
    {
        var values = new Dictionary<string, string>();
        string section = "";
        foreach (var line in text.TrimStart('\uFEFF').Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith('[') && line.EndsWith(']')) section = line[1..^1];
            else if (line.IndexOf('=') is > 0 and var at) values[$"{section}/{line[..at]}"] = line[(at + 1)..].Replace(@"\\", @"\");
        }
        return values;
    }

    /// Modifiers and one other key; with neither a modifier nor an F-key it would go off while typing.
    static Hotkey? Shortcut(List<uint> keys)
    {
        uint modifiers = 0, main = 0;
        foreach (uint k in keys)
        {
            uint m = k switch { 0x11 or 0xA2 or 0xA3 => Hotkey.Ctrl, 0x12 or 0xA4 or 0xA5 => Hotkey.Alt, 0x10 or 0xA0 or 0xA1 => Hotkey.Shift, 0x5B or 0x5C => Hotkey.Win, _ => 0 };
            if (m != 0) modifiers |= m;
            else if (main != 0 || k is 0 or > 0xFE) return null;
            else main = k;
        }
        return main != 0 && (modifiers != 0 || Hotkey.IsFunctionKey(main)) ? Hotkey.Make(main, modifiers) : null;
    }

    static uint Vk(string name)
    {
        var n = name.ToUpperInvariant();
        if (n.Length == 1 && char.IsAsciiLetterOrDigit(n[0])) return n[0];
        if (Regex.Match(n, "^F([0-9]{1,2})$") is { Success: true } f && int.Parse(f.Groups[1].Value) is >= 1 and <= 24 and var i) return (uint)(0x6F + i);
        if (Regex.Match(n, "^NUM(PAD)?([0-9])$") is { Success: true } p) return 0x60u + (uint)(n[^1] - '0');
        return n switch
        {
            "CTRL" or "CONTROL" => 0x11, "ALT" => 0x12, "SHIFT" => 0x10, "WIN" => 0x5B,
            "INSERT" => 0x2D, "DELETE" => 0x2E, "HOME" => 0x24, "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
            "SPACE" => 0x20, "PAUSE" => 0x13, "PRINT" or "PRINTSCREEN" => 0x2C, "SCROLLLOCK" => 0x91, _ => 0,
        };
    }

    static int? Seconds(int? n) => n is >= 5 and <= 3600 ? n : null;
    static int? Rate(int? n) => n is >= 10 and <= Settings.MaxFps ? n : null;
    static string? Existing(string? folder)
    {
        folder = Environment.ExpandEnvironmentVariables(folder ?? "").Trim();
        return Path.IsPathFullyQualified(folder) && Directory.Exists(folder) ? Path.GetFullPath(folder) : null;
    }
    static Dictionary<HotkeyAction, Hotkey> Known(params (HotkeyAction Action, Hotkey? Key)[] keys) =>
        keys.Where(k => k.Key != null).ToDictionary(k => k.Action, k => k.Key!);

    /// Shortcuts that no other action of Rewind has already.
    IEnumerable<KeyValuePair<HotkeyAction, Hotkey>> Free(Settings s) => Hotkeys.Where(h => HotkeyActions.All.All(a =>
        a == h.Key || s.Hotkey(a) is var other && (other.Vk != h.Value.Vk || other.Modifiers != h.Value.Modifiers)));
    VideoCodec? Usable => Codec == VideoCodec.Av1 && !VideoEncoder.HasHardwareEncoder(VideoCodec.Av1) ? null : Codec;

    /// What Import changes, a line each.
    public string Describe(Settings s) => string.Join("\n", new[]
    {
        ReplaySeconds is { } n ? $"Replay length: {Format.Duration(n)}" : null,
        Fps is { } f ? $"Frame rate: {f} fps" : null,
        Resolution is { } r ? $"Resolution: {r.Label()}" : null,
        Usable is { } c ? $"Codec: {c.Label()}" : null,
        Preset is { } p ? $"Encoder preset: {p.Label()}" : null,
        Mbps is { } m ? $"Bitrate: {m} Mbps" : null,
    }.Concat(Free(s).Select(h => $"{h.Key.Label()}: {h.Value.Display}")).OfType<string>());

    public void Apply(Settings s, bool folder)
    {
        if (ReplaySeconds is { } n) s.ReplaySeconds = n;
        if (Fps is { } f) s.Fps = f;
        if (Resolution is { } r) s.Resolution = r;
        if (Usable is { } c) s.Codec = c;
        if (Preset is { } p) s.EncoderPreset = p;
        if (Mbps is { } m) { s.CustomMbps = m; s.Quality = Quality.Custom; }
        foreach (var (action, key) in Free(s).ToList()) s.SetHotkey(key, action);
        if (folder && Folder != null) s.OutputDirectory = Folder;
    }
}
