namespace Rewind;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // --addon <run.dll> …: an add-on, in a process of its own.
        if (args.Length > 1 && args[0] == "--addon") return AddonProgram.Host(Path.GetFullPath(args[1]), args[2..]);
        int inspect = Array.IndexOf(args, "--inspect");
        if (inspect >= 0 && args.Length > inspect + 1)
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            return SelfTest.InspectFile(args[inspect + 1]);
        }
        // --convert <clip> <h264|hevc|av1> <quality 0-100>: Trim's Save as, from the command line, with timings.
        int cv = Array.IndexOf(args, "--convert");
        if (cv >= 0 && args.Length > cv + 3)
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            MF.Startup();
            var src = Path.GetFullPath(args[cv + 1]);
            var format = Enum.Parse<ExportFormat>(args[cv + 2], ignoreCase: true);
            int q = int.Parse(args[cv + 3]);
            double length = Mp4Reader.Open(src).Video?.PresentedDuration ?? 0;
            var dest = ClipConverter.OutputPath(src, format, whole: true);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Environment.SetEnvironmentVariable("REWIND_CONVERT_DEBUG", "1");
            try { ClipConverter.Convert(src, 0, length, format, q, dest, _ => { }); }
            catch (Exception e) { Console.WriteLine($"FAIL: {e}"); return 1; }
            Console.WriteLine($"{Path.GetFileName(dest)}: {new FileInfo(dest).Length / 1024} KB (was {new FileInfo(src).Length / 1024} KB), {length:F2}s of video in {sw.ElapsedMilliseconds} ms");
            return 0;
        }

        int basic = Array.IndexOf(args, "--selftest-basic");
        if (basic >= 0)
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            try { return SelfTest.RunBasic(args.Length > basic + 1 ? Path.GetFullPath(args[basic + 1]) : Path.Combine(Path.GetTempPath(), "rewind-selftest")); }
            catch (Exception e) { Console.WriteLine($"FAIL: {e}"); return 1; }
        }
        int i = Array.IndexOf(args, "--selftest");
        if (i >= 0)
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            var dir = args.Length > i + 1 ? args[i + 1] : Path.Combine(Path.GetTempPath(), "rewind-selftest");
            try { return SelfTest.Run(Path.GetFullPath(dir)); }
            catch (Exception e) { Console.WriteLine($"FAIL: {e}"); return 1; }
        }
        if (args.Contains("--bench-load")) return Bench.LoadWindow();
        if (args.Contains("--quality-test"))
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            try { return QualityTest.Run(args); }
            catch (Exception e) { Console.WriteLine($"FAIL: {e}"); return 1; }
        }
        if (args.Contains("--fake-game")) return DevTools.FakeGame();
        if (args.Contains("--probe-overlay-cursor"))
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            return DevTools.ProbeOverlayCursor();
        }
        if (args.Contains("--bench"))
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            try { return Bench.Run(args); }
            catch (Exception e) { Console.WriteLine($"FAIL: {e}"); return 1; }
        }
        if (args.Contains("--probe-capture"))
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            try { return DevTools.ProbeCapture(); }
            catch (Exception e) { Console.WriteLine($"FAIL: {e}"); return 1; }
        }
        int pp = Array.IndexOf(args, "--probe-player");
        if (pp >= 0 && args.Length > pp + 1)
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            return DevTools.ProbePlayer(args[pp + 1]);
        }
        if (args.Contains("--probe-audio"))
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            return DevTools.ProbeAudio();
        }
        int r = Array.IndexOf(args, "--render-ui");
        if (r >= 0)
        {
            var dir = args.Length > r + 1 ? args[r + 1] : Path.Combine(Path.GetTempPath(), "rewind-ui");
            int b = Array.IndexOf(args, "--background");
            int k = Array.IndexOf(args, "--clips");
            return DevTools.RenderUi(Path.GetFullPath(dir), b >= 0 && args.Length > b + 1 ? args[b + 1] : null,
                                     k >= 0 && args.Length > k + 1 ? args[k + 1] : null);
        }

        var action = RemoteAction.ShowSettings;
        int a = Array.IndexOf(args, "--action");
        if (a >= 0 && args.Length > a + 1 && !RemoteActions.Names.TryGetValue(args[a + 1], out action))
        {
            if (!Console.IsOutputRedirected) Native.AttachConsole(-1);
            Console.WriteLine($"Unknown action. Use one of: {string.Join(", ", RemoteActions.Names.Keys)}");
            return 2;
        }

        using var single = new Mutex(true, @"Local\Rewind-ScreenRecorder", out bool first);
        if (!first)
        {
            for (int tries = 0; tries < 20 && !App.SignalRunningInstance(action); tries++) Thread.Sleep(250);
            return 0;
        }
        if (a >= 0) return 0;
        return App.Run(args);
    }
}
