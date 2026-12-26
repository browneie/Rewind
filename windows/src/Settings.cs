using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rewind;

sealed class RewindException(string message, int hresult = 0) : Exception(message)
{
    public int Code { get; } = hresult;
}

enum VideoCodec { H264, Hevc, Av1 }

enum Quality { Medium, High, VeryHigh, Ultra, Custom }

/// Overlay layouts, chosen in Settings → Overlay. "Panes" is the saved name for Split, as on macOS. Tiles is
/// gone; settings that still say "tiles" open as Console.
enum OverlayLayout { Classic, Tiles, Panes, Console, Sidebar, Text }

/// Light, dark or the system's, for the Sidebar layout.
enum OverlayAppearance { System, Light, Dark }

/// What Trim saves: the original stream (no re-encode) or a new encode in another codec.
/// How much work the graphics card puts into each frame. Best is what Rewind always used.
enum EncoderPreset { Best, Balanced, Fastest }

enum ExportFormat { Original, H264, Hevc, Av1 }

enum Resolution { Native = 0, P2160 = 2160, P1440 = 1440, P1080 = 1080, P720 = 720 }

enum AudioTrack { System = 0, Mic = 1 }

static class Labels
{
    public static string Label(this VideoCodec c) => c switch
    {
        VideoCodec.H264 => "H.264 (most compatible)",
        VideoCodec.Hevc => "HEVC / H.265 (smaller files)",
        _ => "AV1 (smallest files)",
    };
    public static string Short(this VideoCodec c) => c switch { VideoCodec.H264 => "H.264", VideoCodec.Hevc => "HEVC", _ => "AV1" };

    public static string Label(this EncoderPreset p) => p switch
    {
        EncoderPreset.Best => "Best quality",
        EncoderPreset.Balanced => "Balanced",
        _ => "Fastest (lightest on the GPU)",
    };

    public static string Label(this Quality q) => q switch
    {
        Quality.Medium => "Medium",
        Quality.High => "High",
        Quality.VeryHigh => "Very high",
        Quality.Ultra => "Ultra",
        _ => "Custom bitrate",
    };

    public static double BitsPerPixel(this Quality q) => q switch
    {
        Quality.Medium => 0.04,
        Quality.High => 0.07,
        Quality.VeryHigh => 0.10,
        _ => 0.15,
    };

    public static string Label(this Resolution r) => r == Resolution.Native ? "Native" : $"{(int)r}p";

    /// The layouts offered in Settings, in order.
    public static readonly OverlayLayout[] Layouts = { OverlayLayout.Classic, OverlayLayout.Panes, OverlayLayout.Console, OverlayLayout.Sidebar, OverlayLayout.Text };

    public static string Name(this OverlayLayout l) => l switch
    {
        OverlayLayout.Classic => "Classic",
        OverlayLayout.Console or OverlayLayout.Tiles => "Console",
        OverlayLayout.Sidebar => "Sidebar",
        OverlayLayout.Text => "Text",
        _ => "Split",
    };
    public static string Label(this OverlayLayout l) => l switch
    {
        OverlayLayout.Classic => "Classic (ShadowPlay-style)",
        OverlayLayout.Console or OverlayLayout.Tiles => "Console (one solid panel)",
        OverlayLayout.Sidebar => "Sidebar (slides in from the right)",
        OverlayLayout.Text => "Text (plain words over a soft blur)",
        _ => "Split (actions beside a player)",
    };

    public static string Label(this OverlayAppearance a) => a switch
    {
        OverlayAppearance.Light => "Light",
        OverlayAppearance.Dark => "Dark",
        _ => "Match Windows",
    };

    public static string Short(this OverlayAppearance a) => a switch { OverlayAppearance.Light => "Light", OverlayAppearance.Dark => "Dark", _ => "Auto" };

    public static string Label(this ExportFormat f) => f switch
    {
        ExportFormat.Original => "Original",
        ExportFormat.H264 => "H.264",
        ExportFormat.Hevc => "HEVC",
        _ => "AV1",
    };

    public static VideoCodec? Codec(this ExportFormat f) => f switch
    {
        ExportFormat.H264 => VideoCodec.H264,
        ExportFormat.Hevc => VideoCodec.Hevc,
        ExportFormat.Av1 => VideoCodec.Av1,
        _ => null,
    };
}

/// A game's own video settings (Settings → Video → Settings per game).
sealed record GameSettings(string Name, int Fps, Quality Quality, Resolution Resolution);

record struct CaptureSignature(
    string DisplayId,
    string AppId,
    string AppName,
    bool AppRunning,
    int Fps,
    Quality Quality,
    int CustomMbps,
    VideoCodec Codec,
    Resolution Resolution,
    bool ShowCursor,
    bool SystemAudio,
    bool Microphone,
    bool GameCapture = false,
    EncoderPreset Preset = EncoderPreset.Best);

static class CaptureMath
{
    public static (int W, int H) OutputSize((int W, int H) native, Resolution resolution, VideoCodec codec)
    {
        double w = native.W, h = native.H;
        if (resolution != Resolution.Native && h > (int)resolution)
        {
            double s = (int)resolution / h;
            w *= s; h *= s;
        }
        // Hardware H.264 encoders (NVENC, Quick Sync, AMF) top out at 4096 px; HEVC and AV1 go to 8K.
        double maxDim = codec == VideoCodec.H264 ? 4096 : 8192;
        if (Math.Max(w, h) > maxDim)
        {
            double s = maxDim / Math.Max(w, h);
            w *= s; h *= s;
        }
        return (Math.Max(2, (int)w & ~1), Math.Max(2, (int)h & ~1));
    }

    public const int MinMbps = 1, MaxMbps = 150;

    public static int Bitrate((int W, int H) size, int fps, Quality quality, VideoCodec codec, int customMbps = 0)
    {
        if (quality == Quality.Custom) return Math.Clamp(customMbps, MinMbps, MaxMbps) * 1_000_000;
        double bps = (double)size.W * size.H * fps * quality.BitsPerPixel();
        if (codec == VideoCodec.Hevc) bps *= 0.7;
        else if (codec == VideoCodec.Av1) bps *= 0.6;
        return (int)Math.Min(Math.Max(bps, 2_000_000), 150_000_000);
    }

    public static (int W, int H) NativePixelSize(string displayId)
    {
        var d = Displays.Find(displayId);
        return d is null ? (1920, 1080) : (d.Bounds.Width, d.Bounds.Height);
    }
}


sealed record Hotkey(uint Vk, uint Modifiers, string Display)
{
    public const uint Alt = 0x1, Ctrl = 0x2, Shift = 0x4, Win = 0x8;

    public static readonly Hotkey None = new(0, 0, "No bind set");
    [JsonIgnore] public bool IsSet => Vk != 0;

    public static string ModifierText(uint m)
    {
        var s = new StringBuilder();
        if ((m & Ctrl) != 0) s.Append("Ctrl+");
        if ((m & Alt) != 0) s.Append("Alt+");
        if ((m & Shift) != 0) s.Append("Shift+");
        if ((m & Win) != 0) s.Append("Win+");
        return s.ToString();
    }

    public static bool IsFunctionKey(uint vk) => vk is >= 0x70 and <= 0x87;

    public static string KeyName(uint vk)
    {
        if (IsFunctionKey(vk)) return "F" + (vk - 0x6F);
        if (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        string? special = vk switch
        {
            0x20 => "Space", 0x0D => "Enter", 0x09 => "Tab", 0x08 => "Backspace", 0x2E => "Delete", 0x2D => "Insert",
            0x25 => "Left", 0x27 => "Right", 0x26 => "Up", 0x28 => "Down",
            0x24 => "Home", 0x23 => "End", 0x21 => "PgUp", 0x22 => "PgDn",
            0x2C => "PrtScn", 0x13 => "Pause", 0x91 => "ScrollLock",
            >= 0x60 and <= 0x69 => "Num" + (vk - 0x60),
            0x6A => "Num*", 0x6B => "Num+", 0x6D => "Num-", 0x6E => "Num.", 0x6F => "Num/",
            _ => null,
        };
        if (special != null) return special;
        uint scan = Native.MapVirtualKey(vk, 0);
        var sb = new StringBuilder(32);
        if (scan != 0 && Native.GetKeyNameText((int)(scan << 16), sb, sb.Capacity) > 0) return sb.ToString();
        return $"Key {vk:X2}";
    }

    public static Hotkey Make(uint vk, uint mods) => new(vk, mods, ModifierText(mods) + KeyName(vk));
}

enum HotkeyAction { ToggleOverlay, SaveReplay, ToggleReplay, ToggleRecording, Screenshot }

static class HotkeyActions
{
    public static readonly HotkeyAction[] All = Enum.GetValues<HotkeyAction>();

    public static string Key(this HotkeyAction a) => a switch
    {
        HotkeyAction.ToggleOverlay => "toggleOverlay",
        HotkeyAction.SaveReplay => "saveReplay",
        HotkeyAction.ToggleReplay => "toggleReplay",
        HotkeyAction.ToggleRecording => "toggleRecording",
        _ => "screenshot",
    };

    public static string Label(this HotkeyAction a) => a switch
    {
        HotkeyAction.ToggleOverlay => "Show / hide overlay",
        HotkeyAction.SaveReplay => "Save instant replay",
        HotkeyAction.ToggleReplay => "Turn instant replay on / off",
        HotkeyAction.ToggleRecording => "Start / stop recording",
        _ => "Take screenshot",
    };

    public static Hotkey DefaultHotkey(this HotkeyAction a) => a switch
    {
        HotkeyAction.ToggleOverlay => Hotkey.Make(0x5A, Hotkey.Alt),
        HotkeyAction.SaveReplay => Hotkey.Make(0x79, Hotkey.Alt),
        HotkeyAction.ToggleReplay => Hotkey.Make(0x79, Hotkey.Alt | Hotkey.Shift),
        HotkeyAction.ToggleRecording => Hotkey.Make(0x78, Hotkey.Alt),
        _ => Hotkey.Make(0x70, Hotkey.Alt),
    };
}


sealed class Settings : INotifyPropertyChanged
{
    // Lazy, so the static path and JSON options below exist before the first load.
    static Settings? shared;
    public static Settings Shared => shared ??= Load();

    /// For --render-ui: default settings that are never read from or written to disk.
    public static void UseDefaults() => shared = new Settings(new Data()) { readOnly = true };
    bool readOnly;

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Rewind", "settings.json");

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? Changed;
    public event Action? HotkeysChanged;

    sealed class Data
    {
        public string DisplayId { get; set; } = "";
        public string CaptureAppId { get; set; } = "";
        public string CaptureAppName { get; set; } = "";
        public int Fps { get; set; } = 60;
        public Quality Quality { get; set; } = Quality.High;
        public VideoCodec Codec { get; set; } = VideoCodec.H264;
        public EncoderPreset EncoderPreset { get; set; }
        public Resolution Resolution { get; set; } = Resolution.Native;
        public bool ShowCursor { get; set; } = true;
        public bool GameCapture { get; set; }
        public bool SystemAudio { get; set; } = true;
        public bool Microphone { get; set; }
        public bool MixMicrophone { get; set; } = true;
        public int ReplaySeconds { get; set; } = 120;
        public bool StartReplayOnLaunch { get; set; } = true;
        public bool BackupFavorites { get; set; }
        public string BackupFolder { get; set; } = "";
        public bool LongReplay { get; set; }
        public int LongReplayGB { get; set; } = 50;
        public bool LongReplayEverything { get; set; }
        public bool FullscreenAppsAreGames { get; set; } = true;

        public bool AutoCleanup { get; set; }
        public int CleanupDays { get; set; } = 14;
        public List<string> AppPrefixes { get; set; } = new();
        public string? OutputDirectory { get; set; }
        public Dictionary<string, Hotkey> Hotkeys { get; set; } = new();
        public OverlayLayout OverlayLayout { get; set; } = OverlayLayout.Panes;
        public uint AccentColor { get; set; } = Theme.DefaultAccent;
        public double OverlayDim { get; set; } = 0.6;
        public bool ShowHotkeys { get; set; } = true;
        public double PlayerSize { get; set; } = Theme.DefaultPlayerSize;
        public int CustomMbps { get; set; } = 20;
        public int ShareLimitMB { get; set; } = 10;
        public bool ShareLimitCustom { get; set; }
        public bool CheckForUpdates { get; set; } = true;
        public OverlayAppearance OverlayAppearance { get; set; } = OverlayAppearance.System;
        /// A format, or the id of an add-on. As text, so one that's gone can't keep the settings from loading.
        public string SaveAs { get; set; } = "";
        public int ExportQuality { get; set; } = 65;
        public bool RecordInputs { get; set; }
        public bool SessionRecap { get; set; } = true;
        public InputKeys InputKeys { get; set; } = InputLabels.Usual;
        public InputPlace InputPlace { get; set; }
        public bool Blur { get; set; }
        public List<BlurPreset> BlurPresets { get; set; } = Rewind.BlurPreset.Usual();
        public string BlurPreset { get; set; } = "";
        public string BlurVersion { get; set; } = BlurRelease.Known.Version;
        public bool PhoneAccess { get; set; }
        public string PhoneKey { get; set; } = "";
        public string? NotesSeen { get; set; }
        public Dictionary<string, GameSettings> Games { get; set; } = new();
    }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    Data d;
    Settings(Data data) { d = data; }

    static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath), Json);
                if (data != null) return new Settings(Sanitize(data));
            }
        }
        catch (Exception e) { Log.Error("loading settings", e); }
        var fresh = new Settings(new Data());
        // Someone new has nothing to catch up on.
        if (!File.Exists(FilePath) && !Directory.Exists(fresh.OutputDirectory)) fresh.NotesSeen = Updater.CurrentVersion;
        return fresh;
    }

    static Data Sanitize(Data x)
    {
        x.Fps = x.Fps <= 0 ? 60 : Math.Clamp(x.Fps, MinFps, MaxFps);
        if (x.ReplaySeconds is < 5 or > 3600) x.ReplaySeconds = 120;
        x.BackupFolder ??= "";
        x.LongReplayGB = Math.Clamp(x.LongReplayGB, 1, 10_000);
        x.Hotkeys ??= new();
        x.AppPrefixes ??= new();
        x.PhoneKey ??= "";
        x.Games ??= new();
        x.BlurPresets = x.BlurPresets?.Where(p => p is { Name.Length: > 0, Values: not null }).ToList() ?? new();
        if (x.BlurPresets.Count == 0) x.BlurPresets = Rewind.BlurPreset.Usual();
        x.BlurPreset ??= "";
        x.SaveAs ??= "";
        foreach (var bad in x.Games.Where(g => g.Value == null).Select(g => g.Key).ToList()) x.Games.Remove(bad);
        x.CleanupDays = Math.Max(1, x.CleanupDays);
        x.ShareLimitMB = Math.Clamp(x.ShareLimitMB, 0, MaxShareLimitMB);
        x.DisplayId ??= "";
        x.CaptureAppId ??= "";
        x.CaptureAppName ??= "";
        x.AccentColor &= 0xFFFFFF;
        x.OverlayDim = double.IsFinite(x.OverlayDim) ? Math.Clamp(x.OverlayDim, 0, 0.9) : 0.6;
        x.PlayerSize = double.IsFinite(x.PlayerSize) ? Math.Clamp(x.PlayerSize, Theme.MinPlayerSize, Theme.MaxPlayerSize) : Theme.DefaultPlayerSize;
        x.CustomMbps = Math.Clamp(x.CustomMbps, CaptureMath.MinMbps, CaptureMath.MaxMbps);
        if (x.OverlayLayout == OverlayLayout.Tiles) x.OverlayLayout = OverlayLayout.Console;
        x.ExportQuality = Math.Clamp(x.ExportQuality, 0, 100);
        return x;
    }

    void Save()
    {
        if (readOnly) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) { Log.Error("saving settings", e); }
    }

    void Set<T>(T current, T value, Action<T> assign, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        Save();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        Changed?.Invoke();
    }

    public string DisplayId { get => d.DisplayId; set => Set(d.DisplayId, value ?? "", v => d.DisplayId = v); }
    public string CaptureAppId { get => d.CaptureAppId; set => Set(d.CaptureAppId, value ?? "", v => d.CaptureAppId = v); }
    public string CaptureAppName { get => d.CaptureAppName; set => Set(d.CaptureAppName, value ?? "", v => d.CaptureAppName = v); }
    public const int MinFps = 1, MaxFps = 360;
    public int Fps { get => d.Fps; set => Set(d.Fps, Math.Clamp(value, MinFps, MaxFps), v => d.Fps = v); }
    public Quality Quality { get => d.Quality; set => Set(d.Quality, value, v => d.Quality = v); }
    public VideoCodec Codec { get => d.Codec; set => Set(d.Codec, value, v => d.Codec = v); }
    public EncoderPreset EncoderPreset { get => d.EncoderPreset; set => Set(d.EncoderPreset, value, v => d.EncoderPreset = v); }
    public Resolution Resolution { get => d.Resolution; set => Set(d.Resolution, value, v => d.Resolution = v); }
    public bool ShowCursor { get => d.ShowCursor; set => Set(d.ShowCursor, value, v => d.ShowCursor = v); }
    /// Capture a chosen app through OBS Studio's game capture hook (ObsGameCapture) instead of its window. Off by default.
    public bool GameCapture { get => d.GameCapture; set => Set(d.GameCapture, value, v => d.GameCapture = v); }
    public bool SystemAudio { get => d.SystemAudio; set => Set(d.SystemAudio, value, v => d.SystemAudio = v); }
    public bool Microphone { get => d.Microphone; set => Set(d.Microphone, value, v => d.Microphone = v); }
    public bool MixMicrophone { get => d.MixMicrophone; set => Set(d.MixMicrophone, value, v => d.MixMicrophone = v); }
    public int ReplaySeconds { get => d.ReplaySeconds; set => Set(d.ReplaySeconds, value, v => d.ReplaySeconds = v); }
    public bool StartReplayOnLaunch { get => d.StartReplayOnLaunch; set => Set(d.StartReplayOnLaunch, value, v => d.StartReplayOnLaunch = v); }
    /// Copy starred clips to BackupFolder too (Backup).
    public bool BackupFavorites { get => d.BackupFavorites; set => Set(d.BackupFavorites, value, v => d.BackupFavorites = v); }
    public string BackupFolder { get => d.BackupFolder; set => Set(d.BackupFolder, value ?? "", v => d.BackupFolder = v); }
    /// Keep older footage on the drive, up to this many GB (ReplayBuffer.Long): of games, or of everything on screen.
    public bool LongReplay { get => d.LongReplay; set => Set(d.LongReplay, value, v => d.LongReplay = v); }
    public int LongReplayGB { get => d.LongReplayGB; set => Set(d.LongReplayGB, Math.Clamp(value, 1, 10_000), v => d.LongReplayGB = v); }
    public bool LongReplayEverything { get => d.LongReplayEverything; set => Set(d.LongReplayEverything, value, v => d.LongReplayEverything = v); }
    /// Windows doesn't say what's a game, so this is on, unlike on the Mac.
    public bool FullscreenAppsAreGames { get => d.FullscreenAppsAreGames; set => Set(d.FullscreenAppsAreGames, value, v => d.FullscreenAppsAreGames = v); }

    public bool AutoCleanup { get => d.AutoCleanup; set => Set(d.AutoCleanup, value, v => d.AutoCleanup = v); }
    public int CleanupDays { get => d.CleanupDays; set => Set(d.CleanupDays, Math.Max(1, value), v => d.CleanupDays = v); }
    public OverlayLayout OverlayLayout { get => d.OverlayLayout; set => Set(d.OverlayLayout, value == OverlayLayout.Tiles ? OverlayLayout.Console : value, v => d.OverlayLayout = v); }
    /// Light, dark or the system's, for the Sidebar layout.
    public OverlayAppearance OverlayAppearance { get => d.OverlayAppearance; set => Set(d.OverlayAppearance, value, v => d.OverlayAppearance = v); }
    /// Trim's "Save as" and its quality 0–100, remembered between uses.
    public ExportFormat ExportFormat
    {
        get => AddonStore.Formats.FirstOrDefault(f => f.ToString() == d.SaveAs);
        set => Set(d.SaveAs, value.ToString(), v => d.SaveAs = v);
    }
    /// The add-on Trim saves with instead.
    public Addon? ExportAddon
    {
        get => AddonStore.TrimAddons.FirstOrDefault(a => a.Id == d.SaveAs);
        set => Set(d.SaveAs, value?.Id ?? "", v => d.SaveAs = v);
    }
    public int ExportQuality { get => d.ExportQuality; set => Set(d.ExportQuality, Math.Clamp(value, 0, 100), v => d.ExportQuality = v); }
    /// 0xRRGGBB; used for Instant Replay, highlights and notifications.
    public uint AccentColor { get => d.AccentColor; set => Set(d.AccentColor, value & 0xFFFFFF, v => d.AccentColor = v); }
    public double OverlayDim { get => d.OverlayDim; set => Set(d.OverlayDim, Math.Clamp(value, 0, 0.9), v => d.OverlayDim = v); }
    public bool ShowHotkeys { get => d.ShowHotkeys; set => Set(d.ShowHotkeys, value, v => d.ShowHotkeys = v); }
    /// Width of the Split / Gallery player, before the overlay's scale.
    public double PlayerSize { get => d.PlayerSize; set => Set(d.PlayerSize, Math.Clamp(value, Theme.MinPlayerSize, Theme.MaxPlayerSize), v => d.PlayerSize = v); }
    /// Bitrate in Mbps when Quality is "Custom bitrate".
    public int CustomMbps { get => d.CustomMbps; set => Set(d.CustomMbps, Math.Clamp(value, CaptureMath.MinMbps, CaptureMath.MaxMbps), v => d.CustomMbps = v); }
    /// Copied clips bigger than this many MB are shrunk to fit first (0 = no limit). See ClipSharer.
    public int ShareLimitMB { get => d.ShareLimitMB; set => Set(d.ShareLimitMB, Math.Clamp(value, 0, MaxShareLimitMB), v => d.ShareLimitMB = v); }
    /// The limit was typed in rather than picked from ClipSharer.PresetsMB.
    public bool ShareLimitCustom { get => d.ShareLimitCustom; set => Set(d.ShareLimitCustom, value, v => d.ShareLimitCustom = v); }
    public const int MaxShareLimitMB = 10_000;
    /// Check GitHub for a newer version when Rewind starts.
    public bool CheckForUpdates { get => d.CheckForUpdates; set => Set(d.CheckForUpdates, value, v => d.CheckForUpdates = v); }
    /// Note keys and clicks while a game is in front (InputRecorder).
    public bool RecordInputs { get => d.RecordInputs; set => Set(d.RecordInputs, value, v => d.RecordInputs = v); }
    /// Which ones, and where they're drawn.
    public InputKeys InputKeys { get => d.InputKeys; set => Set(d.InputKeys, value, v => d.InputKeys = v); }
    public InputPlace InputPlace { get => d.InputPlace; set => Set(d.InputPlace, value, v => d.InputPlace = v); }
    /// Motion blur in Trim.
    public bool Blur { get => d.Blur; set => Set(d.Blur, value, v => d.Blur = v); }
    /// Never empty.
    public IReadOnlyList<BlurPreset> BlurPresets => d.BlurPresets;
    public BlurPreset BlurNow => d.BlurPresets.FirstOrDefault(p => p.Name == d.BlurPreset) ?? d.BlurPresets[0];
    public void PickBlur(string name) => Set(d.BlurPreset, name, v => d.BlurPreset = v);
    /// Changes the preset that's picked; null removes it, unless it's the last.
    public void SetBlur(BlurPreset? to)
    {
        int i = d.BlurPresets.IndexOf(BlurNow);
        if (to != null) { d.BlurPresets[i] = to; d.BlurPreset = to.Name; }
        else if (d.BlurPresets.Count > 1) d.BlurPresets.RemoveAt(i);
        Save();
        Changed?.Invoke();
    }
    /// Adds a preset under its name, or "name 2" when that's taken, and picks it.
    public void AddBlur(BlurPreset p)
    {
        d.BlurPresets.Add(p with { Name = FreeBlurName(p.Name) });
        d.BlurPreset = d.BlurPresets[^1].Name;
        Save();
        Changed?.Invoke();
    }
    public string FreeBlurName(string name)
    {
        var free = name;
        for (int n = 2; d.BlurPresets.Any(p => p.Name == free); n++) free = $"{name} {n}";
        return free;
    }
    /// The version of f0e blur that Rewind installed.
    public string BlurVersion { get => d.BlurVersion; set => Set(d.BlurVersion, value, v => d.BlurVersion = v); }
    /// Offer a game's new clips for review when it closes.
    public bool SessionRecap { get => d.SessionRecap; set => Set(d.SessionRecap, value, v => d.SessionRecap = v); }
    /// Phone access, and the secret in its address.
    public bool PhoneAccess { get => d.PhoneAccess; set => Set(d.PhoneAccess, value, v => d.PhoneAccess = v); }
    /// The newest version whose changes were shown (WhatsNew). null when Rewind was used before it kept track.
    public string? NotesSeen { get => d.NotesSeen; set => Set(d.NotesSeen, value, v => d.NotesSeen = v); }
    public string PhoneKey { get => d.PhoneKey; set => Set(d.PhoneKey, value ?? "", v => d.PhoneKey = v); }
    /// Video settings for some games, by AppTarget key.
    public IReadOnlyDictionary<string, GameSettings> Games => d.Games;
    public void SetGame(string key, GameSettings? g)
    {
        if (g == null) d.Games.Remove(key); else d.Games[key] = g;
        Save();
        Changed?.Invoke();
    }
    /// The last of those games to come to the front, until it quits. Not saved.
    public string ActiveGame { get; private set; } = "";
    public void SetActiveGame(string key) { if (ActiveGame == key) return; ActiveGame = key; Changed?.Invoke(); }

    /// App names used to name clips ("Roblox"), so cleanup and Recent clips still recognise those files.
    public IReadOnlyList<string> AppPrefixes => d.AppPrefixes;

    /// File name prefix for clips of an app: its name as the app spells it, made safe for a file name.
    public string? ClipPrefix(string appName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(appName.Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray()).Trim().Trim('.').Trim();
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3" };
        if (cleaned.Length == 0 || reserved.Contains(cleaned, StringComparer.OrdinalIgnoreCase) ||
            Cleanup.BuiltInPrefixes.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) return null;
        if (!d.AppPrefixes.Contains(cleaned))
        {
            d.AppPrefixes.Add(cleaned);
            Save();
        }
        return cleaned;
    }

    public string OutputDirectory
    {
        get => string.IsNullOrEmpty(d.OutputDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Rewind")
            : d.OutputDirectory;
        set => Set(d.OutputDirectory, value, v => d.OutputDirectory = v);
    }

    public Hotkey Hotkey(HotkeyAction a) => d.Hotkeys.TryGetValue(a.Key(), out var h) ? h : a.DefaultHotkey();

    public void SetHotkey(Hotkey h, HotkeyAction a)
    {
        d.Hotkeys[a.Key()] = h;
        Save();
        HotkeysChanged?.Invoke();
        Changed?.Invoke();
    }

    public void ResetHotkeys()
    {
        d.Hotkeys.Clear();
        Save();
        HotkeysChanged?.Invoke();
        Changed?.Invoke();
    }

    public void ClearHotkey(HotkeyAction a) => SetHotkey(Rewind.Hotkey.None, a);

    /// "Alt+F10 to save", or "" when that action has no shortcut.
    public string HotkeyHint(HotkeyAction a, string what)
    {
        var h = Hotkey(a);
        return h.IsSet ? $"{h.Display} {what}" : "";
    }

    public CaptureSignature CaptureSignature => new(
        DisplayId, CaptureAppId, CaptureAppName,
        AppRunning: CaptureAppId.Length > 0 && AppTarget.IsRunning(CaptureAppId),
        Math.Clamp(Active?.Fps ?? Fps, MinFps, MaxFps), Active?.Quality ?? Quality, CustomMbps, Codec, Active?.Resolution ?? Resolution,
        ShowCursor, SystemAudio, Microphone, GameCapture, EncoderPreset);
    GameSettings? Active => d.Games.GetValueOrDefault(ActiveGame);
}


/// A connected screen, numbered the way Windows Settings → Display does.
sealed record DisplayInfo(string Id, int Number, IntPtr Handle, Native.RECT Bounds, Native.RECT Work, bool Primary, string Model)
{
    public string Short => $"Display {Number}";
    public string Label => $"Display {Number} · {(Model.Length > 0 ? Model : Primary ? "Main display" : "Monitor")} ({Bounds.Width}×{Bounds.Height})";
}

static class Displays
{
    public static List<DisplayInfo> All()
    {
        var list = new List<DisplayInfo>();
        Dictionary<string, string>? models = null;
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(h, ref mi))
            {
                var digits = new string(mi.szDevice.Where(char.IsDigit).ToArray());
                int n = int.TryParse(digits, out var v) ? v : list.Count + 1;
                models ??= Native.MonitorNames();
                list.Add(new DisplayInfo(mi.szDevice, n, h, mi.rcMonitor, mi.rcWork, (mi.dwFlags & Native.MONITORINFOF_PRIMARY) != 0,
                    models.GetValueOrDefault(mi.szDevice, "")));
            }
            return true;
        }, IntPtr.Zero);
        return list.OrderBy(x => x.Number).ToList();
    }

    /// The display a saved choice points at, or null when it's disconnected ("" is always the main display).
    public static DisplayInfo? Connected(string id) => id.Length == 0 ? Find(id) : All().FirstOrDefault(x => x.Id == id);

    public static DisplayInfo? Find(string id)
    {
        var all = All();
        return (id.Length > 0 ? all.FirstOrDefault(x => x.Id == id) : null) ?? all.FirstOrDefault(x => x.Primary) ?? all.FirstOrDefault();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE mode);

    /// How many times a second the display (the fallback display when an app is chosen) refreshes; 0 if unknown.
    public static int RefreshRate(string id)
    {
        var d = Find(id);
        if (d == null) return 0;
        var mode = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        return EnumDisplaySettings(d.Id, -1 /* ENUM_CURRENT_SETTINGS */, ref mode) && mode.dmDisplayFrequency > 1 ? mode.dmDisplayFrequency : 0;
    }
}


sealed record AppWindow(IntPtr Hwnd, uint Pid, string Key, string Name, string? ExePath, Native.RECT Bounds);

/// Identifies an app to capture by its executable name (e.g. "javaw.exe"), the closest Windows
/// equivalent of a bundle ID that stays the same across launches.
static class AppTarget
{
    public static string Key(string exePath) => Path.GetFileName(exePath).ToLowerInvariant();

    public static bool IsRunning(string key)
    {
        var name = Path.GetFileNameWithoutExtension(key);
        var procs = Process.GetProcessesByName(name);
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    public static List<AppWindow> Windows()
    {
        var list = new List<AppWindow>();
        uint me = (uint)Environment.ProcessId;
        var paths = new Dictionary<uint, string?>();
        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd) || Native.IsCloaked(hwnd)) return true;
            if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return true;
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == me) return true;
            var r = Native.VisibleBounds(hwnd);
            if (r.Width <= 50 || r.Height <= 50) return true;
            if (!paths.TryGetValue(pid, out var path)) paths[pid] = path = Native.ProcessPath(pid);
            if (path == null) return true;
            list.Add(new AppWindow(hwnd, pid, Key(path), DisplayName(path, Native.WindowTitle(hwnd)), path, r));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static List<AppWindow> Pickable() =>
        Windows().Where(w => w.Key != "explorer.exe" && w.Key != "applicationframehost.exe" && w.Key != "textinputhost.exe")
            .GroupBy(w => w.Key)
            .Select(g => g.OrderByDescending(w => w.Bounds.Width * w.Bounds.Height).First())
            .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    public static AppWindow? FindWindow(string key) =>
        Windows().Where(w => w.Key == key && !Native.IsIconic(w.Hwnd))
            .OrderByDescending(w => (long)w.Bounds.Width * w.Bounds.Height)
            .FirstOrDefault();

    static readonly Dictionary<string, string> NameCache = new(StringComparer.OrdinalIgnoreCase);

    // Games that run inside a runtime (Minecraft in javaw.exe) would all be called "Java(TM) Platform SE binary",
    // so those are named from their window title instead: "Lunar Client 1.8.9 (v3)" → "Lunar Client".
    static readonly HashSet<string> RuntimeHosts = new(StringComparer.OrdinalIgnoreCase)
        { "java.exe", "javaw.exe", "python.exe", "pythonw.exe", "node.exe", "electron.exe" };

    public static string DisplayName(string exePath, string? windowTitle = null)
    {
        if (RuntimeHosts.Contains(Path.GetFileName(exePath)) && TitleName(windowTitle) is { } fromTitle) return fromTitle;
        lock (NameCache)
        {
            if (NameCache.TryGetValue(exePath, out var cached)) return cached;
            string name;
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription?.Trim();
                name = string.IsNullOrEmpty(desc) ? Path.GetFileNameWithoutExtension(exePath) : desc;
            }
            catch { name = Path.GetFileNameWithoutExtension(exePath); }
            NameCache[exePath] = name;
            return name;
        }
    }

    static string? TitleName(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        int cut = title.IndexOfAny(new[] { '(', '[', '|', '-', '—' });
        var name = cut > 0 ? title[..cut] : title;
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeWhile(w => !char.IsDigit(w[0])).ToArray();
        var result = string.Join(' ', words).Trim('*', ' ', ':');
        return result.Length > 0 ? result : null;
    }
}
