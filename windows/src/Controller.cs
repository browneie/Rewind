using System.Diagnostics;
using System.Windows.Threading;

namespace Rewind;

sealed class Controller
{
    public static Controller Shared { get; } = new();

    public bool ReplayActive { get; private set; }
    public bool Recording { get; private set; }
    public DateTime? RecordingStart { get; private set; }
    public bool IsCapturing { get; private set; }
    public string CaptureInfo { get; private set; } = "";
    public event Action? StateChanged;

    readonly Settings settings = Settings.Shared;
    public MediaRouter Router { get; } = new();
    readonly CaptureEngine engine = new();
    readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    CaptureSignature? runningSignature;
    Task opChain = Task.CompletedTask;
    readonly DispatcherTimer retargetTimer;
    Action? retargetWork;
    readonly DispatcherTimer appWatch;
    bool appWasRunning;
    int retargetAttempts;
    Task? finishing;
    /// Replays and recordings still being written (quitting, updating and uninstalling wait for these).
    public int SavesInFlight { get; private set; }

    Controller()
    {
        engine.OnVideo = Router.Video;
        engine.OnAudio = Router.Audio;
        engine.OnAppAudio = Router.AppAudio;
        engine.OnStop = e => ui.BeginInvoke(() => CaptureDied(e));
        engine.OnTargetClosed = () => ui.BeginInvoke(() => { if (!Recording) ScheduleRetarget(0.5, force: true); });
        Router.Replay.Duration = settings.ReplaySeconds;
        Router.Replay.OnDriveProblem = why =>
        {
            Log.Info("long replay: " + why);
            Toast.Show("Long replays are paused", $"{why}. The last {Format.Duration(settings.ReplaySeconds)} can still be saved.",
                Sym.Warning, Theme.Orange, duration: 8);
        };

        retargetTimer = new DispatcherTimer(DispatcherPriority.Normal, ui);
        retargetTimer.Tick += (_, _) => { retargetTimer.Stop(); var w = retargetWork; retargetWork = null; w?.Invoke(); };

        // Retarget when the chosen app opens or quits (Windows has no launch notifications without admin rights).
        appWatch = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => WatchApp(), ui);
        appWatch.Start();
    }

    void Changed() => StateChanged?.Invoke();

    void WatchApp()
    {
        WatchGames();
        if (settings.CaptureAppId.Length == 0) { appWasRunning = false; return; }
        bool running = AppTarget.IsRunning(settings.CaptureAppId);
        if (running == appWasRunning) return;
        appWasRunning = running;
        // Give a launching app a moment to open its window.
        ScheduleRetarget(running ? 3 : 0.5, force: false);
    }

    // MARK: The game in front

    /// Clips saved since each game opened, and which program it is, for the session recap.
    readonly Dictionary<string, (string Key, List<string> Clips)> session = new();

    /// A game is in front (or behind the overlay), so nothing heavy should run.
    public bool Playing { get; private set; } = InputRecorder.GameInFront(Settings.Shared.CaptureAppId);

    /// Every 2 seconds: whose settings to use, whether to note keys, and whether a game has closed.
    void WatchGames()
    {
        if (!overlayVisible) Playing = InputRecorder.GameInFront(settings.CaptureAppId);
        var front = ForegroundGame();
        if (front is { } f && settings.Games.ContainsKey(f.Key)) settings.SetActiveGame(f.Key);
        else if (settings.ActiveGame.Length > 0 && !AppTarget.IsRunning(settings.ActiveGame)) settings.SetActiveGame("");
        UpdateInputs();
        UpdateLongReplay();
        foreach (var (name, (key, clips)) in session.ToList())
        {
            if (AppTarget.IsRunning(key)) continue;
            session.Remove(name);
            // Renamed, deleted or moved since: already dealt with.
            var left = clips.Where(File.Exists).Reverse().Select(p => new ClipItem(p, File.GetCreationTime(p))).ToList();
            if (left.Count == 0 || !settings.SessionRecap) continue;
            void Open() => OverlayController.ShowRecap(new Recap(name, left));
            Toast.Show($"{name} session", $"You saved {left.Count} clip{(left.Count == 1 ? "" : "s")}. Keep or delete them?", Sym.Film, Theme.Accent,
                duration: 12, onClick: Open, button: ("Review", Open));
        }
    }

    /// The game long replays were last told about.
    (string Name, string Key)? longReplayGame;

    /// Tells the buffer whether replays may go to the drive, and which game is in front.
    void UpdateLongReplay()
    {
        bool on = settings.LongReplay && (ReplayActive || replayRetry != null); // what's kept survives the wait to try again
        Router.Replay.Long = on ? new LongReplay(settings.LongReplayGB * 1_000_000_000L, LongReplay.DefaultFolder) : null;
        // The overlay is in front now, but it isn't recorded: the game behind it still counts.
        if (on && overlayVisible) return;
        var game = !on || settings.LongReplayEverything ? null : GameForLongReplay();
        // A game keeps the name it came with: some put the level in their window's title.
        if (game?.Key != longReplayGame?.Key) longReplayGame = game;
        if (longReplayGame != null && !sawGame) { sawGame = true; Log.Info("long replay: a game is in front"); }
        Router.Replay.SetInGame(on && settings.LongReplayEverything ? "" : longReplayGame?.Name, Clock.Now);
    }

    /// Whether long replays have seen a game since Instant Replay came on, and when that was.
    bool sawGame;
    DateTime replaySince;

    /// This decides what's written to the drive: the app picked in Settings, or on the captured screen, one with its own
    /// settings, one Windows lists as a game, or with "Treat fullscreen apps as games" on, one that fills the screen.
    (string Name, string Key)? GameForLongReplay()
    {
        if (ForegroundGame() is not { } g) return null;
        if (g.Key == settings.CaptureAppId) return g;
        var hwnd = Native.GetForegroundWindow();
        if (Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST) != Displays.Find(settings.DisplayId)?.Handle) return null;
        if (settings.Games.ContainsKey(g.Key) || settings.FullscreenAppsAreGames && Native.FillsMonitor(hwnd)) return g;
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        return Native.ProcessPath(pid) is { } path && WindowsGames.Contains(path) ? g : null;
    }

    /// Runs the key recorder only when it's wanted, and has it look only while a game is in front.
    void UpdateInputs()
    {
        var r = InputRecorder.Shared;
        if (!settings.RecordInputs || !IsCapturing) { r.Stop(); return; }
        r.Keys = settings.InputKeys;
        r.Keep(settings.LongReplay ? 86_400 : settings.ReplaySeconds, recordingClock);
        r.Watching = !overlayVisible && InputRecorder.GameInFront(settings.CaptureAppId);
        r.Start();
    }
    /// When the recording in progress started, on the capture clock.
    double? recordingClock;

    /// Notes what a saved clip is from.
    /// `span`: its first and last frame, on the capture clock.
    void Tag(string path, (string Name, string Key)? game, InputTrack? inputs, (double Start, double End)? span = null)
    {
        if (span is { } t)
        {
            double clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Clock.Seconds(Clock.Now) * 1000;
            ClipTags.Set(path, ClipTags.Span, new ClipSpan((long)(clock + t.Start * 1000), (long)(clock + t.End * 1000)).Text);
        }
        ClipTags.Set(path, ClipTags.Game, game?.Name);
        if (inputs != null) ClipTags.Set(path, ClipTags.Inputs, inputs.Text);
        if (game is not { } g || g.Key.Length == 0) return;
        if (!session.TryGetValue(g.Name, out var s)) session[g.Name] = s = (g.Key, new());
        s.Clips.Add(path);
    }

    void ScheduleRetarget(double seconds, bool force)
    {
        retargetTimer.Stop();
        retargetWork = () =>
        {
            if (force && IsCapturing && !Recording) runningSignature = null;
            SettingsChanged();
        };
        retargetTimer.Interval = TimeSpan.FromSeconds(seconds);
        retargetTimer.Start();
    }


    public void Perform(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleOverlay: OverlayController.Toggle(); break;
            case HotkeyAction.SaveReplay: SaveReplay(); break;
            case HotkeyAction.ToggleReplay: ToggleReplay(); break;
            case HotkeyAction.ToggleRecording: ToggleRecording(); break;
            case HotkeyAction.Screenshot: Screenshot(); break;
        }
    }

    public void ToggleReplay() { if (ReplayActive) StopReplay(); else StartReplay(); }
    public void ToggleRecording() { if (Recording) StopRecording(); else StartRecording(); }

    static string Joined(string first, string hint) => hint.Length == 0 ? first : $"{first} · {hint}";

    AudioTrack[][] ReplayAudioGroups()
    {
        var tracks = new List<AudioTrack>();
        if (settings.SystemAudio) tracks.Add(AudioTrack.System);
        if (settings.Microphone) tracks.Add(AudioTrack.Mic);
        return ClipWriter.AudioTracks(tracks, settings.MixMicrophone);
    }

    public void StartReplay()
    {
        if (ReplayActive) return;
        replayRetries = 0;
        EndSession();
        sawGame = false;
        replaySince = DateTime.UtcNow;
        BeginReplay();
    }

    void BeginReplay()
    {
        replayRetry?.Stop();
        replayRetry = null;
        Router.Replay.Duration = settings.ReplaySeconds;
        Router.Replay.SetAudioGroups(ReplayAudioGroups());
        Router.BufferReplay = true;
        ReplayActive = true;
        UpdateLongReplay();
        Changed();
        Reconcile(ok =>
        {
            if (!ok || !ReplayActive) return;
            var what = engine.CapturedApp is { } app ? $"{app} · " : "";
            Toast.Show("Instant Replay is on",
                Joined($"{what}Keeping the last {Format.Duration(settings.ReplaySeconds)}", settings.HotkeyHint(HotkeyAction.SaveReplay, "to save")),
                Sym.Replay, Theme.Accent);
        });
    }

    public void StopReplay()
    {
        if (!ReplayActive) return;
        Router.BufferReplay = false;
        double saving = EndSession(), on = (DateTime.UtcNow - replaySince).TotalSeconds;
        ReplayActive = false;
        UpdateLongReplay();
        Changed();
        bool more = on > settings.ReplaySeconds + 15;
        Toast.Show("Instant Replay is off", SessionNote(saving, settings.LongReplay, sawGame || settings.LongReplayEverything, more), Sym.ReplayOff, Theme.Gray, duration: more ? 8 : 3.5);
        Log.Info($"instant replay off after {on:F0}s: long replays {(settings.LongReplay ? "on" : "off")}, keeping {(settings.LongReplayEverything ? "everything" : sawGame ? "games, saw one" : "games, saw none")}, saving {saving:F0}s");
        Reconcile();
    }

    /// What the notice says when Instant Replay goes off. `more`: it was on for longer than a replay is.
    internal static string? SessionNote(double saving, bool longReplays, bool game, bool more) =>
        !longReplays ? more ? "The whole session wasn't kept. To save it next time, turn on Long replays in Settings." : null
        : more && !game ? (saving > 0 ? $"Saving the last {Format.Duration(saving)}. " : "") + "The rest wasn't kept, as no game was seen. In Settings, set Keep to Everything on screen."
        : saving > 0 ? $"Saving the {Format.Duration(saving)} it recorded. You can keep playing." : null;

    /// The replays saved since Instant Replay came on, on the capture clock.
    ClipMarks savedReplays = new(new());

    /// Instant Replay is over. With long replays on, all it kept is saved, with the replays saved along the way highlighted.
    /// Returns how many seconds that is.
    double EndSession()
    {
        double saved = 0, whole = 0;
        if (Router.Replay.Long != null)
        {
            long room = (LiveRecorder.FreeSpace(settings.OutputDirectory) ?? long.MaxValue) - LiveRecorder.Reserve;
            foreach (var part in Router.Replay.Stretches()) // newest first, as those matter most when there isn't room for all
            {
                double length = Clock.Seconds(part.End - part.Start);
                if (length <= 5) continue;
                whole += length;
                // The bitrate varies, so a part that's cut to fit gets a little less than its share.
                double fits = part.Bytes <= room ? length : part.IsCurrent ? length * Math.Max(room, 0) / part.Bytes * 0.9 : 0;
                if (fits <= 5) continue;
                Save(fits < length ? Router.Replay.Snapshot(fits) : Router.Replay.Snapshot(part), part.IsCurrent ? null : part.Game, session: true);
                room -= part.Bytes;
                saved += fits;
            }
        }
        Router.Replay.Clear();
        savedReplays = new(new());
        if (saved < whole)
            Toast.Show("Not enough room for the whole session", $"Saving the newest {Format.Duration(saved)} of {Format.Duration(whole)}.", Sym.Warning, Theme.Orange, duration: 8);
        return saved;
    }

    public void SaveReplay()
    {
        if (!ReplayActive)
        {
            var hint = settings.HotkeyHint(HotkeyAction.ToggleReplay, "to turn it on");
            Toast.Show("Instant Replay is off", hint.Length == 0 ? "Turn it on from the overlay or the tray menu." : "Press " + hint,
                Sym.Warning, Theme.Orange);
            return;
        }
        var snap = Router.Replay.Snapshot();
        if (!snap.IsEmpty) savedReplays.Parts.Add(((long)(Clock.Seconds(snap.Start) * 1000), (long)(Clock.Seconds(snap.End) * 1000)));
        Save(snap);
    }

    /// A longer part of a long replay, from the "Save more" menu.
    public sealed record LongerSave(string Title, double Seconds, ReplayStretch? Stretch = null);

    /// What can be saved beyond the usual replay: longer lengths of the current footage, then earlier parts, newest first.
    public List<LongerSave> LongerSaves()
    {
        var list = new List<LongerSave>();
        if (!ReplayActive || !settings.LongReplay) return list;
        var all = Router.Replay.Stretches();
        double Length(ReplayStretch p) => Clock.Seconds(p.End - p.Start);
        string At(long t) => DateTime.Now.AddSeconds(Clock.Seconds(t - Clock.Now)).ToString("t");
        if (all.Find(p => p.IsCurrent) is { } now && Length(now) is var whole && whole > settings.ReplaySeconds + 5)
        {
            foreach (int s in new[] { 300, 600, 1200, 1800, 3600, 7200, 14_400 })
            {
                if (s <= settings.ReplaySeconds || s >= whole) continue;
                var length = s < 3600 ? $"{s / 60} minutes" : s == 3600 ? "hour" : $"{s / 3600} hours";
                list.Add(new($"Last {length} · {SizeText((long)(now.Bytes * (s / whole)))}", s));
            }
            list.Add(new($"All of the last {Format.Duration(whole)} · {SizeText(now.Bytes)}", double.PositiveInfinity));
        }
        foreach (var p in all.Where(p => !p.IsCurrent && Length(p) > 5))
            list.Add(new($"{(p.Game.Length == 0 ? "" : p.Game + ", ")}{At(p.Start)} to {At(p.End)} · {Format.Duration(Length(p))} · {SizeText(p.Bytes)}", Length(p), p));
        return list;
    }

    public void Save(LongerSave longer)
    {
        if (longer.Stretch is { } part) Save(Router.Replay.Snapshot(part), part.Game);
        else Save(Router.Replay.Snapshot(longer.Seconds));
    }

    /// `gameName`: the game it's from, when that isn't the one in front. `session`: it's what Instant Replay kept until it went off.
    async void Save(ReplaySnapshot snap, string? gameName = null, bool session = false)
    {
        using var held = snap;
        if (snap.IsEmpty)
        {
            Toast.Show("Nothing to save yet", "The replay buffer is still empty.", Sym.Hourglass, Theme.Orange);
            return;
        }
        if (MakeOutputPath(NamePrefix("Replay"), "mp4") is not { } path) return;
        long bytes = snap.Older.Sum(c => c.Bytes);
        if (bytes > 0 && LiveRecorder.FreeSpace(path) < bytes + LiveRecorder.Reserve)
        {
            Toast.Show("Not enough room to save that", $"It needs about {SizeText(bytes)}. Make some room, or save a shorter one.", Sym.Warning, Theme.Orange, duration: 8);
            return;
        }
        if (bytes > 1_000_000_000 && !session)
            Toast.Show($"Saving {Format.Duration(snap.Seconds)}", "This can take a minute. You can keep playing.", Sym.Hourglass, Theme.Accent);
        (string Name, string Key)? game = gameName == null ? CurrentGame() : gameName.Length == 0 ? null : (gameName, "");
        var inputs = settings.RecordInputs ? InputRecorder.Shared.Track(Clock.Seconds(snap.Start), Clock.Seconds(snap.End)) : null;
        var marks = session ? savedReplays.Part(Clock.Seconds(snap.Start), Clock.Seconds(snap.End)) : null;
        SavesInFlight++;
        try
        {
            double length = await ClipWriter.WriteAsync(snap, path);
            Tag(path, game, inputs, (Clock.Seconds(snap.Start), Clock.Seconds(snap.End)));
            if (marks != null) ClipTags.Set(path, ClipTags.Marks, marks.Text);
            ClipLibrary.RefreshIfShown();
            Toast.Show(session ? "Session saved" : "Replay saved", $"{Format.Duration(length)} · {Path.GetFileName(path)}", Sym.Check, Theme.Accent, duration: 5,
                onClick: () => OverlayController.Show(path), button: ("Copy", () => ClipSharer.Copy(path)));
        }
        catch (Exception e)
        {
            Log.Error("save replay", e);
            Toast.Error("Couldn't save replay", e);
        }
        finally { SavesInFlight--; }
    }

    public void StartRecording()
    {
        if (Recording || MakeOutputPath(NamePrefix("Recording"), "mp4") is not { } path) return;
        if (LiveRecorder.FreeSpace(path) < LiveRecorder.Reserve)
        {
            Toast.Show("The drive is almost full", "Make some room before recording.", Sym.Warning, Theme.Orange, duration: 6);
            return;
        }
        var tracks = new List<AudioTrack>();
        if (settings.SystemAudio) tracks.Add(AudioTrack.System);
        if (settings.Microphone) tracks.Add(AudioTrack.Mic);
        var rec = new LiveRecorder(path, tracks, settings.MixMicrophone) { RequestKeyframe = engine.ForceKeyframe };
        Router.Recorder = rec;
        Recording = true;
        RecordingStart = DateTime.Now;
        recordingGame = CurrentGame();
        recordingClock = Clock.Seconds(Clock.Now);
        UpdateInputs();
        Changed();
        rec.OnProblem = why => ui.BeginInvoke(() => { if (Router.Recorder == rec) StopRecording(why); });
        engine.ForceKeyframe();
        Reconcile(ok =>
        {
            if (!ok || !Recording) return;
            engine.ForceKeyframe();
            var hint = engine.Paused ? "Close the overlay: the picture is held while it's open" : settings.HotkeyHint(HotkeyAction.ToggleRecording, "to stop");
            Log.Info("recording started" + (engine.Paused ? ", with the overlay open" : ""));
            Toast.Show("Recording started", hint.Length == 0 ? null : hint, Sym.RecordFill, Theme.Record);
        });
    }

    /// `because`: why it's stopping by itself.
    public Task StopRecording(string? because = null)
    {
        if (!Recording || Router.Recorder is not { } rec) return finishing ?? Task.CompletedTask;
        Router.Recorder = null;
        Recording = false;
        RecordingStart = null;
        Changed();
        // Taken now: capture (and the key recorder with it) may stop before the file is finished.
        finishing = Finish(rec, recordingGame, settings.RecordInputs ? InputRecorder.Shared.All() : null);
        recordingClock = null;
        Reconcile();
        return finishing;

        async Task Finish(LiveRecorder rec, (string Name, string Key)? game, InputTrack? keys)
        {
            SavesInFlight++;
            try
            {
                double length = await rec.FinishAsync();
                Tag(rec.Path, game, rec.Span is { } span ? keys?.Part(span.Start, span.End) : null, rec.Span);
                ClipLibrary.RefreshIfShown();
                var note = because != null ? because.TrimEnd('.') + ", so recording stopped · " : rec.Dropped > 0 ? "The drive couldn't keep up, so parts skip · " : "";
                Toast.Show("Recording saved", $"{note}{Format.Duration(length)} · {Path.GetFileName(rec.Path)}",
                    note.Length == 0 ? Sym.Check : Sym.Warning, note.Length == 0 ? Theme.Accent : Theme.Orange, duration: note.Length == 0 ? 5 : 10,
                    onClick: () => OverlayController.Show(rec.Path), button: ("Copy", () => ClipSharer.Copy(rec.Path)));
            }
            catch (Exception e)
            {
                Log.Error("recording", e);
                Toast.Error("Recording failed", e);
            }
            finally { SavesInFlight--; }
        }
    }

    public async void Screenshot()
    {
        if (MakeOutputPath(NamePrefix("Screenshot"), "png") is not { } path) return;
        var game = CurrentGame();
        try
        {
            // While capturing, the screenshot is the newest frame from before the overlay opened. Otherwise a
            // fresh capture would see the overlay, so close it first.
            if (overlayVisible && !IsCapturing)
            {
                OverlayController.Hide();
                await Task.Delay(300);
            }
            await engine.ScreenshotAsync(settings.DisplayId, settings.CaptureAppId, settings.ShowCursor, path);
            Tag(path, game, null);
            ClipLibrary.RefreshIfShown();
            Toast.Show("Screenshot saved", Path.GetFileName(path), Sym.Camera, Theme.Screenshot, onClick: () => OverlayController.Show(path),
                button: ("Copy", () => ClipSharer.Copy(path)));
        }
        catch (Exception e)
        {
            Log.Error("screenshot", e);
            Toast.Error("Screenshot failed", e);
        }
    }

    public void OpenClipsFolder()
    {
        try
        {
            Directory.CreateDirectory(settings.OutputDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{settings.OutputDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception e) { Toast.Error("Couldn't open the clips folder", e); }
    }

    public void SettingsChanged()
    {
        Router.Replay.Duration = settings.ReplaySeconds;
        var cleanupSig = settings.AutoCleanup ? $"{settings.CleanupDays}|{settings.OutputDirectory}" : "";
        if (cleanupSig != lastCleanupSig) { lastCleanupSig = cleanupSig; CleanUpOldClips(); }
        var backupSig = settings.BackupFavorites ? settings.BackupFolder : "";
        if (backupSig != lastBackupSig) { lastBackupSig = backupSig; Backup.Run(); }
        // Mixing the mic in (or not) changes how replay audio is encoded; the buffered audio starts over.
        if (ReplayActive) Router.Replay.SetAudioGroups(ReplayAudioGroups());
        UpdatePause();
        if (IsCapturing && runningSignature != settings.CaptureSignature) Reconcile();
        UpdateInputs();
        UpdateLongReplay();
        PhoneServer.Update();
    }

    string lastCleanupSig = "", lastBackupSig = "";
    DispatcherTimer? cleanupTimer;

    /// Checks now, then every hour while Rewind runs.
    public void StartCleanupSchedule()
    {
        lastBackupSig = settings.BackupFavorites ? settings.BackupFolder : "";
        Backup.Run();
        lastCleanupSig = settings.AutoCleanup ? $"{settings.CleanupDays}|{settings.OutputDirectory}" : "";
        CleanUpOldClips();
        cleanupTimer ??= new DispatcherTimer(TimeSpan.FromHours(1), DispatcherPriority.Background, (_, _) => CleanUpOldClips(), ui);
        cleanupTimer.Start();
    }

    public void CleanUpOldClips()
    {
        if (!settings.AutoCleanup) return;
        string dir = settings.OutputDirectory;
        int days = settings.CleanupDays;
        var prefixes = settings.AppPrefixes.ToList();
        var keep = Router.Recorder is { } r ? new[] { r.Path } : Array.Empty<string>();
        Task.Run(() =>
        {
            var res = Cleanup.Run(dir, days, DateTime.Now, keep, prefixes);
            if (res.Count == 0) return;
            Toast.Show($"Moved {res.Count} old {(res.Count == 1 ? "file" : "files")} to the Recycle Bin",
                $"Older than {days} {(days == 1 ? "day" : "days")} · {SizeText(res.Bytes)} freed once the bin is emptied",
                Sym.Trash, Theme.Gray);
        });
    }

    public static string SizeText(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):F1} GB"
        : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):F0} MB" : $"{Math.Max(bytes / 1024, 1)} KB";

    /// "Roblox" while capturing just that app, otherwise the usual "Replay" / "Recording" / "Screenshot".
    string NamePrefix(string fallback)
    {
        string? app = IsCapturing ? engine.CapturedApp
            : settings.CaptureAppId.Length > 0 && settings.CaptureAppName.Length > 0 && AppTarget.IsRunning(settings.CaptureAppId)
                // Its window's name now: the same program can be another game than when it was chosen (javaw.exe).
                ? AppTarget.FindWindow(settings.CaptureAppId)?.Name ?? settings.CaptureAppName : null;
        return app != null && settings.ClipPrefix(app) is { } prefix ? prefix : fallback;
    }

    bool overlayVisible;
    /// The game in front when the overlay opened (the overlay itself is in front while it's open).
    (string Name, string Key)? gameUnderOverlay;
    /// The game a recording in progress is from (ClipTags).
    (string Name, string Key)? recordingGame;

    /// The game a clip being saved now is from: the captured app, or with a whole display captured, the app in
    /// front (or the one that was, before the overlay opened). Null for Explorer and the like.
    (string Name, string Key)? CurrentGame() => engine.CapturedApp is { } app ? (app, settings.CaptureAppId) : ForegroundGame() ?? (overlayVisible ? gameUnderOverlay : null);

    /// Named the way the app list names it (AppTarget.DisplayName), so a game's clips group together whether its
    /// window or the whole display was captured; Minecraft (javaw.exe) is named from its window, not "Java(TM)…".
    static (string Name, string Key)? ForegroundGame()
    {
        try
        {
            var hwnd = Native.GetForegroundWindow();
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId || Native.ProcessPath(pid) is not { } path) return null;
            if (AppTarget.Key(path) is "explorer.exe" or "shellexperiencehost.exe" or "startmenuexperiencehost.exe" or "searchhost.exe"
                or "lockapp.exe" or "applicationframehost.exe" or "textinputhost.exe") return null;
            var name = AppTarget.DisplayName(path, Native.WindowTitle(hwnd)).Trim();
            return name.Length > 0 ? (name, AppTarget.Key(path)) : null;
        }
        catch { return null; }
    }

    /// The overlay opened or closed. A whole-display capture would record it too, so the video holds while it's
    /// open (capturing one app's window never includes it).
    public void OverlayChanged(bool visible)
    {
        if (visible && !overlayVisible) gameUnderOverlay = ForegroundGame();
        overlayVisible = visible;
        UpdatePause();
        UpdateInputs();
        UpdateLongReplay();
    }

    void UpdatePause() =>
        engine.Paused = overlayVisible && IsCapturing && engine.CapturedApp == null;

    public double BufferedSeconds => Router.Replay.BufferedSeconds;
    public long BufferBytes => Router.Replay.Bytes;


    void Reconcile(Action<bool>? completion = null)
    {
        var prev = opChain;
        opChain = Run();

        async Task Run()
        {
            await prev;
            bool ok;
            try { ok = await ReconcileNow(); }
            catch (Exception e) { Log.Error("reconcile", e); ok = false; }
            completion?.Invoke(ok);
        }
    }

    async Task<bool> ReconcileNow()
    {
        bool want = ReplayActive || Recording;
        var sig = settings.CaptureSignature;
        if (!want)
        {
            if (IsCapturing) { await engine.StopAsync(); MarkStopped(); }
            return true;
        }
        if (IsCapturing)
        {
            // Don't restart mid-recording; changed settings apply once it stops.
            if (sig == runningSignature || Recording) return true;
            var previous = runningSignature;
            await engine.StopAsync();
            MarkStopped();
            Router.Replay.Interrupt();
            if (previous?.AppRunning == sig.AppRunning || sig.AppId.Length == 0)
                Toast.Show("Capture settings updated", "The replay buffer was restarted.", Sym.Gear, Theme.Accent);
        }
        try
        {
            await engine.StartAsync(sig);
            IsCapturing = true;
            captureStarted = DateTime.UtcNow;
            runningSignature = sig;
            CaptureInfo = engine.Info;
            UpdatePause();
            Changed();
            Log.Info("capturing: " + CaptureInfo);
            AnnounceTarget(sig);
            ReportWarnings();
            return true;
        }
        catch (Exception e)
        {
            Log.Error("start capture", e);
            // Trying again after capture stopped by itself: only the last failure is worth a notice.
            bool again = ReplayActive && !Recording && replayRetries > 0 && replayRetries < RetryDelays.Length;
            if (!again) Toast.Error("Couldn't start capture", e);
            FailAll();
            if (again) RetryReplay(); else EndSession();
            return false;
        }
    }

    void AnnounceTarget(CaptureSignature sig)
    {
        if (sig.AppId.Length == 0) return;
        var name = sig.AppName.Length == 0 ? "The chosen app" : sig.AppName;
        if (engine.CapturedApp is { } app)
        {
            retargetAttempts = 0;
            Toast.Show($"Capturing {app}", $"Only {app}'s window and sound are recorded.", Sym.App, Theme.Accent);
        }
        else if (sig.AppRunning)
        {
            if (retargetAttempts++ < 10) ScheduleRetarget(3, force: true);
            else retargetAttempts = 0;
        }
        else
        {
            Toast.Show($"{name} isn't running", "Capturing the whole display until it opens.", Sym.Display, Theme.Orange);
        }
    }

    void ReportWarnings()
    {
        var w = engine.Warnings.FirstOrDefault();
        if (w == null) return;
        if (w.StartsWith("Game capture"))
            Toast.Show("Game capture is off for now", w, Sym.Warning, Theme.Orange, duration: 7);
        else if (w.Contains("access is off"))
            Toast.Show("Microphone access is off", "Click to open Windows privacy settings, allow desktop apps, then try again.",
                Sym.Lock, Theme.Orange, duration: 8, onClick: () => Native.OpenUrl("ms-settings:privacy-microphone"));
        else
            Toast.Show("Recording without some audio", w, Sym.Warning, Theme.Orange, duration: 6);
    }

    void MarkStopped()
    {
        IsCapturing = false;
        runningSignature = null;
        CaptureInfo = "";
        UpdatePause();
        UpdateInputs();
        Changed();
    }

    void CaptureDied(Exception error)
    {
        bool wasReplaying = ReplayActive;
        MarkStopped();
        Toast.Error("Capture stopped", error);
        FailAll();
        if (!wasReplaying) { EndSession(); return; }
        if (DateTime.UtcNow - captureStarted > TimeSpan.FromMinutes(1)) replayRetries = 0;
        RetryReplay();
    }

    static readonly double[] RetryDelays = { 3, 10, 30, 60, 120 };
    DateTime captureStarted;
    int replayRetries;
    DispatcherTimer? replayRetry;

    /// Turns Instant Replay back on after capture stopped by itself (a display went away, the graphics driver restarted).
    void RetryReplay()
    {
        replayRetry?.Stop();
        if (replayRetries >= RetryDelays.Length) { replayRetry = null; EndSession(); return; }
        var timer = replayRetry = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromSeconds(RetryDelays[replayRetries++]) };
        timer.Tick += (_, _) => { timer.Stop(); if (!ReplayActive) BeginReplay(); };
        timer.Start();
    }

    void FailAll()
    {
        Router.BufferReplay = false;
        Router.Replay.Interrupt();
        ReplayActive = false;
        Changed();
        if (Recording) StopRecording();
    }

    string? MakeOutputPath(string prefix, string ext)
    {
        var dir = settings.OutputDirectory;
        try { Directory.CreateDirectory(dir); }
        catch (Exception e)
        {
            Toast.Error($"Can't write to {dir}", e);
            return null;
        }
        var b = $"{prefix} {DateTime.Now:yyyy-MM-dd 'at' HH.mm.ss}";
        var path = Path.Combine(dir, $"{b}.{ext}");
        for (int n = 2; File.Exists(path) || givenNames.Contains(path); n++) path = Path.Combine(dir, $"{b} ({n}).{ext}");
        givenNames.Add(path);
        return path;
    }
    /// Names already given out: a clip that's still being saved has no file under its name yet.
    readonly HashSet<string> givenNames = new(StringComparer.OrdinalIgnoreCase);

    public static void Reveal(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception e) { Log.Error("reveal", e); }
    }

    /// Stops a recording and waits until everything being saved is on the drive, or `seconds` have passed.
    public async Task FinishSavesAsync(double seconds)
    {
        if (Recording) _ = StopRecording();
        var watch = Stopwatch.StartNew();
        while (SavesInFlight > 0 && watch.Elapsed.TotalSeconds < seconds) await Task.Delay(100);
    }

    /// Finishes recordings a crash or power cut left behind.
    public void RecoverRecordings()
    {
        var dir = settings.OutputDirectory;
        Task.Run(() =>
        {
            if (!Directory.Exists(dir)) return;
            foreach (var index in Directory.GetFiles(dir, "*" + Mp4Muxer.JournalSuffix))
            {
                var path = index[..^Mp4Muxer.JournalSuffix.Length];
                try
                {
                    double seconds = Mp4Muxer.Recover(path);
                    if (seconds <= 0) continue;
                    Log.Info($"recovered {Path.GetFileName(path)}: {seconds:F1}s");
                    Toast.Show("Recording recovered", $"Rewind closed before it was finished · {Format.Duration(seconds)} · {Path.GetFileName(path)}",
                        Sym.Check, Theme.Accent, duration: 8, onClick: () => OverlayController.Show(path));
                }
                catch (Exception e) { Log.Error("recovering " + Path.GetFileName(path), e); } // tried again next time
            }
        }).ContinueWith(t => { if (t.Exception != null) Log.Error("recovering recordings", t.Exception); });
    }

    public async Task ShutdownAsync()
    {
        if (Recording || SavesInFlight > 0)
            Toast.Show("Finishing your clip", "Rewind quits when it's saved.", Sym.Hourglass, Theme.Accent, duration: 30);
        await FinishSavesAsync(120);
        Router.BufferReplay = false;
        ReplayActive = false;
        try { await Task.WhenAny(engine.StopAsync(), Task.Delay(3000)); } catch { }
    }
}

static class Format
{
    public static string Duration(double s)
    {
        int t = (int)Math.Round(s);
        return t < 60 ? $"{t}s" : t < 3600 ? $"{t / 60}:{t % 60:00}" : $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}";
    }

    /// "12.3 MB", like Explorer (1 MB = 1,000,000 bytes here, as upload limits count them).
    public static string Bytes(long b) =>
        b >= 1_000_000_000 ? $"{b / 1e9:0.0} GB" : b >= 1_000_000 ? $"{b / 1e6:0.0} MB" : $"{Math.Max(b, 0) / 1e3:0} KB";
}
