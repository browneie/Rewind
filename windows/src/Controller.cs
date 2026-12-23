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

    /// Every 2 seconds: whose settings to use, whether to note keys, and whether a game has closed.
    void WatchGames()
    {
        var front = ForegroundGame();
        if (front is { } f && settings.Games.ContainsKey(f.Key)) settings.SetActiveGame(f.Key);
        else if (settings.ActiveGame.Length > 0 && !AppTarget.IsRunning(settings.ActiveGame)) settings.SetActiveGame("");
        UpdateInputs();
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

    /// Runs the key recorder only when it's wanted, and has it look only while a game is in front.
    void UpdateInputs()
    {
        var r = InputRecorder.Shared;
        if (!settings.RecordInputs || !IsCapturing) { r.Stop(); return; }
        r.Keep(settings.ReplaySeconds, recordingClock);
        r.Watching = !overlayVisible && InputRecorder.GameInFront(settings.CaptureAppId);
        r.Start();
    }
    /// When the recording in progress started, on the capture clock.
    double? recordingClock;

    /// Notes what a saved clip is from.
    void Tag(string path, (string Name, string Key)? game, InputTrack? inputs)
    {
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
        BeginReplay();
    }

    void BeginReplay()
    {
        replayRetry?.Stop();
        Router.Replay.Clear();
        Router.Replay.Duration = settings.ReplaySeconds;
        Router.Replay.SetAudioGroups(ReplayAudioGroups());
        Router.BufferReplay = true;
        ReplayActive = true;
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
        Router.Replay.Clear();
        ReplayActive = false;
        Changed();
        Toast.Show("Instant Replay is off", null, Sym.ReplayOff, Theme.Gray);
        Reconcile();
    }

    public async void SaveReplay()
    {
        if (!ReplayActive)
        {
            var hint = settings.HotkeyHint(HotkeyAction.ToggleReplay, "to turn it on");
            Toast.Show("Instant Replay is off", hint.Length == 0 ? "Turn it on from the overlay or the tray menu." : "Press " + hint,
                Sym.Warning, Theme.Orange);
            return;
        }
        var snap = Router.Replay.Snapshot();
        if (snap.Video.Count <= 1)
        {
            Toast.Show("Nothing to save yet", "The replay buffer is still empty.", Sym.Hourglass, Theme.Orange);
            return;
        }
        if (MakeOutputPath(NamePrefix("Replay"), "mp4") is not { } path) return;
        var game = CurrentGame();
        var firstFrame = snap.Video.FirstOrDefault(f => f.IsKey) ?? snap.Video[0];
        var inputs = settings.RecordInputs ? InputRecorder.Shared.Track(Clock.Seconds(firstFrame.Pts), Clock.Seconds(snap.Video[^1].Pts)) : null;
        SavesInFlight++;
        try
        {
            double length = await ClipWriter.WriteAsync(snap, path);
            Tag(path, game, inputs);
            ClipLibrary.RefreshIfShown();
            Toast.Show("Replay saved", $"{Format.Duration(length)} · {Path.GetFileName(path)}", Sym.Check, Theme.Accent, duration: 5,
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
            var hint = settings.HotkeyHint(HotkeyAction.ToggleRecording, "to stop");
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
                Tag(rec.Path, game, rec.Span is { } span ? keys?.Part(span.Start, span.End) : null);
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
        // Mixing the mic in (or not) changes how replay audio is encoded; the buffered audio starts over.
        if (ReplayActive) Router.Replay.SetAudioGroups(ReplayAudioGroups());
        UpdatePause();
        if (IsCapturing && runningSignature != settings.CaptureSignature) Reconcile();
        UpdateInputs();
        PhoneServer.Update();
    }

    string lastCleanupSig = "";
    DispatcherTimer? cleanupTimer;

    /// Checks now, then every hour while Rewind runs.
    public void StartCleanupSchedule()
    {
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
            Router.Replay.Clear();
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
            if (again) RetryReplay();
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
        if (!wasReplaying) return;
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
        if (replayRetries >= RetryDelays.Length) return;
        replayRetry?.Stop();
        var timer = replayRetry = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromSeconds(RetryDelays[replayRetries++]) };
        timer.Tick += (_, _) => { timer.Stop(); if (!ReplayActive) BeginReplay(); };
        timer.Start();
    }

    void FailAll()
    {
        Router.BufferReplay = false;
        Router.Replay.Clear();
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
