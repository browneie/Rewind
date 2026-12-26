using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rewind;

static class DevTools
{
    public static int RenderUi(string dir, string? background = null, string? clips = null)
    {
        Directory.CreateDirectory(dir);
        Settings.UseDefaults();
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int code = 0;
        app.Startup += (_, _) =>
        {
            try
            {
                BitmapSource? game = background == null ? null : new BitmapImage(new Uri(Path.GetFullPath(background)));
                int w = game?.PixelWidth ?? 1600, h = game?.PixelHeight ?? 1000;
                if (clips != null) ClipLibrary.LoadNow(Path.GetFullPath(clips));
                var shots = new (OverlayLayout layout, OverlayAppearance look, SettingsPage? page, bool gallery, string file)[]
                {
                    (OverlayLayout.Panes, OverlayAppearance.Dark, null, false, "overlay.png"),
                    (OverlayLayout.Classic, OverlayAppearance.Dark, null, true, "overlay-classic.png"),
                    (OverlayLayout.Console, OverlayAppearance.Dark, null, false, "overlay-console.png"),
                    (OverlayLayout.Sidebar, OverlayAppearance.Dark, null, false, "overlay-sidebar-dark.png"),
                    (OverlayLayout.Sidebar, OverlayAppearance.Light, null, false, "overlay-sidebar-light.png"),
                    (OverlayLayout.Panes, OverlayAppearance.Dark, SettingsPage.Video, false, "settings-split.png"),
                    (OverlayLayout.Classic, OverlayAppearance.Dark, SettingsPage.Overlay, false, "settings-classic.png"),
                    (OverlayLayout.Console, OverlayAppearance.Dark, SettingsPage.Video, false, "settings-console.png"),
                    (OverlayLayout.Sidebar, OverlayAppearance.Light, SettingsPage.Capture, false, "settings-sidebar-light.png"),
                    (OverlayLayout.Panes, OverlayAppearance.Light, null, false, "overlay-split-light.png"),
                    (OverlayLayout.Classic, OverlayAppearance.Light, null, true, "overlay-classic-light.png"),
                    (OverlayLayout.Console, OverlayAppearance.Light, null, false, "overlay-console-light.png"),
                    (OverlayLayout.Console, OverlayAppearance.Light, SettingsPage.Replay, false, "settings-console-light.png"),
                    (OverlayLayout.Text, OverlayAppearance.Dark, null, false, "overlay-text-menu.png"),
                    (OverlayLayout.Text, OverlayAppearance.Dark, null, true, "overlay-text.png"),
                    (OverlayLayout.Text, OverlayAppearance.Dark, SettingsPage.Video, false, "settings-text.png"),
                };
                foreach (var (layout, look, page, gallery, file) in shots)
                {
                    Settings.Shared.OverlayLayout = layout;
                    Settings.Shared.OverlayAppearance = look;
                    var overlay = new OverlayWindow(() => { }, new Size(w, h), game);
                    if (page is { } pg) overlay.OpenSettings(pg);
                    if (gallery) overlay.OpenGallery();
                    overlay.ShowPreviewState(w, h);
                    var content = (FrameworkElement)overlay.Content;
                    overlay.Content = null;
                    Save(game == null ? OnBackground(content, w, h) : OnImage(content, game), Path.Combine(dir, file));
                }
                Settings.Shared.OverlayLayout = OverlayLayout.Panes;

                var toast = Toast.BuildCard("Replay saved", "2:00 · Replay 2026-11-13 at 21.04.11.mp4", Sym.Check, Theme.Replay, clickable: true);
                Save(OnBackground(toast, 560, 140), Path.Combine(dir, "notification.png"));
                Save(OnBackground(new WhatsNewView(WhatsNew.Pending("2.5.0"), 640, () => { }), 640, 640), Path.Combine(dir, "whats-new.png"));
                Settings.Shared.OverlayLayout = OverlayLayout.Classic;
                var classic = new StackPanel();
                classic.Children.Add(Toast.BuildCard("Replay saved", "2:00 · Replay 2026-11-13 at 21.04.11.mp4", Sym.Check, Theme.Replay, clickable: true));
                classic.Children.Add(Toast.BuildCard("Instant Replay is off", null, Sym.ReplayOff, Theme.Gray, clickable: false));
                classic.Children.Add(Toast.BuildCard("Rewind 2.2.0 is available", "Click to update now · ✕ for later", Sym.Download, Theme.Accent, clickable: true, close: () => { }));
                Save(OnBackground(classic, 560, 400), Path.Combine(dir, "notification-classic.png"));
                Settings.Shared.OverlayLayout = OverlayLayout.Panes;

                // The trimmer's sound chips in each layout's colors and shapes.
                var trims = new StackPanel();
                foreach (var (pal, square, name) in new[]
                {
                    (PanePalette.OverlayDark, false, "Split"), (PanePalette.OverlayDark, true, "Classic"),
                    (PanePalette.Console, true, "Console"), (PanePalette.SidebarLight, true, "Sidebar (light)"),
                })
                {
                    var row = new SaveAsRow(Theme.S(520), pal, () => { }, square);
                    row.ShowSounds(new()
                    {
                        new("Valorant", 2, true, false), new("Discord", 3, true, false), new("Spotify", 4, false, false), new(SoundNames.Mic, 1, true, true),
                    }, hasKeys: true);
                    row.ShowChoices();
                    var title = Theme.Text(name, 9.5, FontWeights.SemiBold, pal.MutedBrush);
                    title.Margin = new Thickness(0, 0, 0, Theme.S(8));
                    trims.Children.Add(new Border
                    {
                        Background = Theme.Brush(pal.Bg), Padding = new Thickness(Theme.S(16)),
                        Child = new StackPanel { Children = { title, row } },
                    });
                }
                Save(trims, Path.Combine(dir, "trimmer-sounds.png"));

                var wheel = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)), CornerRadius = new CornerRadius(8),
                    Child = new ColorWheelPicker(Theme.DefaultAccent, _ => { }),
                };
                System.Windows.Documents.TextElement.SetForeground(wheel, Brushes.White);
                Save(wheel, Path.Combine(dir, "color-wheel.png"));

                var settings = SettingsWindow.CreateForPreview();
                Save(settings, Path.Combine(dir, "settings.png"));

                SaveTrayIcons(Path.Combine(dir, "tray-icons.png"));
            }
            catch (Exception e)
            {
                Log.Error("render-ui", e);
                code = 1;
            }
            app.Shutdown(code);
        };
        app.Run();
        return code;
    }

    public static int ProbeOverlayCursor()
    {
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int code = 1;
        app.Startup += async (_, _) =>
        {
            System.Diagnostics.Process? game = null;
            try
            {
                game = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--fake-game") { UseShellExecute = false })!;
                for (int i = 0; i < 50 && !AppTarget.Windows().Any(w => w.Pid == game.Id); i++) await Task.Delay(100);
                await Task.Delay(1200);
                string State() => $"pointer {(Native.CursorShowing() ? "visible" : "hidden")}, {(Native.CursorClipped() ? "locked to the game window" : "free")}";
                Console.WriteLine("game running:   " + State());
                OverlayController.Show();
                await Task.Delay(600);
                var p0 = Native.CursorPos();
                for (int i = 1; i <= 10; i++) { Native.SetCursorPos(p0.X + i * 8, p0.Y + i * 5); await Task.Delay(30); }
                await Task.Delay(300);
                var overlay = System.Windows.Application.Current.Windows.OfType<OverlayWindow>().FirstOrDefault();
                bool soft = overlay?.SoftwareCursorShown ?? false;
                bool front = overlay != null && Native.GetForegroundWindow() == new WindowInteropHelper(overlay).Handle;
                Console.WriteLine($"overlay open:   {State()}, Rewind's own pointer {(soft ? "drawn" : "not needed")}, overlay {(front ? "has focus" : "does NOT have focus")}");
                bool usable = (Native.CursorShowing() || soft) && !Native.CursorClipped();
                Console.WriteLine(usable ? "PASS: a pointer is visible and can move over the overlay" : "FAIL: no usable pointer over the overlay");
                code = usable ? 0 : 1;
                OverlayController.Hide();
                await Task.Delay(400);
            }
            catch (Exception e) { Console.WriteLine("FAIL: " + e.Message); }
            finally
            {
                try { game?.Kill(); } catch { }
                Native.ClipCursor(IntPtr.Zero);
                app.Shutdown(code);
            }
        };
        app.Run();
        return code;
    }

    public static int FakeGame()
    {
        var app = new System.Windows.Application();
        app.Startup += (_, _) =>
        {
            var w = new Window
            {
                Title = "Rewind cursor test", Width = 800, Height = 600, Left = 0, Top = 0, WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, Background = new SolidColorBrush(Color.FromRgb(40, 70, 40)),
                Content = new TextBlock { Text = "Rewind cursor test (closes by itself)", Foreground = Brushes.White, FontSize = 28, Margin = new Thickness(40) },
            };
            w.SourceInitialized += (_, _) =>
            {
                var src = HwndSource.FromHwnd(new WindowInteropHelper(w).Handle);
                src.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
                {
                    if (msg == 0x0020 /* WM_SETCURSOR */) { Native.SetCursor(IntPtr.Zero); handled = true; return new IntPtr(1); }
                    return IntPtr.Zero;
                });
            };
            w.Loaded += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(w).Handle;
                Native.ForceForeground(hwnd);
                while (Native.ShowCursor(false) >= 0) { }
                var r = Native.VisibleBounds(hwnd);
                Native.SetCursorPos((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                IntPtr rect = System.Runtime.InteropServices.Marshal.AllocHGlobal(16);
                System.Runtime.InteropServices.Marshal.StructureToPtr(r, rect, false);
                Native.ClipCursor(rect);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(rect);
            };
            w.Show();
        };
        return app.Run();
    }

    public static int ProbeCapture()
    {
        MF.Startup();
        Probe(configure: false, where: "main thread");
        Task.Run(() => Probe(configure: true, where: "thread pool")).Wait();
        return 0;
    }

    /// Plays a clip muted, without a window, through the overlay's player, then seeks and steps a frame.
    public static int ProbePlayer(string path)
    {
        MF.Startup();
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int code = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                var full = Path.GetFullPath(path);
                var info = ClipLibrary.Probe(new ClipItem(full, DateTime.Now));
                double leadIn = info.LeadIn;
                using var p = new ClipPlayer(full, 640, 360, leadIn, info.Duration, muted: true);
                var opened = new TaskCompletionSource<string?>();
                p.Opened += () => opened.TrySetResult(null);
                p.Failed += m => opened.TrySetResult(m);
                var pump = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
                var shown = new List<double>();
                pump.Tick += (_, _) => { if (p.Update()) shown.Add(p.ShownPts / 1e7); };
                pump.Start();
                if (await Task.WhenAny(opened.Task, Task.Delay(5000)) != opened.Task || opened.Task.Result is { } error)
                {
                    Console.WriteLine($"{Path.GetFileName(path)}: FAIL {(opened.Task.IsCompleted ? opened.Task.Result : "never opened")}");
                    return;
                }
                p.Play();
                await Task.Delay(1500);
                int frames = p.FramesShown; double playedTo = p.Position;
                if (Environment.GetEnvironmentVariable("REWIND_SELFTEST_DEBUG") == "1")
                    Console.WriteLine("  shown at: " + string.Join(" ", shown.Select(t => t.ToString("F3"))));
                p.Pause();
                p.Position = 1.0;
                await Task.Delay(400);
                double seeked = p.Position; int before = p.FramesShown;
                p.Step(1, 60);
                await Task.Delay(300);
                string Pixel()
                {
                    var px = new byte[4];
                    p.Frame!.CopyPixels(new Int32Rect(p.Frame.PixelWidth / 2, p.Frame.PixelHeight / 2, 1, 1), px, 4, 0);
                    return $"#{px[2]:X2}{px[1]:X2}{px[0]:X2}";
                }
                Console.WriteLine($"{Path.GetFileName(path)}: {p.Frame!.PixelWidth}x{p.Frame.PixelHeight}, {p.Duration:F2}s from {leadIn:F2}s into the file; 1.5 s of play showed {frames} frames " +
                                  $"and reached {playedTo:F2}s; seek to 1.00 -> {seeked:F3}s; step -> {p.Position:F3}s (+{p.FramesShown - before} frame); centre {Pixel()}");
                code = 0;
            }
            catch (Exception e) { Console.WriteLine($"{Path.GetFileName(path)}: FAIL {e.Message}"); }
            finally { app.Shutdown(code); }
        };
        app.Run();
        return code;
    }

    /// Listens to system audio for two seconds (plays nothing) and reports how it's captured and how loud it was.
    public static int ProbeAudio()
    {
        int chunks = 0; long frames = 0; float peak = 0;
        try
        {
            using var a = AudioCapture.Start(AudioCapture.Source.SystemLoopback, 0, c =>
            {
                chunks++; frames += c.Frames;
                foreach (var v in c.Samples) peak = Math.Max(peak, Math.Abs(v));
            });
            Thread.Sleep(2000);
            Console.WriteLine($"system audio ({(a.ExcludesRewind ? "every app except Rewind" : "whole output device")}): " +
                              $"{chunks} chunks, {frames / (double)Audio.Rate:F2} s of sound in 2 s, peak {peak:F3}");
        }
        catch (Exception e) { Console.WriteLine($"system audio: FAIL {e.Message}"); return 1; }
        return 0;
    }

    static void Probe(bool configure, string where)
    {
        {
            using var gpu = Gpu.Create();
            var d = Displays.Find("")!;
            var item = Gpu.ItemForMonitor(d.Handle);
            int frames = 0;
            using var pool = Windows.Graphics.Capture.Direct3D11CaptureFramePool.CreateFreeThreaded(gpu.WinRTDevice,
                Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            pool.FrameArrived += (p, _) => { using var f = p.TryGetNextFrame(); if (f != null) Interlocked.Increment(ref frames); };
            using var session = pool.CreateCaptureSession(item);
            string notes = "";
            if (configure)
            {
                try { session.IsCursorCaptureEnabled = true; } catch (Exception e) { notes += " cursor:" + e.Message; }
                try { session.IsBorderRequired = false; } catch (Exception e) { notes += " border:" + e.Message; }
                try { session.IncludeSecondaryWindows = true; } catch (Exception e) { notes += " secondary:" + e.Message; }
            }
            session.StartCapture();
            Thread.Sleep(2000);
            Console.WriteLine($"{where}, {(configure ? "with" : "without")} session settings: {item.Size.Width}x{item.Size.Height} on {gpu.AdapterName}, {frames} frames in 2 s{notes}");
        }
    }

    static void SaveTrayIcons(string path)
    {
        var states = Enum.GetValues<Tray.State>();
        using var strip = new System.Drawing.Bitmap(states.Length * 2 * 56 + 8, 2 * 56 + 8);
        using (var g = System.Drawing.Graphics.FromImage(strip))
        {
            for (int row = 0; row < 2; row++)
            {
                bool light = row == 1;
                using var bg = new System.Drawing.SolidBrush(light ? System.Drawing.Color.FromArgb(238, 238, 238) : System.Drawing.Color.FromArgb(32, 32, 32));
                g.FillRectangle(bg, 0, row * 56, strip.Width, 56 + 8);
                int x = 8;
                foreach (var st in states)
                    foreach (var px in new[] { 16, 32 })
                    {
                        using var ic = Tray.Draw(st, light, px);
                        g.DrawIcon(ic, x + (48 - px) / 2, row * 56 + 8 + (48 - px) / 2);
                        x += 56;
                    }
            }
        }
        strip.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    static FrameworkElement OnImage(FrameworkElement content, BitmapSource image)
    {
        var grid = new Grid
        {
            Width = image.PixelWidth, Height = image.PixelHeight,
            Background = new ImageBrush(image) { Stretch = Stretch.Fill },
        };
        grid.Children.Add(content);
        return grid;
    }

    static FrameworkElement OnBackground(FrameworkElement content, double w, double h)
    {
        var bg = new LinearGradientBrush(Color.FromRgb(70, 92, 60), Color.FromRgb(38, 42, 70), 35);
        var grid = new Grid { Width = w, Height = h, Background = bg };
        for (int i = 0; i < 14; i++)
            grid.Children.Add(new Border
            {
                Width = 60 + i * 23 % 140, Height = 40 + i * 37 % 120, Background = new SolidColorBrush(Color.FromArgb(70, (byte)(120 + i * 9), (byte)(150 - i * 5), 90)),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(i * 113 % w, i * 71 % h, 0, 0),
            });
        grid.Children.Add(content);
        return grid;
    }

    public static void Save(FrameworkElement e, string path)
    {
        e.Measure(new Size(double.IsNaN(e.Width) ? double.PositiveInfinity : e.Width, double.IsNaN(e.Height) ? double.PositiveInfinity : e.Height));
        e.Arrange(new Rect(e.DesiredSize));
        e.UpdateLayout();
        int w = (int)Math.Ceiling(e.ActualWidth), h = (int)Math.Ceiling(e.ActualHeight);
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(e);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
