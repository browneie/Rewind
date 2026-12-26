using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Rewind;

/// The pages of Settings: Console lists them, Sidebar groups them into tabs, the window shows them all.
enum SettingsPage { Capture, Video, Audio, Replay, Saving, Overlay, Hotkeys, Addons, General }

/// Sidebar's tabs; each holds one or more pages.
enum SettingsTab { Recording, Replay, Overlay, Hotkeys, Addons, General }

static class SettingsPages
{
    public static readonly SettingsPage[] All = Enum.GetValues<SettingsPage>();
    public static readonly SettingsTab[] Tabs = Enum.GetValues<SettingsTab>();

    public static string Title(this SettingsPage p) => p switch
    {
        SettingsPage.Replay => "Instant Replay",
        SettingsPage.Addons => "Add-ons",
        _ => p.ToString(),
    };

    /// Current value in a few characters, for Console's list of pages.
    public static string Summary(this SettingsPage p)
    {
        var s = Settings.Shared;
        return p switch
        {
            SettingsPage.Capture => s.CaptureAppId.Length == 0 ? Displays.Connected(s.DisplayId)?.Short ?? "Display" : s.CaptureAppName,
            SettingsPage.Video => $"{s.Fps} fps · {s.Codec.Short()}",
            SettingsPage.Audio => s.SystemAudio ? (s.Microphone ? "System + mic" : "System") : (s.Microphone ? "Mic" : "Off"),
            SettingsPage.Replay => Format.Duration(s.ReplaySeconds),
            SettingsPage.Saving => s.AutoCleanup ? $"{s.CleanupDays} days" : "Keep all",
            SettingsPage.Overlay => s.OverlayLayout.Name(),
            SettingsPage.Hotkeys => s.Hotkey(HotkeyAction.ToggleOverlay) is { IsSet: true } h ? h.Display : "—",
            SettingsPage.Addons => $"{(s.Blur ? 1 : 0) + AddonStore.Installed.Count} on",
            _ => "v" + Updater.CurrentVersion,
        };
    }

    public static string Title(this SettingsTab t) => t == SettingsTab.Addons ? SettingsPage.Addons.Title() : t.ToString();

    /// Current values in a few characters, for the list of categories.
    public static string Summary(this SettingsTab t)
    {
        var s = Settings.Shared;
        return t switch
        {
            SettingsTab.Recording => $"{s.Fps} fps · {s.Codec.Short()}",
            SettingsTab.Replay => SettingsPage.Replay.Summary(),
            SettingsTab.Overlay => $"{s.OverlayLayout.Name()} · {s.OverlayAppearance.Short()}",
            SettingsTab.Hotkeys => SettingsPage.Hotkeys.Summary(),
            SettingsTab.Addons => SettingsPage.Addons.Summary(),
            _ => SettingsPage.General.Summary(),
        };
    }

    public static SettingsPage[] Pages(this SettingsTab t) => t switch
    {
        SettingsTab.Recording => new[] { SettingsPage.Capture, SettingsPage.Video, SettingsPage.Audio },
        SettingsTab.Replay => new[] { SettingsPage.Replay, SettingsPage.Saving },
        SettingsTab.Overlay => new[] { SettingsPage.Overlay },
        SettingsTab.Hotkeys => new[] { SettingsPage.Hotkeys },
        SettingsTab.Addons => new[] { SettingsPage.Addons },
        _ => new[] { SettingsPage.General },
    };

    public static SettingsTab Holding(SettingsPage p) => Tabs.First(t => t.Pages().Contains(p));
}

/// The separate Settings window (all pages, scrolling). The overlay shows the same pages itself.
sealed class SettingsWindow : Window
{
    static SettingsWindow? shared;

    public static void ShowShared()
    {
        if (shared == null)
        {
            shared = new SettingsWindow();
            shared.Closed += (_, _) => shared = null;
            shared.Show();
        }
        if (shared.WindowState == WindowState.Minimized) shared.WindowState = WindowState.Normal;
        shared.Activate();
        Native.SetForegroundWindow(new WindowInteropHelper(shared).Handle);
    }

    public static FrameworkElement CreateForPreview()
    {
        var w = new SettingsWindow { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
        w.Show();
        w.UpdateLayout();
        var page = w.content;
        ((ScrollViewer)w.Content).Content = null;
        var bg = w.TryFindResource("ApplicationBackgroundBrush") as Brush ?? SystemColors.WindowBrush;
        var host = new Border { Background = bg, Child = page, Width = w.ActualWidth, Resources = w.Resources };
        foreach (var d in System.Windows.Application.Current.Resources.MergedDictionaries) host.Resources.MergedDictionaries.Add(d);
        w.Close();
        TextElement.SetForeground(host, w.TryFindResource("TextFillColorPrimaryBrush") as Brush ?? SystemColors.ControlTextBrush);
        return host;
    }

    readonly SettingsContent content;

    SettingsWindow()
    {
        var s = Settings.Shared;
        Title = $"Rewind Settings · v{Updater.CurrentVersion}";
        Width = 580;
        Height = 760;
        MinWidth = 480;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResize;
        ThemeMode = ThemeMode.System;
        try { Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Rewind.ico")); } catch { }

        content = new SettingsContent(SettingsPages.All, inOverlay: false) { Margin = new Thickness(20, 12, 20, 24) };
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        Deactivated += (_, _) => content.CancelRecording();

    }
}

/// Settings controls for some pages (or all of them), built in code. Used by the Settings window and by the
/// overlay, which adds Windows' Fluent styles around it with `Themed`.
sealed class SettingsContent : StackPanel
{
    readonly Settings s = Settings.Shared;
    readonly Controller c = Controller.Shared;
    readonly StackPanel root;
    readonly List<Action> refreshers = new();
    readonly HashSet<SettingsPage> pages;
    readonly bool inOverlay;
    bool building;

    ComboBox appPicker = new(), fallbackPicker = new();
    TextBlock captureFooter = new(), audioFooter = new(), estimate = new(), capturingNow = new(), longFooter = new();
    FrameworkElement[] longRows = { };
    CheckBox mixMic = new();
    FrameworkElement capturingRow = new Border();
    HotkeyField? recordingField;

    /// A hotkey field is waiting for keys, so the overlay shouldn't act on them (Esc included).
    public static bool IsRecording { get; private set; }

    /// `groupTitles` puts each page's name above its sections (Sidebar tabs that hold several pages).
    /// `flat`: square sections with small capital titles, for the Classic layout's square panels.
    public SettingsContent(IEnumerable<SettingsPage> pages, bool inOverlay, bool groupTitles = false, bool flat = false)
    {
        this.pages = pages.ToHashSet();
        this.inOverlay = inOverlay;
        this.groupTitles = groupTitles;
        this.flat = flat;
        root = this;
        Build();

        PreviewKeyDown += OnPreviewKeyDown;
        // Screens plugged in or out show up in the menus right away.
        EventHandler displaysChanged = (_, _) => Dispatcher.BeginInvoke(() => { FillApps(); FillFallback(); Refresh(); });
        bool attached = false;
        Loaded += (_, _) =>
        {
            if (attached) return;
            attached = true;
            s.Changed += Refresh;
            c.StateChanged += Refresh;
            SystemEvents.DisplaySettingsChanged += displaysChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (!attached) return;
            attached = false;
            CancelRecording();
            s.Changed -= Refresh;
            c.StateChanged -= Refresh;
            SystemEvents.DisplaySettingsChanged -= displaysChanged;
        };
        Refresh();
    }

    readonly bool groupTitles, flat;
    SettingsPage? titled;

    bool Has(SettingsPage p)
    {
        if (!pages.Contains(p)) return false;
        if (groupTitles && titled != p)
        {
            titled = p;
            root.Children.Add(new TextBlock { Text = p.Title(), FontSize = 18, FontWeight = FontWeights.Bold, Margin = new Thickness(0, root.Children.Count == 0 ? 8 : 28, 0, 0) });
        }
        return true;
    }

    public void CancelRecording() => recordingField?.Cancel();

    /// Adds Windows' Fluent control styles (light or dark) to an element outside the Settings window.
    public static void Themed(FrameworkElement host, bool dark)
    {
        try
        {
            host.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.{(dark ? "Dark" : "Light")}.xaml"),
            });
        }
        catch (Exception e) { Log.Error("fluent theme", e); }
        host.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
    }

    /// Fluent's controls in Rewind's accent color (checked boxes, sliders, focus) instead of Windows' own, with
    /// square corners.
    public static void Accented(FrameworkElement host, Color accent)
    {
        var r = host.Resources;
        foreach (var k in new[] { "SystemAccentColor", "SystemAccentColorPrimary", "SystemAccentColorSecondary", "SystemAccentColorTertiary",
                                  "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
                                  "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3" })
            r[k] = accent;
        Brush Solid(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        r["AccentFillColorDefaultBrush"] = Solid(accent);
        r["AccentFillColorSecondaryBrush"] = Solid(Color.FromArgb(0xE6, accent.R, accent.G, accent.B));
        r["AccentFillColorTertiaryBrush"] = Solid(Color.FromArgb(0xCC, accent.R, accent.G, accent.B));
        r["AccentTextFillColorPrimaryBrush"] = Solid(accent);
        r["AccentTextFillColorSecondaryBrush"] = Solid(accent);
        r["AccentTextFillColorTertiaryBrush"] = Solid(accent);
        // Dark text on the accent (a check mark on light green, say).
        bool lightAccent = accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114 > 140;
        r["TextOnAccentFillColorPrimaryBrush"] = Solid(lightAccent ? Color.FromRgb(0x0B, 0x0D, 0x0E) : Colors.White);
        // The controls' own keys (their templates look these up, not the general accent ones).
        var fill = Solid(accent);
        foreach (var k in new[] { "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundFillCheckedPressed",
                                  "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundFillIndeterminatePointerOver", "CheckBoxCheckBackgroundFillIndeterminatePressed",
                                  "CheckBoxCheckBackgroundStrokeChecked", "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPressed",
                                  "CheckBoxCheckBackgroundStrokeIndeterminate", "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver", "CheckBoxCheckBackgroundStrokeIndeterminatePressed",
                                  "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed",
                                  "ComboBoxBorderBrushFocused", "TextControlFocusedBorderBrush", "TextControlBorderBrushFocused" })
            r[k] = fill;
        r["CheckBoxCheckGlyphForeground"] = r["TextOnAccentFillColorPrimaryBrush"];
        r["CheckBoxCheckGlyphForegroundPressed"] = r["TextOnAccentFillColorPrimaryBrush"];
        r["ControlCornerRadius"] = new CornerRadius(0);
        r["OverlayCornerRadius"] = new CornerRadius(0);
    }

    void Build()
    {
        building = true;

        current = SettingsPage.Capture;
        appPicker = new ComboBox { MinWidth = 240 };
        appPicker.DropDownOpened += (_, _) => FillApps();
        appPicker.SelectionChanged += (_, _) =>
        {
            if (building || appPicker.SelectedItem is not ComboBoxItem { Tag: CaptureChoice choice }) return;
            if (choice.DisplayId != null)
            {
                s.CaptureAppId = "";
                s.CaptureAppName = "";
                s.DisplayId = choice.DisplayId;
                return;
            }
            s.CaptureAppName = choice.Name;
            s.CaptureAppId = choice.Key;
        };
        FillApps();
        captureFooter = Footer("");
        Section("What to capture", new[] { Row("Capture", appPicker) }, captureFooter);

        current = SettingsPage.Video;
        fallbackPicker = new ComboBox { MinWidth = 240 };
        fallbackPicker.DropDownOpened += (_, _) => FillFallback();
        fallbackPicker.SelectionChanged += (_, _) =>
        {
            if (!building && fallbackPicker.SelectedItem is ComboBoxItem { Tag: string id }) s.DisplayId = id;
        };
        FillFallback();
        var fallbackRow = Row("Fallback display", fallbackPicker);
        refreshers.Add(() => fallbackRow.Visibility = s.CaptureAppId.Length > 0 ? Visibility.Visible : Visibility.Collapsed);
        var bitrateRow = Row("Bitrate", BitrateBox());
        var videoFooter = Footer("");
        refreshers.Add(() =>
        {
            bitrateRow.Visibility = s.Quality == Quality.Custom ? Visibility.Visible : Visibility.Collapsed;
            var notes = new List<string>();
            int hz = Displays.RefreshRate(s.DisplayId);
            if (hz > 0 && s.Fps > hz)
                notes.Add($"This screen only refreshes {hz} times a second, so Windows can't capture more than {hz} fps. Above that, clips just get bigger, not smoother.");
            if (s.Fps >= 120)
            {
                double x = s.Fps / 60.0;
                string times = x == Math.Round(x) ? $"{(int)x}×" : $"{x:0.0}×";
                notes.Add($"At {s.Fps} fps Windows captures and converts {times} as many frames as at 60 fps, which uses more of the GPU your game is using. 60 fps is easier on frame rates.");
            }
            if (s.Codec == VideoCodec.Av1)
                notes.Add(VideoEncoder.HasHardwareEncoder(VideoCodec.Av1)
                    ? "AV1 clips play in browsers, Discord and VLC. Windows' own players need the free AV1 Video Extension, and older phones can't play them."
                    : "This PC's graphics card can't record AV1, so recording won't start. Choose H.264 or HEVC.");
            if (s.EncoderPreset != EncoderPreset.Best)
                notes.Add("This encoder preset asks less of the graphics card. Clips can look a little worse at the same bitrate.");
            videoFooter.Text = string.Join("\n\n", notes);
            videoFooter.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
        // AV1 is always listed; the note below says when this PC's graphics card can't encode it.
        var codecs = Enum.GetValues<VideoCodec>();
        Section("Video", new[]
        {
            fallbackRow,
            Row("Resolution", Combo(Enum.GetValues<Resolution>().Select(r => (r.Label(), r)), s.Resolution, v => s.Resolution = v)),
            Row("Frame rate", FrameRateBox()),
            Row("Quality", Combo(Enum.GetValues<Quality>().Select(q => (q.Label(), q)), s.Quality, v => s.Quality = v)),
            bitrateRow,
            Row("Codec", Combo(codecs.Select(v => (v == VideoCodec.Av1 && !VideoEncoder.HasHardwareEncoder(VideoCodec.Av1) ? "AV1 (not supported by this graphics card)" : v.Label(), v)), s.Codec, v => s.Codec = v)),
            Row("Encoder preset", Combo(Enum.GetValues<EncoderPreset>().Select(p => (p.Label(), p)), s.EncoderPreset, v => s.EncoderPreset = v)),
            Toggle("Show mouse cursor", s.ShowCursor, v => s.ShowCursor = v),
        }, videoFooter);
        BuildGamesSection();

        current = SettingsPage.Audio;
        mixMic = new CheckBox { Content = "Mix microphone into the main track", IsChecked = s.MixMicrophone };
        mixMic.Click += (_, _) => s.MixMicrophone = mixMic.IsChecked == true;
        audioFooter = Footer("");
        Section("Audio", new[]
        {
            Toggle("Record system audio", s.SystemAudio, v => s.SystemAudio = v),
            Toggle("Record microphone", s.Microphone, v => s.Microphone = v),
            Pad(mixMic),
        }, audioFooter);

        current = SettingsPage.Replay;
        var lengths = new[] { 15, 30, 60, 120, 180, 300, 600, 900, 1200 }
            .Select(n => (n < 60 ? $"{n} seconds" : $"{n / 60} minute{(n == 60 ? "" : "s")}", n)).ToList();
        if (!lengths.Any(l => l.n == s.ReplaySeconds)) lengths.Add(($"{s.ReplaySeconds} seconds", s.ReplaySeconds));
        estimate = Footer("");
        Section("Instant Replay", new[]
        {
            Row("Replay length", Combo(lengths, s.ReplaySeconds, v => s.ReplaySeconds = v)),
            Toggle("Turn on Instant Replay when Rewind starts", s.StartReplayOnLaunch, v => s.StartReplayOnLaunch = v),
        }, estimate);
        var room = new[] { 25, 50, 100, 250 }.Append(s.LongReplayGB).Distinct().Order().Select(n => ($"{n} GB", n));
        longRows = new[]
        {
            Row("Space for long replays", Combo(room, s.LongReplayGB, v => s.LongReplayGB = v)),
            Row("Keep", Combo(new[] { ("Games only", false), ("Everything on screen", true) }, s.LongReplayEverything, v => s.LongReplayEverything = v)),
            Toggle("Treat fullscreen apps as games", s.FullscreenAppsAreGames, v => s.FullscreenAppsAreGames = v),
        };
        longFooter = Footer("");
        Section("Long replays", new[] { Toggle("Keep older footage on the drive", s.LongReplay, v => s.LongReplay = v) }.Concat(longRows).ToArray(), longFooter);

        current = SettingsPage.Saving;
        var folder = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280, Margin = new Thickness(0, 0, 10, 0) };
        folder.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        refreshers.Add(() =>
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            folder.Text = s.OutputDirectory.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? "~" + s.OutputDirectory[home.Length..] : s.OutputDirectory;
            folder.ToolTip = s.OutputDirectory;
        });
        var choose = new Button { Content = "Choose…" };
        choose.Click += (_, _) => { if (ChooseFolder("Choose where to save clips", s.OutputDirectory) is { } f) s.OutputDirectory = f; };
        var saveRow = new StackPanel { Orientation = Orientation.Horizontal };
        saveRow.Children.Add(folder);
        saveRow.Children.Add(choose);
        var backupTo = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280, Margin = new Thickness(0, 0, 10, 0) };
        backupTo.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var chooseBackup = new Button { Content = "Choose…" };
        chooseBackup.Click += (_, _) => ChooseBackup();
        var backupBox = new StackPanel { Orientation = Orientation.Horizontal };
        backupBox.Children.Add(backupTo);
        backupBox.Children.Add(chooseBackup);
        var backupRow = Row("Back up to", backupBox);
        refreshers.Add(() =>
        {
            backupRow.Visibility = s.BackupFavorites ? Visibility.Visible : Visibility.Collapsed;
            backupTo.Text = s.BackupFolder.Length > 0 ? s.BackupFolder : "Choose a folder to start";
            backupTo.ToolTip = s.BackupFolder.Length > 0 ? s.BackupFolder : null;
        });
        var keepFor = Combo(Cleanup.DayOptions.Select(n => (n == 1 ? "1 day" : $"{n} days", n)), s.CleanupDays, v => s.CleanupDays = v);
        var saveFooter = Footer("");
        refreshers.Add(() =>
        {
            keepFor.IsEnabled = s.AutoCleanup;
            saveFooter.Text = s.AutoCleanup
                ? $"Replays, recordings and screenshots older than {s.CleanupDays} {(s.CleanupDays == 1 ? "day" : "days")} are moved to the Recycle Bin, so you can still get them back. Favourites, renamed clips and other files in the folder are never touched."
                : "Clips are kept until you delete them.";
        });
        Section("Saving", new[]
        {
            Row("Save to", saveRow),
            Toggle("Back up favourites to another folder", s.BackupFavorites, v => { s.BackupFavorites = v; if (v && s.BackupFolder.Length == 0) ChooseBackup(); }),
            backupRow,
            Toggle("Delete old clips automatically", s.AutoCleanup, v => s.AutoCleanup = v),
            Row("Keep clips for", keepFor),
        }, saveFooter);

        var shareLimit = Combo(ClipSharer.PresetsMB.Select(n => (ClipSharer.Label(n), n)).Append(("Custom", -1)),
            s.ShareLimitCustom ? -1 : s.ShareLimitMB, v =>
            {
                if (v == -1)
                {
                    s.ShareLimitCustom = true;
                    if (s.ShareLimitMB == 0) s.ShareLimitMB = 25;
                }
                else
                {
                    s.ShareLimitCustom = false;
                    s.ShareLimitMB = v;
                }
            });
        var shareCustomRow = Row("Custom limit", ShareLimitBox());
        refreshers.Add(() => shareCustomRow.Visibility = s.ShareLimitCustom ? Visibility.Visible : Visibility.Collapsed);
        Section("Copy", new[]
        {
            Row("Size limit for Copy", shareLimit),
            shareCustomRow,
        }, Footer("Copy puts a clip on the clipboard to paste into Discord and the like. Bigger clips are shrunk to fit first; set this to your upload limit."));

        // How much room clips take, and Free up space (ClipStorage).
        var usage = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        usage.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var free = new Button { Content = "Free up space…", HorizontalAlignment = HorizontalAlignment.Left };
        var shrinkNow = new Button { Content = "Shrink", Margin = new Thickness(0, 0, 8, 0) };
        var cancelShrink = new Button { Content = "Cancel" };
        var confirmButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        confirmButtons.Children.Add(shrinkNow);
        confirmButtons.Children.Add(cancelShrink);
        var confirmText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 460 };
        var confirm = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        confirm.Children.Add(confirmText);
        confirm.Children.Add(confirmButtons);
        var bar = new ProgressBar { Height = 4, Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        var storageFooter = Footer("");
        void ShowStorage()
        {
            int n = ClipStorage.Candidates.Count;
            usage.Text = ClipStorage.Measured ? $"{Controller.SizeText(ClipStorage.Bytes)} in {ClipStorage.Count} clip{(ClipStorage.Count == 1 ? "" : "s")}" : "Measuring…";
            if (ClipStorage.Progress is { } pr)
            {
                free.Content = "Stop";
                free.IsEnabled = true;
                confirm.Visibility = Visibility.Collapsed;
                bar.Visibility = Visibility.Visible;
                bar.Value = pr.Total == 0 ? 0 : (double)pr.Done / pr.Total;
                storageFooter.Text = $"Shrinking {Math.Min(pr.Done + 1, pr.Total)} of {pr.Total}… {Controller.SizeText(ClipStorage.Freed)} freed so far.";
            }
            else
            {
                free.Content = "Free up space…";
                free.IsEnabled = n > 0;
                bar.Visibility = Visibility.Collapsed;
                shrinkNow.Content = $"Shrink {n} clip{(n == 1 ? "" : "s")}";
                confirmText.Text = $"Shrink {n} clip{(n == 1 ? "" : "s")} older than a week ({Controller.SizeText(ClipStorage.CandidateBytes)} now) into smaller HEVC files? " +
                    "They keep their names and sound tracks. The originals go to the Recycle Bin, so you can get them back until you empty it. Favourites and renamed clips are left alone.";
                storageFooter.Text = n == 0 && ClipStorage.Measured ? "Nothing older than a week left to shrink." : "";
            }
            // An empty footer would still leave a blank line under the section.
            storageFooter.Visibility = storageFooter.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        free.Click += (_, _) =>
        {
            if (ClipStorage.Progress != null) ClipStorage.Stop();
            else confirm.Visibility = Visibility.Visible;
        };
        shrinkNow.Click += (_, _) => { confirm.Visibility = Visibility.Collapsed; ClipStorage.Shrink(); };
        cancelShrink.Click += (_, _) => confirm.Visibility = Visibility.Collapsed;
        Action storageChanged = () => Dispatcher.BeginInvoke(ShowStorage);
        ClipStorage.Changed += storageChanged;
        Unloaded += (_, _) => ClipStorage.Changed -= storageChanged;
        Loaded += (_, _) =>
        {
            ClipStorage.Changed -= storageChanged;
            ClipStorage.Changed += storageChanged;
            if (ClipStorage.Progress == null) ClipStorage.Measure();
            ShowStorage();
        };
        ShowStorage();
        Section("Storage", new[]
        {
            Row("Clips take up", usage),
            Pad(free),
            Pad(confirm),
            Pad(bar),
        }, storageFooter);

        current = SettingsPage.Overlay;
        BuildOverlaySection();

        current = SettingsPage.Hotkeys;
        var hotkeyRows = HotkeyActions.All.Select(a => Row(a.Label(), new HotkeyField(this, a))).ToList();
        var reset = new Button { Content = "Reset to defaults", HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += (_, _) => s.ResetHotkeys();
        hotkeyRows.Add(Pad(reset));
        Section("Hotkeys", hotkeyRows.ToArray(), Footer("Click a shortcut, then press the new keys. Press Esc to remove it, or click it again to keep it. " +
            "Hotkeys work while a game has focus. If one is taken by another app (the NVIDIA or AMD overlay uses some of the same keys), pick a different one."));

        current = SettingsPage.Addons;
        BuildAddonsSection();
        BuildBlurSection();
        if (AddonStore.Has("keys")) BuildInputsSection();
        if (AddonStore.Has("phone")) BuildPhoneSection();
        if (AddonStore.Has("obs")) BuildGameCaptureSection();

        current = SettingsPage.General;
        capturingNow = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 300, TextAlignment = TextAlignment.Right };
        capturingNow.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        capturingRow = Row("Capturing now", capturingNow);
        Section("General", new[]
        {
            Toggle("Open Rewind when Windows starts", LoginItem.Enabled, v =>
            {
                try { LoginItem.Set(v); }
                catch (Exception e) { Toast.Error("Couldn't change the startup setting", e); }
            }),
            capturingRow,
        }, Footer("Settings are kept in %APPDATA%\\Rewind."));

        BuildRecordersSection();
        BuildUpdatesSection();

        var uninstall = new Button { Content = "Uninstall Rewind…", HorizontalAlignment = HorizontalAlignment.Left };
        uninstall.SetResourceReference(Control.ForegroundProperty, "SystemFillColorCriticalBrush");
        uninstall.Click += (_, _) => Uninstaller.ConfirmAndRun(Window.GetWindow(this));
        Section("Uninstall", new[] { Pad(uninstall) },
            Footer("Permanently deletes Rewind, its settings and logs, and its \"Open Rewind when Windows starts\" entry. Downloaded Rewind installers go to the Recycle Bin. Your clips are kept."));

        building = false;
    }

    /// Settings per game: a row for each, and a menu of open apps to add one.
    void BuildGamesSection()
    {
        var list = new StackPanel();
        var add = new ComboBox { MinWidth = 220 };
        void Fill()
        {
            building = true;
            list.Children.Clear();
            foreach (var (key, game) in s.Games.OrderBy(g => g.Value.Name, StringComparer.CurrentCultureIgnoreCase).ToList())
            {
                void Save(Func<GameSettings, GameSettings> change) => s.SetGame(key, change(s.Games.GetValueOrDefault(key) ?? game));
                var controls = new StackPanel { Orientation = Orientation.Horizontal };
                var size = Combo(Enum.GetValues<Resolution>().Select(r => (r.Label(), r)), game.Resolution, v => Save(g => g with { Resolution = v }));
                var fps = Combo(new[] { 30, 60, 120, game.Fps }.Distinct().Order().Select(f => ($"{f} fps", f)), game.Fps, v => Save(g => g with { Fps = v }));
                var quality = Combo(Enum.GetValues<Quality>().Select(q => (q.Label(), q)), game.Quality, v => Save(g => g with { Quality = v }));
                foreach (var box in new[] { size, fps, quality }) { box.MinWidth = 90; box.Margin = new Thickness(0, 0, 6, 0); controls.Children.Add(box); }
                var remove = new Button { Content = "✕", ToolTip = $"Use the normal settings for {game.Name}" };
                remove.Click += (_, _) => { s.SetGame(key, null); Fill(); };
                controls.Children.Add(remove);
                list.Children.Add(Row(new TextBlock { Text = game.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 }, controls));
            }
            building = false;
        }
        add.DropDownOpened += (_, _) =>
        {
            add.Items.Clear();
            foreach (var w in AppTarget.Pickable().Where(w => !s.Games.ContainsKey(w.Key))) add.Items.Add(new ComboBoxItem { Content = w.Name, Tag = w });
        };
        add.SelectionChanged += (_, _) =>
        {
            if (add.SelectedItem is not ComboBoxItem { Tag: AppWindow w }) return;
            s.SetGame(w.Key, new GameSettings(w.Name, s.Fps, s.Quality, s.Resolution));
            Fill();
            Dispatcher.BeginInvoke(() => add.SelectedItem = null);
        };
        Fill();
        building = true; // Build isn't finished yet
        Section("Settings per game", new[] { Row("Add a game that's open", add), list },
            Footer("Used while that game is open. Switching to a game with other settings restarts the replay buffer."));
    }

    /// Only shown while the add-on above it is on.
    FrameworkElement OnlyIf(Func<bool> on, FrameworkElement row)
    {
        refreshers.Add(() => row.Visibility = on() ? Visibility.Visible : Visibility.Collapsed);
        return row;
    }

    /// Asks before Rewind installs someone else's program.
    bool Ask(string heading, string text, string yes)
    {
        var install = new System.Windows.Forms.TaskDialogButton(yes);
        var page = new System.Windows.Forms.TaskDialogPage
        {
            Caption = "Rewind", Heading = heading, Text = text,
            Buttons = { install, System.Windows.Forms.TaskDialogButton.Cancel },
        };
        return System.Windows.Forms.TaskDialog.ShowDialog(new WindowInteropHelper(Window.GetWindow(this)).Handle, page) == install;
    }

    static string? installing;
    /// Runs one install at a time and says how it went.
    async Task<bool> Installing(string what, Func<Task> install, string then)
    {
        if (installing != null) return false;
        installing = what;
        Refresh();
        try
        {
            await install();
            Toast.Show($"{what} is ready", then, Sym.Check, Theme.Accent, duration: 6);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("installing " + what, e);
            Toast.Error($"Couldn't install {what}", e);
            return false;
        }
        finally { installing = null; Refresh(); }
    }

    /// The ones from rewind-addons that are installed, and the ones that aren't.
    void BuildAddonsSection()
    {
        if (!pages.Contains(SettingsPage.Addons)) return;
        var list = new StackPanel();
        var footer = Footer("");
        string Parts() => string.Join(" ", AddonStore.Installed.Select(a => a.Feature));
        var parts = Parts();
        void Fill()
        {
            if (Parts() != parts) { parts = Parts(); Build(); Refresh(); return; } // one with settings of its own came or went
            list.Children.Clear();
            Button Get(string label, Addon a)
            {
                var b = new Button { Content = AddonStore.Installing == a.Id ? "Installing…" : label, IsEnabled = AddonStore.Installing == null };
                b.Click += async (_, _) => await AddonStore.Install(a);
                return b;
            }
            void Add(Addon a, params Button[] buttons)
            {
                var side = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var b in buttons) { b.Margin = new Thickness(6, 0, 0, 0); side.Children.Add(b); }
                var by = a.Author == "browneie" ? a.Description : $"{a.Description} By {a.Author}.";
                list.Children.Add(Row(new TextBlock { Text = $"{a.Name}\n{by}", TextWrapping = TextWrapping.Wrap, MaxWidth = 300, VerticalAlignment = VerticalAlignment.Center }, side));
            }
            foreach (var a in AddonStore.Installed)
            {
                var remove = new Button { Content = "Remove" };
                remove.Click += (_, _) => AddonStore.Remove(a);
                Add(a, AddonStore.Update(a) is { } newer ? new[] { Get("Update", newer), remove } : new[] { remove });
            }
            foreach (var a in AddonStore.Missing) Add(a, Get("Install", a));
            footer.Text = (AddonStore.Problem is { } p ? p + " " : "") + "Add-ons are small programs that can do anything on your PC that Rewind can. Each one is checked before it's listed, and anyone can make one: github.com/browneie/rewind-addons";
        }
        list.Loaded += async (_, _) => { AddonStore.Changed -= Fill; AddonStore.Changed += Fill; Fill(); await AddonStore.Refresh(); };
        list.Unloaded += (_, _) => AddonStore.Changed -= Fill;
        Fill();
        Section("Add-ons", new FrameworkElement[] { list }, footer);
    }

    /// Motion blur: the switch, then f0e blur's download or its settings.
    void BuildBlurSection()
    {
        bool have = F0eBlur.Installed;
        var get = new Button();
        get.Click += async (_, _) =>
        {
            if (!Ask(have ? "Update f0e blur?" : "Install f0e blur?", $"Rewind downloads f0e's own installer ({BlurRelease.Known.Windows[0].Size / 1_000_000} MB, from GitHub) and runs it. " +
                     "Windows may ask for permission. It's a separate, free program (GPL-3.0) that Rewind runs for you, and you can remove it in Windows' settings.", have ? "Update" : "Install")) return;
            await Installing("f0e blur", F0eBlur.Install, "Trim a clip and turn on Motion blur.");
        };
        var getLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        // Rebuilt when another preset is picked, or when a switch shows or hides others.
        var options = new StackPanel();
        void Fill()
        {
            bool was = building;
            building = true;
            options.Children.Clear();
            blurShown = s.BlurNow.Name;
            foreach (var row in BlurRows(() => Dispatcher.BeginInvoke(Fill))) options.Children.Add(row);
            building = was;
        }
        refreshers.Add(() =>
        {
            have = F0eBlur.Installed;
            if (s.Blur && blurShown != s.BlurNow.Name) Fill();
            getLabel.Text = !have ? "Blur needs f0e blur" : F0eBlur.Update is { } u ? $"f0e blur {u.Version} is out" : "f0e blur is ready";
            get.Content = installing == "f0e blur" ? "Installing…" : have ? "Update…" : "Install…";
            get.IsEnabled = installing == null;
            get.Visibility = !have || F0eBlur.Update != null ? Visibility.Visible : Visibility.Collapsed;
        });
        bool On() => s.Blur;
        Section("Motion blur", new[]
        {
            Toggle("Motion blur (in Trim)", s.Blur, v => { s.Blur = v; Refresh(); }),
            OnlyIf(On, Row(getLabel, get)),
            OnlyIf(On, options),
        }, Footer("Blurs what moves in a clip you trim, with f0e blur (github.com/f0e/blur), a separate program. Check for Updates looks for a newer one too. The new clip's format and quality are the ones you pick in Trim."));
    }

    string? blurShown, blurNaming; // the presets whose settings and whose name field are on the page
    /// The presets, and every setting of the one that's picked. `again` shows them anew.
    IEnumerable<FrameworkElement> BlurRows(Action again)
    {
        var now = s.BlurNow;
        yield return Row("Preset (Trim lets you pick one for each clip)", Combo(s.BlurPresets.Select(p => (p.Name, p.Name)), now.Name, v => { blurNaming = null; s.PickBlur(v); again(); }));

        static StackPanel Side() => new() { Orientation = Orientation.Horizontal };
        Button Button(StackPanel to, string label, Action click)
        {
            var b = new Button { Content = label, Margin = new Thickness(6, 0, 0, 0) };
            b.Click += (_, _) => { click(); again(); };
            to.Children.Add(b);
            return b;
        }
        if (blurNaming == now.Name)
        {
            var name = new TextBox { Width = 220, Text = now.Name, MaxLength = 30 };
            name.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
            // Kept as it's typed, so leaving the page in the middle loses nothing. The page isn't rebuilt until it's done.
            name.TextChanged += (_, _) =>
            {
                var text = name.Text.Trim();
                if (text.Length == 0 || text == blurNaming || blurNaming != s.BlurNow.Name) return;
                blurShown = blurNaming = s.FreeBlurName(text);
                s.SetBlur(s.BlurNow with { Name = blurNaming });
            };
            name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { blurNaming = null; again(); } };
            var naming = Side();
            naming.Children.Add(name);
            Button(naming, "Done", () => blurNaming = null);
            yield return Row("Preset name", naming);
        }
        else
        {
            var one = Side();
            Button(one, "Rename", () => blurNaming = s.BlurNow.Name);
            Button(one, "Delete", () => s.SetBlur(null)).IsEnabled = s.BlurPresets.Count > 1;
            yield return Row("This preset", one);
        }

        var add = Side();
        void Import(string text, string name)
        {
            if (BlurPreset.Read(text, name) is not var (preset, left))
            {
                Toast.Show("That isn't a blur config", "Use a .cfg file from f0e blur, or copy its text.", Sym.Warning, Theme.Orange);
                return;
            }
            blurNaming = null;
            s.AddBlur(preset);
            Toast.Show($"Added “{s.BlurNow.Name}”", left.Count == 0 ? "It's the preset Trim uses now." : $"Left out: {string.Join(", ", left)}.", Sym.Check, Theme.Accent);
        }
        Button(add, "+ Create preset", () => { s.AddBlur(s.BlurNow with { Name = "My preset" }); blurNaming = s.BlurNow.Name; });
        Button(add, "Import a config…", () =>
        {
            var own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "blur");
            var dlg = new OpenFileDialog { Title = "Choose a blur config", Filter = "blur configs (*.cfg)|*.cfg|All files|*.*", InitialDirectory = Directory.Exists(own) ? own : "" };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            var name = Path.GetFileNameWithoutExtension(dlg.FileName);
            try { Import(new FileInfo(dlg.FileName).Length < 100_000 ? File.ReadAllText(dlg.FileName) : "", name.Length == 0 || name[0] == '.' ? "Imported" : name[..Math.Min(name.Length, 30)]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Toast.Error("Couldn't read that file", e); }
        });
        Button(add, "Paste a config", () =>
        {
            try { Import(Clipboard.GetText(), "Pasted"); }
            catch (System.Runtime.InteropServices.ExternalException e) { Toast.Error("Couldn't read the clipboard", e); }
        });
        yield return Row("Make your own", add);

        FrameworkElement Typed(string label, string text, Action<string> keep)
        {
            var box = new TextBox { Width = 220, Text = text };
            void Done() { if (box.Text == text) return; keep(box.Text); again(); }
            box.LostKeyboardFocus += (_, _) => Done();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Done(); };
            return Row(label, box);
        }
        foreach (var (title, options) in BlurOption.Groups)
        {
            yield return Pad(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            foreach (var o in options.Where(o => o.Shown?.Invoke(now) != false))
            {
                void Set(string v) => s.SetBlur(s.BlurNow.With(o.Key, v));
                string value = now[o.Key], label = o.Title + (o.Hint.Length > 0 ? $" ({char.ToLowerInvariant(o.Hint[0])}{o.Hint[1..]})" : "");
                FrameworkElement Slide(double min, double max, double at, Func<double, string> write)
                {
                    var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Width = 60, TextAlignment = TextAlignment.Right };
                    void Show(string v) => text.Text = o.Key == "blur output fps" && v == "0" ? "as clip" : v;
                    Show(value);
                    var slider = new Slider { Minimum = min, Maximum = max, Width = 180, Value = at };
                    slider.ValueChanged += (_, e) => { if (!building) { Set(write(e.NewValue)); Show(s.BlurNow[o.Key]); } };
                    var both = new StackPanel { Orientation = Orientation.Horizontal };
                    both.Children.Add(slider);
                    both.Children.Add(text);
                    return Row(label, both);
                }
                double Number(string v) => double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
                switch (o.Type)
                {
                    case BlurOption.Kind.Toggle:
                        yield return Toggle(label, value == "true", on => { Set(on ? "true" : "false"); again(); });
                        break;
                    case BlurOption.Kind.Choice:
                        yield return Row(label, Combo(o.Choices!.Append(value).Distinct().Select(c => (c, c)), value, v => { Set(v); again(); }));
                        break;
                    case BlurOption.Kind.Text:
                        yield return Typed(label, value, Set);
                        break;
                    case BlurOption.Kind.Slider:
                        yield return Slide(o.Min, o.Max, Number(value), v => BlurOption.Number(Math.Round(v / o.Step) * o.Step));
                        break;
                    default:
                        bool times = value.EndsWith('x');
                        yield return Toggle($"{o.Title}: scale the clip's fps", times, on => { Set(on ? "5x" : o.Initial); again(); });
                        yield return times ? Slide(1, 10, Number(value[..^1]), v => BlurOption.Number(Math.Round(v, 1)) + "x")
                            : Slide(60, 6000, Number(value), v => ((int)Math.Round(v / 10) * 10).ToString());
                        break;
                }
            }
        }
    }

    /// Settings from the other recorders on this PC (Recorder).
    void BuildRecordersSection()
    {
        if (!Has(current)) return;
        var rows = Recorder.Find().Select(r =>
        {
            var import = new Button { Content = "Import…" };
            import.Click += (_, _) => ImportFrom(r);
            return Row(r.Name, import);
        }).ToArray();
        if (rows.Length == 0) return;
        Section("Import from another recorder", rows, Footer("Copies what Rewind has too, like the replay length and shortcuts. You see what changes first, and the other program stays as it is."));
    }

    void ImportFrom(Recorder r)
    {
        var import = new System.Windows.Forms.TaskDialogButton("Import");
        var withFolder = new System.Windows.Forms.TaskDialogButton("Import and use its folder");
        var changes = r.Describe(s);
        var page = new System.Windows.Forms.TaskDialogPage
        {
            Caption = "Rewind", Heading = $"Import from {r.Name}?",
            Text = (changes.Length > 0 ? changes : "Only its folder for clips.") + (r.Folder != null ? $"\n\nIts folder for clips: {r.Folder}" : "") +
                   (r.Hotkeys.Count > 0 ? "\n\nWhile both programs are open, a shortcut they share works in both, or only in the one that opened first." : ""),
        };
        if (changes.Length > 0) page.Buttons.Add(import);
        if (r.Folder != null) page.Buttons.Add(withFolder);
        page.Buttons.Add(System.Windows.Forms.TaskDialogButton.Cancel);
        var picked = System.Windows.Forms.TaskDialog.ShowDialog(new WindowInteropHelper(Window.GetWindow(this)).Handle, page);
        if (picked != import && picked != withFolder) return;
        r.Apply(s, folder: picked == withFolder);
        // Every page shows the new values.
        root.Children.Clear();
        refreshers.Clear();
        Build();
        Refresh();
        Toast.Show($"Imported from {r.Name}", "You can change any of it in Settings.", Sym.Check, Theme.Accent);
    }

    /// Record keys and clicks: the switch, then which ones and where they're drawn.
    void BuildInputsSection()
    {
        var chips = new WrapPanel { MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };
        var order = new[]
        {
            InputKeys.One, InputKeys.Two, InputKeys.Three, InputKeys.Four, InputKeys.Five, InputKeys.Tab, InputKeys.Q, InputKeys.W, InputKeys.E, InputKeys.R, InputKeys.T,
            InputKeys.A, InputKeys.S, InputKeys.D, InputKeys.F, InputKeys.G, InputKeys.Shift, InputKeys.Z, InputKeys.X, InputKeys.C, InputKeys.V, InputKeys.B,
            InputKeys.Ctrl, InputKeys.Alt, InputKeys.Space,
        };
        foreach (var key in order.Concat(InputLabels.Mouse))
        {
            var chip = new System.Windows.Controls.Primitives.ToggleButton
            {
                Content = key.Label(), IsChecked = (s.InputKeys & key) != 0, MinWidth = 34, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 6, 6),
            };
            chip.Click += (_, _) => s.InputKeys ^= key;
            chips.Children.Add(chip);
        }
        Section("Keys and clicks", new[]
        {
            Toggle("Record keys and clicks", s.RecordInputs, v => { s.RecordInputs = v; Refresh(); }),
            OnlyIf(() => s.RecordInputs, Pad(chips)),
            OnlyIf(() => s.RecordInputs, Row("Where on the clip", Combo(Enum.GetValues<InputPlace>().Select(p => (p.Label(), p)), s.InputPlace, v => s.InputPlace = v))),
        }, Footer("Trim can then draw them on the clip. Only the ones you pick, and only while the captured app or something fullscreen is in front. Other keys are never looked at."));
    }

    /// Game capture: asks to install OBS Studio when it's turned on without it.
    void BuildGameCaptureSection()
    {
        bool x64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
        var toggle = new CheckBox { Content = "Game capture (experimental)" };
        toggle.Click += async (_, _) =>
        {
            bool on = toggle.IsChecked == true;
            if (on && !ObsGameCapture.Available)
            {
                toggle.IsChecked = false;
                if (!Ask("Install OBS Studio?", "Game capture uses a part of OBS Studio, which isn't on this PC. Rewind can install it with winget, Windows' own installer. " +
                         "That accepts OBS Studio's and winget's terms for you, and Windows may ask for permission.", "Install")) return;
                if (!await Installing("OBS Studio", ObsGameCapture.Install, "Game capture is on.")) return;
            }
            s.GameCapture = on;
            Refresh();
        };
        var footer = Footer("");
        refreshers.Add(() =>
        {
            toggle.IsChecked = s.GameCapture && ObsGameCapture.Available;
            toggle.IsEnabled = x64 && installing == null;
            footer.Text = installing == "OBS Studio" ? "Installing OBS Studio…"
                : !x64 ? "Game capture needs the x64 version of Rewind."
                : "When you capture one app, Rewind takes each frame straight from the game with OBS Studio's game capture hook, " +
                  "like OBS's Game Capture: exclusive fullscreen works, and nothing on top of the game is recorded. Rewind keeps " +
                  "recording the window until the first game frame arrives. Games with kernel anti-cheat (Valorant, Fortnite, CS2, " +
                  "Easy Anti-Cheat and BattlEye games and more) are never hooked. Server screenshare checks will see OBS's hook in the game." +
                  (ObsGameCapture.Available ? "" : " It needs OBS Studio; turning this on asks to install it.");
        });
        Section("Game capture", new[] { Pad(toggle) }, footer);
    }

    /// Phone access: the switch, then its QR code and address.
    void BuildPhoneSection()
    {
        var picture = new System.Windows.Controls.Image { Width = 148, Height = 148, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.NearestNeighbor);
        var address = new TextBox { IsReadOnly = true, FontFamily = Theme.Mono, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 };
        var reset = new Button { Content = "Reset (signs out every phone)", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        reset.Click += (_, _) => { s.PhoneKey = PhoneServer.NewKey(); PhoneServer.Update(restart: true); Refresh(); };
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0) };
        texts.Children.Add(new TextBlock { Text = "Scan this with your phone's camera.", Margin = new Thickness(0, 0, 0, 8) });
        texts.Children.Add(address);
        texts.Children.Add(reset);
        var code = new StackPanel { Orientation = Orientation.Horizontal };
        code.Children.Add(picture);
        code.Children.Add(texts);
        var codeRow = Pad(code);
        var footer = Footer("");
        string? shown = null;
        refreshers.Add(() =>
        {
            codeRow.Visibility = s.PhoneAccess && PhoneServer.Address != null ? Visibility.Visible : Visibility.Collapsed;
            footer.Text = !s.PhoneAccess ? "Watch and download your clips on a phone that's on the same Wi-Fi, in its browser."
                : PhoneServer.Problem ?? "Anyone with this address on your network can watch your clips, so only use it on Wi-Fi you trust. If Windows asks, allow Rewind on private networks. This PC has to be awake.";
            if (PhoneServer.Address is not { } a || a == shown) return;
            shown = address.Text = a;
            picture.Source = QrCode.Picture(a);
        });
        Section("Phone access", new[]
        {
            Toggle("Phone access", s.PhoneAccess, v => { s.PhoneAccess = v; PhoneServer.Update(); Refresh(); }),
            codeRow,
        }, footer);
    }

    /// Version, automatic checks and the Check for Updates button.
    void BuildUpdatesSection()
    {
        var u = Updater.Shared;
        var version = new TextBlock { Text = Updater.CurrentVersion };
        version.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var action = new Button { Content = "Check for Updates" };
        var whatsNew = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        var link = new Hyperlink(new Run("What's new"));
        link.Click += (_, _) => { if (u.Offer?.PageUrl is { } page) Process.Start(new ProcessStartInfo(page.ToString()) { UseShellExecute = true }); };
        whatsNew.Inlines.Add(link);
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 260, TextAlignment = TextAlignment.Right };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(action);
        buttons.Children.Add(whatsNew);
        var row = new DockPanel { Margin = new Thickness(16, 10, 12, 10), LastChildFill = false };
        DockPanel.SetDock(buttons, Dock.Left);
        DockPanel.SetDock(status, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(status);
        action.Click += (_, _) =>
        {
            if (u.State == Updater.Phase.Available && u.Offer is { } r) u.Install(r);
            else u.Check(userInitiated: true);
        };

        void Show()
        {
            var available = u.State == Updater.Phase.Available && u.Offer != null;
            action.Content = available ? $"Install Rewind {u.Offer!.Version}" : "Check for Updates";
            action.IsEnabled = u.State is not (Updater.Phase.Checking or Updater.Phase.Downloading or Updater.Phase.Installing);
            if (available) action.SetResourceReference(StyleProperty, "AccentButtonStyle"); else action.ClearValue(StyleProperty);
            whatsNew.Visibility = available && u.Offer!.PageUrl != null ? Visibility.Visible : Visibility.Collapsed;
            status.Text = u.State switch
            {
                Updater.Phase.Checking => "Checking…",
                Updater.Phase.UpToDate => "Rewind is up to date",
                Updater.Phase.Available => $"Version {u.Offer?.Version} is available",
                Updater.Phase.Downloading => "Downloading…",
                Updater.Phase.Installing => "Installing…",
                Updater.Phase.Failed => u.Message,
                _ => "",
            };
            if (u.State == Updater.Phase.Failed) status.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
            else status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }
        Action changed = () => Dispatcher.BeginInvoke(Show);
        u.Changed += changed;
        Unloaded += (_, _) => u.Changed -= changed;
        Loaded += (_, _) => { u.Changed -= changed; u.Changed += changed; Show(); };
        Show();

        Section("Updates", new[]
        {
            Row("Version", version),
            Toggle("Check for updates when Rewind starts", s.CheckForUpdates, v => s.CheckForUpdates = v),
            row,
        }, Footer("Updates come from Rewind's GitHub releases. Each installer is checked against Rewind's signing certificate before it runs, then Rewind reopens by itself."));
    }

    void Refresh()
    {
        building = true;
        captureFooter.Text = s.CaptureAppId.Length == 0
            ? $"Records everything on {Displays.Connected(s.DisplayId)?.Short ?? "the display"}{(s.SystemAudio ? ", with all system audio" : "")}."
            : $"Records only {s.CaptureAppName}'s window and sound. While it isn't running, Rewind records the fallback display below and switches over when it opens.";

        mixMic.IsEnabled = s.Microphone && s.SystemAudio;
        audioFooter.Text = !(s.Microphone && s.SystemAudio) ? "" : s.MixMicrophone
            ? "Game sound and your voice share one track, so clips play correctly everywhere (VLC, browsers, Discord, phones)."
            : "Game sound and your voice are saved as separate tracks, handy for editing. Some players only play one of them.";
        audioFooter.Visibility = audioFooter.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var size = CaptureMath.OutputSize(CaptureMath.NativePixelSize(s.DisplayId), s.Resolution, s.Codec);
        int bitrate = CaptureMath.Bitrate(size, s.Fps, s.Quality, s.Codec, s.CustomMbps);
        if (s.Quality != Quality.Custom) bitrate = (int)(bitrate * EncoderTuning.For(s.Codec, s.EncoderPreset).BitrateFactor);
        int tracks = (s.SystemAudio ? 1 : 0) + (s.Microphone ? 1 : 0);
        if (tracks > 1 && s.MixMicrophone) tracks = 1;
        double perSecond = (bitrate + tracks * Audio.Bitrate) / 8.0;
        double bytes = perSecond * (s.LongReplay ? Math.Min(s.ReplaySeconds, ReplayBuffer.InMemory + ReplayBuffer.ChunkLength) : s.ReplaySeconds);
        estimate.Text = $"{size.W}×{size.H} at ≈{bitrate / 1_000_000} Mbps. The replay buffer uses about {FormatBytes(bytes)} of RAM{(s.LongReplay ? " while a game is in front" : "")}.";
        foreach (var r in longRows) r.Visibility = s.LongReplay ? Visibility.Visible : Visibility.Collapsed;
        if (s.LongReplayEverything) longRows[^1].Visibility = Visibility.Collapsed;
        double hours = s.LongReplayGB * 1e9 / perSecond / 3600;
        longFooter.Text = !s.LongReplay ? "Lets you go back hours. Turning Instant Replay off saves all of it, with the replays you saved highlighted."
            : (hours < 1 ? $"Room for about {(int)(hours * 60)} minutes. " : $"Room for about {hours:F1} hours. ")
              + (s.LongReplayEverything ? "Everything on screen goes to your drive for a while, messages and passwords included."
                 : $"Only what's on screen while a game is in front goes to your drive{(s.FullscreenAppsAreGames ? "; fullscreen videos, browsers and calls count too" : "")}. Switching to another app for longer than the replay length starts a new part.")
              + " Turn Instant Replay off to save it all as a clip. Quitting Rewind removes it without saving. 10 GB of the drive is always left free.";

        capturingRow.Visibility = c.IsCapturing ? Visibility.Visible : Visibility.Collapsed;
        capturingNow.Text = c.CaptureInfo;
        foreach (var r in refreshers) r();
        building = false;
    }

    static string FormatBytes(double b) => b >= 1e9 ? $"{b / 1e9:F1} GB" : $"{b / 1e6:F0} MB";

    FrameworkElement FrameRateBox()
    {
        var box = new ComboBox { IsEditable = true, Width = 110, ToolTip = $"Type any frame rate from {Settings.MinFps} to {Settings.MaxFps}" };
        foreach (var f in new[] { 24, 30, 48, 60, 90, 120, 144, 165, 240 }) box.Items.Add(f.ToString());
        box.Text = s.Fps.ToString();
        void Commit()
        {
            var digits = new string((box.Text ?? "").Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out int v) && v > 0) s.Fps = v;
            box.Text = s.Fps.ToString();
        }
        box.LostKeyboardFocus += (_, _) => Commit();
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        box.SelectionChanged += (_, _) =>
        {
            if (!building && box.SelectedItem is string pick) { box.Text = pick; Commit(); }
        };
        refreshers.Add(() => { if (!box.IsKeyboardFocusWithin) box.Text = s.Fps.ToString(); });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(box);
        row.Children.Add(new TextBlock { Text = "fps", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        return row;
    }


    FrameworkElement BitrateBox()
    {
        // Wide enough for "150" next to the ✕ Windows adds inside a focused text box.
        var box = new TextBox { Width = 92, TextAlignment = TextAlignment.Right, MaxLength = 3, Text = s.CustomMbps.ToString() };
        void Commit()
        {
            if (int.TryParse(new string(box.Text.Where(char.IsDigit).ToArray()), out int v)) s.CustomMbps = v;
            box.Text = s.CustomMbps.ToString();
        }
        box.LostKeyboardFocus += (_, _) => Commit();
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        refreshers.Add(() => { if (!box.IsKeyboardFocusWithin) box.Text = s.CustomMbps.ToString(); });
        Button Step(string glyph, int by, string tip)
        {
            var b = new Button { Content = new TextBlock { Text = glyph, FontFamily = Theme.Symbols, FontSize = 10 }, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(4, 0, 0, 0), ToolTip = tip };
            b.Click += (_, _) => s.CustomMbps += by;
            return b;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(box);
        row.Children.Add(Step("\ue738", -1, "1 Mbps less"));
        row.Children.Add(Step("\ue710", 1, "1 Mbps more"));
        row.Children.Add(new TextBlock { Text = "Mbps", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), ToolTip = $"{CaptureMath.MinMbps} to {CaptureMath.MaxMbps} Mbps" });
        return row;
    }

    FrameworkElement ShareLimitBox()
    {
        var box = new TextBox { Width = 92, TextAlignment = TextAlignment.Right, MaxLength = 5, Text = s.ShareLimitMB.ToString() };
        void Commit()
        {
            if (int.TryParse(new string(box.Text.Where(char.IsDigit).ToArray()), out int v)) s.ShareLimitMB = Math.Max(v, 1);
            box.Text = s.ShareLimitMB.ToString();
        }
        box.LostKeyboardFocus += (_, _) => Commit();
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        refreshers.Add(() => { if (!box.IsKeyboardFocusWithin) box.Text = s.ShareLimitMB.ToString(); });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(box);
        row.Children.Add(new TextBlock { Text = "MB", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
            ToolTip = $"1 to {Settings.MaxShareLimitMB} MB" });
        return row;
    }

    void BuildOverlaySection()
    {
        var accent = new AccentColorButton(() => s.AccentColor, v => s.AccentColor = v);
        var presets = new StackPanel { Orientation = Orientation.Horizontal };
        void ShowPresets()
        {
            presets.Children.Clear();
            foreach (var (name, hex) in Theme.AccentPresets)
            {
                bool chosen = s.AccentColor == hex;
                var dot = new System.Windows.Shapes.Ellipse
                {
                    Width = 18, Height = 18, Margin = new Thickness(7, 0, 0, 0), Cursor = Cursors.Hand, ToolTip = name,
                    Fill = new SolidColorBrush(Theme.Hex(hex)), StrokeThickness = chosen ? 2 : 1,
                    Stroke = new SolidColorBrush(chosen ? Color.FromArgb(230, 128, 128, 128) : Color.FromArgb(50, 128, 128, 128)),
                };
                dot.MouseLeftButtonUp += (_, _) => s.AccentColor = hex;
                presets.Children.Add(dot);
            }
        }
        refreshers.Add(() => { accent.Show(s.AccentColor); ShowPresets(); });

        var dim = new Slider { Minimum = 0, Maximum = 0.9, Width = 180, Value = s.OverlayDim, SmallChange = 0.05, LargeChange = 0.1 };
        dim.ValueChanged += (_, _) => { if (!building) s.OverlayDim = dim.Value; };
        var size = new Slider { Minimum = Theme.MinPlayerSize, Maximum = Theme.MaxPlayerSize, Width = 160, Value = s.PlayerSize, TickFrequency = 10, IsSnapToTickEnabled = true, SmallChange = 10, LargeChange = 50 };
        size.ValueChanged += (_, _) => { if (!building) s.PlayerSize = size.Value; };
        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal, ToolTip = "Width of the player in the Split and Text layouts, Classic's Gallery and the Sidebar" };
        sizeRow.Children.Add(new TextBlock { Text = "\ue7f4", FontFamily = Theme.Symbols, FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        sizeRow.Children.Add(size);
        sizeRow.Children.Add(new TextBlock { Text = "\ue7f4", FontFamily = Theme.Symbols, FontSize = 18, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        var dimLabel = new TextBlock { Text = "Dim the game", VerticalAlignment = VerticalAlignment.Center };
        var sizeLabel = new TextBlock { Text = "Player size", VerticalAlignment = VerticalAlignment.Center };
        refreshers.Add(() =>
        {
            if (!dim.IsMouseCaptureWithin) dim.Value = s.OverlayDim;
            if (!size.IsMouseCaptureWithin) size.Value = s.PlayerSize;
            sizeRow.IsEnabled = s.OverlayLayout is OverlayLayout.Classic or OverlayLayout.Panes or OverlayLayout.Sidebar or OverlayLayout.Text;
            sizeLabel.Opacity = sizeRow.IsEnabled ? 1 : 0.5;
            dim.IsEnabled = s.OverlayLayout != OverlayLayout.Text; // it never dims the game
            dimLabel.Opacity = dim.IsEnabled ? 1 : 0.5;
        });
        var appearanceRow = Row("Appearance", Combo(Enum.GetValues<OverlayAppearance>().Select(a => (a.Label(), a)), s.OverlayAppearance, v => s.OverlayAppearance = v));
        var preview = new Button { Content = "Preview overlay", HorizontalAlignment = HorizontalAlignment.Left };
        preview.Click += (_, _) => OverlayController.Show();

        var rows = new List<FrameworkElement>
        {
            Row("Layout", Combo(Labels.Layouts.Select(l => (l.Label(), l)), s.OverlayLayout, v => s.OverlayLayout = v)),
            appearanceRow,
            Row("Accent color", accent),
            Row("Presets", presets),
            Row(dimLabel, dim),
            Row(sizeLabel, sizeRow),
            Toggle("Show hotkeys in the overlay", s.ShowHotkeys, v => s.ShowHotkeys = v),
        };
        if (!inOverlay) rows.Add(Pad(preview));
        Section("Overlay", rows.ToArray(), Footer("The accent color is used for Instant Replay, highlights and notifications. Click the swatch for the color wheel, or type a hex code. " +
                  (inOverlay ? "A new accent color shows when you go back to your clips." : "Changes apply the next time the overlay opens.")));
    }

    /// A display (DisplayId set) or an app (Key set).
    sealed record CaptureChoice(string Key, string Name, string? DisplayId);

    void FillApps()
    {
        bool was = building;
        building = true;
        appPicker.Items.Clear();
        foreach (var d in Displays.All())
            appPicker.Items.Add(new ComboBoxItem { Content = IconLabel(null, d.Label), Tag = new CaptureChoice("", "", d.Id) });
        var chosenDisplay = s.CaptureAppId.Length > 0 ? null : Displays.Connected(s.DisplayId)?.Id;
        if (s.CaptureAppId.Length == 0 && chosenDisplay == null)
        {
            chosenDisplay = s.DisplayId;
            appPicker.Items.Add(new ComboBoxItem { Content = IconLabel(null, "Disconnected display"), Tag = new CaptureChoice("", "", s.DisplayId) });
        }
        appPicker.Items.Add(new Separator());
        var apps = AppTarget.Pickable();
        foreach (var a in apps)
            appPicker.Items.Add(new ComboBoxItem { Content = IconLabel(a.ExePath, a.Name), Tag = new CaptureChoice(a.Key, a.Name, null) });
        if (s.CaptureAppId.Length > 0 && apps.All(a => a.Key != s.CaptureAppId))
        {
            appPicker.Items.Add(new Separator());
            appPicker.Items.Add(new ComboBoxItem { Content = IconLabel(null, $"{s.CaptureAppName} (not running)"), Tag = new CaptureChoice(s.CaptureAppId, s.CaptureAppName, null) });
        }
        appPicker.SelectedItem = appPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is CaptureChoice c &&
            (chosenDisplay != null ? c.DisplayId == chosenDisplay : c.DisplayId == null && c.Key == s.CaptureAppId));
        building = was;
    }

    void FillFallback()
    {
        bool was = building;
        building = true;
        fallbackPicker.Items.Clear();
        foreach (var d in Displays.All()) fallbackPicker.Items.Add(new ComboBoxItem { Content = d.Label, Tag = d.Id });
        var current = Displays.Find(s.DisplayId)?.Id;
        fallbackPicker.SelectedItem = fallbackPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current);
        building = was;
    }

    static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    static FrameworkElement IconLabel(string? exe, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        ImageSource? img = null;
        if (exe != null && !IconCache.TryGetValue(exe, out img))
        {
            try
            {
                using var ic = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                if (ic != null)
                {
                    img = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    img.Freeze();
                }
            }
            catch { }
            IconCache[exe] = img;
        }
        if (img != null) row.Children.Add(new Image { Source = img, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) });
        else if (exe == null) row.Children.Add(new TextBlock { Text = "", FontFamily = Theme.Symbols, FontSize = 14, Margin = new Thickness(1, 1, 9, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    string? ChooseFolder(string title, string start)
    {
        var dlg = new OpenFolderDialog { Title = title, InitialDirectory = start };
        return dlg.ShowDialog(Window.GetWindow(this)) == true ? dlg.FolderName : null;
    }

    void ChooseBackup()
    {
        if (ChooseFolder("Choose where to back up favourites", s.BackupFolder.Length > 0 ? s.BackupFolder : s.OutputDirectory) is not { } f) return;
        if (Backup.IsSame(f, s.OutputDirectory)) Toast.Show("Pick another folder", "That's the folder your clips are in.", Sym.Warning, Theme.Orange);
        else s.BackupFolder = f;
    }


    sealed class HotkeyField : Button
    {
        readonly SettingsContent owner;
        readonly HotkeyAction action;
        bool recording;

        public HotkeyField(SettingsContent owner, HotkeyAction action)
        {
            this.owner = owner; this.action = action;
            SetResourceReference(StyleProperty, typeof(Button)); // subclasses don't get the theme's Button style
            MinWidth = 150;
            Click += (_, _) => { if (recording) Cancel(); else Start(); };
            owner.refreshers.Add(() => { if (!recording) ShowCurrent(); });
            ShowCurrent();
        }

        void ShowCurrent()
        {
            var hk = owner.s.Hotkey(action);
            Content = hk.Display;
            Opacity = hk.IsSet ? 1 : 0.6;
        }

        public void Clear()
        {
            recording = false;
            if (owner.recordingField == this) owner.recordingField = null;
            owner.s.ClearHotkey(action);
            ShowCurrent();
            HotkeyManager.Shared.Resume();
        }

        void Start()
        {
            owner.recordingField?.Cancel();
            recording = true;
            owner.recordingField = this;
            Content = "Press a shortcut…";
            Opacity = 1;
            HotkeyManager.Shared.Suspend();
        }

        public void Cancel()
        {
            if (!recording) return;
            recording = false;
            if (owner.recordingField == this) owner.recordingField = null;
            ShowCurrent();
            HotkeyManager.Shared.Resume();
        }

        public void Take(Key key, ModifierKeys mods)
        {
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            uint m = 0;
            if (mods.HasFlag(ModifierKeys.Control)) m |= Hotkey.Ctrl;
            if (mods.HasFlag(ModifierKeys.Alt)) m |= Hotkey.Alt;
            if (mods.HasFlag(ModifierKeys.Shift)) m |= Hotkey.Shift;
            if (mods.HasFlag(ModifierKeys.Windows)) m |= Hotkey.Win;
            if (m == 0 && !Hotkey.IsFunctionKey(vk)) { Native.MessageBeep(0x30); return; }
            var hk = Hotkey.Make(vk, m);
            recording = false;
            owner.recordingField = null;
            owner.s.SetHotkey(hk, action);
            ShowCurrent();
            HotkeyManager.Shared.Resume();
        }
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (recordingField == null) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.Escape) { recordingField.Clear(); return; }
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)
            return;
        recordingField.Take(key, Keyboard.Modifiers);
    }


    SettingsPage current;

    void Section(string title, FrameworkElement[] rows, TextBlock? footer = null)
    {
        if (!Has(current)) return;
        // In the overlay the page already has this name above it.
        bool repeat = inOverlay && string.Equals(title, current.Title(), StringComparison.OrdinalIgnoreCase);
        var header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(4, repeat ? 10 : 16, 0, 8) };
        if (flat)
        {
            header.Text = title.ToUpperInvariant();
            header.FontSize = 11.5;
            header.Margin = new Thickness(2, repeat ? 6 : 18, 0, 8);
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        }
        if (!repeat) root.Children.Add(header);
        var stack = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                var line = new Border { Height = 1, Margin = new Thickness(16, 0, 0, 0) };
                line.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
                var row = rows[i];
                line.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = row });
                stack.Children.Add(line);
            }
            stack.Children.Add(rows[i]);
        }
        var card = new Border { CornerRadius = new CornerRadius(flat ? 0 : 8), BorderThickness = new Thickness(1), Child = stack };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        root.Children.Add(card);
        if (footer != null) root.Children.Add(footer);
    }

    static TextBlock Footer(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 6, 4, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }

    static FrameworkElement Row(string label, FrameworkElement control) =>
        Row(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, control);

    static FrameworkElement Row(TextBlock label, FrameworkElement control)
    {
        var g = new DockPanel { Margin = new Thickness(16, 8, 12, 8), LastChildFill = false, MinHeight = 32 };
        DockPanel.SetDock(label, Dock.Left);
        DockPanel.SetDock(control, Dock.Right);
        control.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(0, 0, 16, 0);
        g.Children.Add(label);
        g.Children.Add(control);
        return g;
    }

    static FrameworkElement Pad(FrameworkElement e)
    {
        e.Margin = new Thickness(16, 10, 12, 10);
        return e;
    }

    FrameworkElement Toggle(string label, bool value, Action<bool> set)
    {
        var cb = new CheckBox { Content = label, IsChecked = value };
        cb.Click += (_, _) => set(cb.IsChecked == true);
        return Pad(cb);
    }

    ComboBox Combo<T>(IEnumerable<(string label, T value)> items, T current, Action<T> set)
    {
        var box = new ComboBox { MinWidth = 220 };
        foreach (var (label, value) in items) box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, current)) ?? box.Items.OfType<ComboBoxItem>().FirstOrDefault();
        box.SelectionChanged += (_, _) =>
        {
            if (!building && box.SelectedItem is ComboBoxItem { Tag: T v }) set(v);
        };
        return box;
    }
}

static class LoginItem
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Rewind";

    public static bool Enabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is string v && Environment.ProcessPath is { } exe &&
                   v.Contains(exe, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(Name, throwOnMissingValue: false);
    }
}
