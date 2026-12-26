using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using DxgiFormat = Vortice.DXGI.Format;

namespace Rewind;

/// Game capture (Settings → Add-ons, off by default), through OBS Studio's game capture hook, the way OBS's own
/// Game Capture source drives it. Rewind runs OBS's injector to load graphics-hook64.dll (or 32) from the OBS
/// install into the game, hands it the Present offsets OBS's get-graphics-offsets helper finds, and copies the
/// texture the hook shares. OBS's hook copies Direct3D 9/10/11/12, OpenGL and Vulkan games.
///
/// OBS's hook and the protocol it speaks are GPL-2.0 (OBS Studio, github.com/obsproject/obs-studio). This copy of
/// Rewind is for local use; one that's shared with anyone has to follow the GPL for this file.
sealed class ObsGameCapture : IDisposable
{
    // hook_info in OBS's shared/obs-hook-config/graphics-hook-info.h (pack 8, 648 bytes).
    const int OffType = 8, OffWindow = 12, OffFormat = 16, OffCx = 20, OffCy = 24, OffMapId = 40, OffFlip = 48,
              OffFrameInterval = 56, OffForceShmem = 65, OffCaptureOverlay = 66, OffAllowSrgbAlias = 67, OffOffsets = 68,
              HookInfoSize = 648;
    const uint CaptureTypeTexture = 1;

    readonly Gpu gpu;
    readonly uint pid;
    readonly Mutex keepalive;
    readonly MemoryMappedFile infoMap;
    readonly MemoryMappedViewAccessor info;
    readonly EventWaitHandle ready, exit, stop;
    ID3D11Texture2D? shared, staging;
    Redraw? redraw;

    /// Rewind's own copy of the newest frame (on Rewind's device), for the encoder and screenshots.
    public ID3D11Texture2D? Own { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool GameGone => exit.WaitOne(0);

    ObsGameCapture(Gpu gpu, uint pid, Mutex keepalive, MemoryMappedFile map, EventWaitHandle ready, EventWaitHandle exit, EventWaitHandle stop)
    {
        this.gpu = gpu;
        this.pid = pid;
        this.keepalive = keepalive;
        infoMap = map;
        info = map.CreateViewAccessor(0, HookInfoSize);
        this.ready = ready;
        this.exit = exit;
        this.stop = stop;
    }

    // MARK: OBS's files

    /// OBS's win-capture folder with the hook, its injectors and the offsets helpers, or null without OBS.
    public static string? ObsDir
    {
        get
        {
            foreach (var root in ObsRoots())
            {
                var dir = Path.Combine(root, "data", "obs-plugins", "win-capture");
                if (new[] { "graphics-hook64.dll", "inject-helper64.exe", "get-graphics-offsets64.exe" }.All(f => File.Exists(Path.Combine(dir, f))))
                    return dir;
            }
            return null;
        }
    }

    /// Where OBS can be: the usual folder, the one its installer noted, or Steam's.
    static IEnumerable<string> ObsRoots()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "obs-studio");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "obs-studio");
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            foreach (var (path, value) in new[] { (@"SOFTWARE\OBS Studio", ""), (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 1905180", "InstallLocation") })
            {
                using var key = root.OpenSubKey(path);
                if (key?.GetValue(value) is string { Length: > 0 } dir) yield return dir;
            }
        }
    }

    /// OBS is installed and this is x64 Rewind (ARM64 Rewind can't hook x64 or x86 games).
    public static bool Available => RuntimeInformation.ProcessArchitecture == Architecture.X64 && ObsDir != null;

    /// Installs OBS Studio with Windows' own package manager, in a window that shows how far it is. The user has said yes.
    public static async Task Install()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("winget",
                "install --id OBSProject.OBSStudio --exact --source winget --accept-package-agreements --accept-source-agreements") { UseShellExecute = true })!;
            await p.WaitForExitAsync();
            Log.Info($"winget ended with 0x{p.ExitCode:X8}");
        }
        catch (System.ComponentModel.Win32Exception) { throw new RewindException("This PC doesn't have winget. Get OBS Studio from obsproject.com instead."); }
        if (!Available) throw new RewindException("OBS Studio wasn't installed. You can also get it from obsproject.com.");
    }

    // MARK: Starting

    /// Hooks the game (or reuses OBS's hook if it's already in there) and waits for its first shared frame.
    /// Takes a few seconds; null with the reason when it can't.
    public static ObsGameCapture? TryStart(Gpu gpu, uint pid, IntPtr window, int fps, out string why)
    {
        why = "";
        if (Blocked(pid) is { } blocked) { why = blocked; return null; }
        var dir = ObsDir;
        if (dir == null) { why = "OBS Studio isn't installed."; return null; }
        bool is32;
        try { is32 = Is32Bit(pid); }
        catch (Exception e) { why = "Rewind can't open it (" + e.Message + ")."; return null; }
        string bits = is32 ? "32" : "64";

        // The hook stops capturing when this mutex is gone, i.e. when Rewind is.
        var keepalive = new Mutex(false, $"CaptureHook_KeepAlive{pid}");
        try
        {
            var offsets = GraphicsOffsets(Path.Combine(dir, $"get-graphics-offsets{bits}.exe"));
            if (offsets == null) { why = "OBS's offsets helper didn't work."; keepalive.Dispose(); return null; }
            // A hook that's already in the game (from Rewind or OBS earlier) is told to start over instead.
            bool existing = TryOpenEvent($"CaptureHook_Restart{pid}") is { } restart && Signal(restart);
            if (!existing && Inject(dir, bits, pid, window) is { } failed) { why = failed; keepalive.Dispose(); return null; }
            var c = Connect(gpu, pid, keepalive, offsets, fps, out why);
            if (c == null) keepalive.Dispose();
            return c;
        }
        catch (Exception e)
        {
            Log.Error("game capture", e);
            keepalive.Dispose();
            why = e.Message;
            return null;
        }
    }

    static bool Signal(EventWaitHandle e) { using (e) e.Set(); return true; }

    static EventWaitHandle? TryOpenEvent(string name) =>
        EventWaitHandle.TryOpenExisting(name, out var e) ? e : null;

    /// Opens what the hook made in the game, gives it the offsets and waits for its first frame.
    static ObsGameCapture? Connect(Gpu gpu, uint pid, Mutex keepalive, uint[] offsets, int fps, out string why)
    {
        why = "";
        MemoryMappedFile? map = null;
        EventWaitHandle? init = null, ready = null, exit = null, stop = null;
        var sw = Stopwatch.StartNew();
        // The hook makes these a moment after it loads.
        while (sw.Elapsed.TotalSeconds < 8)
        {
            try { map ??= MemoryMappedFile.OpenExisting($"CaptureHook_HookInfo{pid}", MemoryMappedFileRights.ReadWrite); } catch { }
            init ??= TryOpenEvent($"CaptureHook_Initialize{pid}");
            ready ??= TryOpenEvent($"CaptureHook_HookReady{pid}");
            exit ??= TryOpenEvent($"CaptureHook_Exit{pid}");
            stop ??= TryOpenEvent($"CaptureHook_Stop{pid}");
            if (map != null && init != null && ready != null && exit != null && stop != null) break;
            Thread.Sleep(50);
        }
        if (map == null || init == null || ready == null || exit == null || stop == null)
        {
            map?.Dispose(); init?.Dispose(); ready?.Dispose(); exit?.Dispose(); stop?.Dispose();
            why = "OBS's hook didn't start in the game (it may block it).";
            return null;
        }

        var c = new ObsGameCapture(gpu, pid, keepalive, map, ready, exit, stop);
        // Like OBS's Game Capture with "Limit capture framerate" on: the hook copies at most Rewind's frame rate
        // (nanoseconds between copies). Copying every frame of a game running far above it costs the game a lot.
        c.info.Write(OffFrameInterval, (ulong)(1_000_000_000L / Math.Max(fps, 1)));
        // Shared textures, no overlays, sRGB as plain, as OBS sets them.
        c.info.Write(OffForceShmem, (byte)0);
        c.info.Write(OffCaptureOverlay, (byte)0);
        c.info.Write(OffAllowSrgbAlias, (byte)1);
        for (int i = 0; i < offsets.Length; i++) c.info.Write(OffOffsets + i * 4, offsets[i]);
        init.Set();
        init.Dispose();

        sw.Restart();
        while (!ready.WaitOne(100))
        {
            if (c.GameGone || sw.Elapsed.TotalSeconds > 10)
            {
                why = c.GameGone ? "The game closed." : "OBS's hook didn't send a frame (the game may not have drawn one yet).";
                c.Dispose();
                return null;
            }
        }
        if (!c.OpenTexture(out why)) { c.Dispose(); return null; }
        return c;
    }

    /// After a "ready" from the hook: the frame's size and the texture it's shared through.
    bool OpenTexture(out string why)
    {
        why = "";
        ReleaseTextures();
        if (info.ReadUInt32(OffType) != CaptureTypeTexture)
        {
            why = "OBS's hook can only copy this game through memory, which Rewind doesn't support yet.";
            return false;
        }
        uint window = info.ReadUInt32(OffWindow), mapId = info.ReadUInt32(OffMapId);
        uint handle;
        try
        {
            using var texMap = MemoryMappedFile.OpenExisting($"CaptureHook_Texture_{window}_{mapId}", MemoryMappedFileRights.Read);
            using var v = texMap.CreateViewAccessor(0, 4, MemoryMappedFileAccess.Read);
            handle = v.ReadUInt32(0);
        }
        catch (Exception e) { why = "Rewind couldn't find OBS's shared frame (" + e.Message + ")."; return false; }

        try { shared = gpu.Device.OpenSharedResource<ID3D11Texture2D>((IntPtr)handle); }
        catch (Exception e)
        {
            why = "Rewind can't open the game's frames. The game may be running on a different graphics card than Rewind. " + e.Message;
            return false;
        }
        var d = shared.Description;
        var format = Plain(d.Format);
        var colors = Colors.Normal;
        if (HdrOn && Wide(d.Format) is var wide && wide != DxgiFormat.Unknown)
        {
            // A 10-bit game is only HDR on a screen that is; a float one always is.
            colors = wide == DxgiFormat.R16G16B16A16_Float ? Colors.Linear : ScreenIsHdr((IntPtr)window) ? Colors.Pq : Colors.Normal;
            format = wide;
        }
        if (format == DxgiFormat.Unknown)
        {
            why = $"The game draws in a format Rewind can't record yet (DXGI format {(int)d.Format}, probably HDR).";
            return false;
        }
        Width = (int)d.Width;
        Height = (int)d.Height;
        // OpenGL frames come bottom row first.
        bool flip = info.ReadByte(OffFlip) != 0;
        var desc = new Texture2DDescription
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        };
        redraw?.Dispose();
        redraw = null;
        if (flip || Wide(d.Format) != DxgiFormat.Unknown)
        {
            staging = gpu.Device.CreateTexture2D(desc);
            redraw = new Redraw(gpu.Device, gpu.Context, colors, flip);
            if (Wide(d.Format) != DxgiFormat.Unknown) desc.Format = DxgiFormat.B8G8R8A8_UNorm;
        }
        Own = gpu.Device.CreateTexture2D(desc);
        Log.Info($"game capture: OBS's hook shares {Width}×{Height} {d.Format}{(colors == Colors.Normal ? "" : ", HDR")}{(flip ? ", upside down" : "")}");
        return true;
    }

    // MARK: Frames

    /// Copies the game's current frame into `Own` (on Rewind's device); null when there's none. OBS's hook copies
    /// each frame the game draws into the shared texture; like OBS, Rewind just reads it at its own frame rate.
    /// Call on the thread that uses Rewind's device context.
    public ID3D11Texture2D? Copy()
    {
        // The hook starts over (and signals ready again) when the game's size or device changes.
        if (ready.WaitOne(0) && !OpenTexture(out var why)) throw new RewindException(why);
        if (shared == null || Own == null) return null;
        if (redraw != null)
        {
            gpu.Context.CopyResource(staging!, shared);
            redraw.Draw(staging!, Own);
        }
        else gpu.Context.CopyResource(Own, shared);
        return Own;
    }

    // The 8-bit formats Rewind's video processor reads. sRGB and typeless frames are copied into the plain format.
    static DxgiFormat Plain(DxgiFormat f) => f switch
    {
        DxgiFormat.B8G8R8A8_UNorm or DxgiFormat.B8G8R8A8_UNorm_SRgb or DxgiFormat.B8G8R8A8_Typeless
            or DxgiFormat.B8G8R8X8_UNorm or DxgiFormat.B8G8R8X8_UNorm_SRgb or DxgiFormat.B8G8R8X8_Typeless => DxgiFormat.B8G8R8A8_UNorm,
        DxgiFormat.R8G8B8A8_UNorm or DxgiFormat.R8G8B8A8_UNorm_SRgb or DxgiFormat.R8G8B8A8_Typeless => DxgiFormat.R8G8B8A8_UNorm,
        _ => DxgiFormat.Unknown,
    };

    // shortcut: nobody has seen this on an HDR screen yet, so it's off unless REWIND_HDR=1 is set, and HDR games fall back
    // to capturing the screen as before. Remove the switch once a clip of an HDR game looks right.
    static readonly bool HdrOn = Environment.GetEnvironmentVariable("REWIND_HDR") == "1";

    /// What HDR games draw in: 10 bits, or floats.
    static DxgiFormat Wide(DxgiFormat f) => f switch
    {
        DxgiFormat.R10G10B10A2_UNorm or DxgiFormat.R10G10B10A2_Typeless => DxgiFormat.R10G10B10A2_UNorm,
        DxgiFormat.R16G16B16A16_Float or DxgiFormat.R16G16B16A16_Typeless => DxgiFormat.R16G16B16A16_Float,
        _ => DxgiFormat.Unknown,
    };

    bool ScreenIsHdr(IntPtr window)
    {
        var monitor = Native.MonitorFromWindow(window, Native.MONITOR_DEFAULTTONEAREST);
        using var dxgi = gpu.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        for (uint i = 0; adapter.EnumOutputs(i, out var o).Success; i++)
            using (o)
            {
                if (o.Description.Monitor != monitor) continue;
                using var o6 = o.QueryInterfaceOrNull<IDXGIOutput6>();
                return o6 != null && o6.Description1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
            }
        return true; // on another graphics card's screen: a 10-bit game is most likely HDR
    }

    void ReleaseTextures()
    {
        shared?.Dispose(); shared = null;
        staging?.Dispose(); staging = null;
        Own?.Dispose(); Own = null;
    }

    public void Dispose()
    {
        // The hook stays in the game (like with OBS) but stops copying.
        try { stop.Set(); } catch { }
        ReleaseTextures();
        redraw?.Dispose();
        info.Dispose();
        infoMap.Dispose();
        ready.Dispose();
        exit.Dispose();
        stop.Dispose();
        keepalive.Dispose();
    }

    /// How a game's frames say their colours: as usual, or HDR as light (1 is 80 nits) or in HDR10's curve (PQ, Rec. 2020).
    internal enum Colors { Normal, Linear, Pq }

    /// Draws a texture into another of the same size, turned the right way up and with HDR brought down to normal colour.
    internal sealed class Redraw : IDisposable
    {
        const string Shader = """
            Texture2D tex : register(t0);
            SamplerState smp : register(s0);
            struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
            V vs(uint id : SV_VertexID)
            {
                V o;
                float2 corner = float2(id & 1, id >> 1);
                o.pos = float4(corner.x * 2 - 1, 1 - corner.y * 2, 0, 1);
                o.uv = float2(corner.x, FLIP ? 1 - corner.y : corner.y);
                return o;
            }
            // Light, with 1 as white, to a normal picture. Up to 0.8 it's exact; brighter is squeezed into what's left, all
            // three colours alike, so highlights keep their hue instead of turning white.
            float4 shown(float3 c)
            {
                c = max(c, 0);
                float m = max(c.r, max(c.g, c.b)), over = m - 0.8;
                if (over > 0) c *= (0.8 + 0.2 * over / (over + 0.2)) / m;
                c = c <= 0.0031308 ? c * 12.92 : 1.055 * pow(max(c, 0.0031308), 1 / 2.4) - 0.055;
                return float4(c, 1);
            }
            float4 psNormal(V i) : SV_Target { return float4(tex.Sample(smp, i.uv).rgb, 1); }
            float4 psLinear(V i) : SV_Target { return shown(tex.Sample(smp, i.uv).rgb * 80 / WHITE); }
            float4 psPq(V i) : SV_Target
            {
                float3 p = pow(saturate(tex.Sample(smp, i.uv).rgb), 1 / 78.84375);
                float3 light = pow(max(p - 0.8359375, 0) / (18.8515625 - 18.6875 * p), 1 / 0.1593017578125) * 10000 / WHITE;
                return shown(float3(dot(light, float3(1.6605, -0.5876, -0.0728)), dot(light, float3(-0.1246, 1.1329, -0.0083)),
                                    dot(light, float3(-0.0182, -0.1006, 1.1187))));
            }
            """;
        /// How bright white is in an HDR game, in nits.
        // shortcut: the usual 203 (ITU-R BT.2408). Read Windows' "SDR content brightness" if clips come out dark or bright.
        internal const int White = 203;

        readonly ID3D11Device device;
        readonly ID3D11DeviceContext context;
        readonly ID3D11Multithread lockDevice;
        readonly ID3D11VertexShader vs;
        readonly ID3D11PixelShader ps;
        readonly ID3D11SamplerState sampler;
        readonly ID3D11RasterizerState raster;

        public Redraw(ID3D11Device d, ID3D11DeviceContext c, Colors colors, bool flip)
        {
            device = d;
            context = c;
            var shader = Shader.Replace("FLIP", flip ? "true" : "false").Replace("WHITE", White + ".0");
            lockDevice = c.QueryInterface<ID3D11Multithread>();
            vs = d.CreateVertexShader(PointerPainter.Compile(shader, "vs", "vs_4_0"));
            ps = d.CreatePixelShader(PointerPainter.Compile(shader, "ps" + colors, "ps_4_0"));
            sampler = d.CreateSamplerState(new SamplerDescription(Filter.MinMagMipPoint, TextureAddressMode.Clamp, 0, 1, ComparisonFunction.Never, 0, float.MaxValue));
            raster = d.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid));
        }

        public void Draw(ID3D11Texture2D source, ID3D11Texture2D target)
        {
            var c = context;
            var desc = target.Description;
            using var view = device.CreateShaderResourceView(source);
            using var rtv = device.CreateRenderTargetView(target);
            // The encoder shares this device; keep its calls from landing between these.
            lockDevice.Enter();
            try
            {
                c.OMSetRenderTargets(rtv);
                c.RSSetViewport(new Viewport(0, 0, desc.Width, desc.Height));
                c.RSSetState(raster);
                c.IASetInputLayout(null);
                c.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
                c.VSSetShader(vs);
                c.PSSetShader(ps);
                c.PSSetSampler(0, sampler);
                c.PSSetShaderResource(0, view);
                c.OMSetBlendState(null);
                c.Draw(4, 0);
                c.PSSetShaderResource(0, null!);
                c.UnsetRenderTargets();
            }
            finally { lockDevice.Leave(); }
        }

        public void Dispose()
        {
            raster.Dispose(); sampler.Dispose(); ps.Dispose(); vs.Dispose(); lockDevice.Dispose();
        }
    }

    // MARK: OBS's helpers

    /// The Present offsets OBS's hook needs, in graphics_offsets order (19 values), from get-graphics-offsets.
    static uint[]? GraphicsOffsets(string helper)
    {
        string text;
        try
        {
            var psi = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                                                      WorkingDirectory = Path.GetDirectoryName(helper)! };
            using var p = Process.Start(psi)!;
            text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
        }
        catch (Exception e) { Log.Error("game capture: offsets helper", e); return null; }

        var values = new Dictionary<string, uint>();
        string section = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1]; continue; }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var v = line[(eq + 1)..].Trim();
            // OBS prints them as hex (0x84c0).
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? uint.TryParse(v[2..], System.Globalization.NumberStyles.HexNumber, null, out var n) : uint.TryParse(v, out n))
                values[section + "." + line[..eq].Trim()] = n;
        }
        uint Get(string k) => values.GetValueOrDefault(k);
        var offsets = new uint[]
        {
            Get("d3d8.present"),
            Get("d3d9.present"), Get("d3d9.present_ex"), Get("d3d9.present_swap"), Get("d3d9.d3d9_clsoff"), Get("d3d9.is_d3d9ex_clsoff"),
            Get("dxgi.present"), Get("dxgi.resize"), Get("dxgi.present1"),
            Get("ddraw.surface_create"), Get("ddraw.surface_restore"), Get("ddraw.surface_release"), Get("ddraw.surface_unlock"),
            Get("ddraw.surface_blt"), Get("ddraw.surface_flip"), Get("ddraw.surface_set_palette"), Get("ddraw.palette_set_entries"),
            Get("dxgi.release"),
            Get("d3d12.execute_command_lists"),
        };
        Log.Info($"game capture: offsets dxgi.present=0x{Get("dxgi.present"):x} d3d9.present=0x{Get("d3d9.present"):x}");
        return offsets;
    }

    /// Runs OBS's injector for the game's bitness: first directly (a thread in the game), then, if the game doesn't
    /// allow that, OBS's "anti-cheat compatibility" way (a Windows message hook on the game's window thread).
    /// Null when the hook got in, or why it didn't.
    static string? Inject(string dir, string bits, uint pid, IntPtr window)
    {
        var helper = Path.Combine(dir, $"inject-helper{bits}.exe");
        var dll = Path.Combine(dir, $"graphics-hook{bits}.dll");
        int Run(bool viaWindow, uint id)
        {
            var psi = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir };
            psi.ArgumentList.Add(dll);
            psi.ArgumentList.Add(viaWindow ? "1" : "0");
            psi.ArgumentList.Add(id.ToString());
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(20_000)) { try { p.Kill(); } catch { } return -1; }
            return p.ExitCode;
        }
        try
        {
            int direct = Run(false, pid);
            Log.Info($"game capture: OBS's inject-helper{bits} (direct) exited with {direct}");
            if (direct == 0) return null;
            uint thread = window != IntPtr.Zero ? GetWindowThreadProcessId(window, out _) : 0;
            if (thread == 0) return $"OBS's injector couldn't load the hook into the game (code {direct}).";
            int viaWindow = Run(true, thread);
            Log.Info($"game capture: OBS's inject-helper{bits} (window hook) exited with {viaWindow}");
            return viaWindow == 0 ? null : $"OBS's injector couldn't load the hook into the game (codes {direct} and {viaWindow}).";
        }
        catch (Exception e) { return "Rewind couldn't start OBS's injector (" + e.Message + "). Antivirus may have blocked it."; }
    }

    // MARK: Anti-cheat

    /// Games whose kernel anti-cheat would see a DLL inside them and may ban for it. Rewind never hooks these.
    static readonly string[] ProtectedGames =
    {
        "valorant-win64-shipping.exe", "valorant.exe",               // Riot Vanguard
        "league of legends.exe", "leagueoflegends.exe",               // Riot Vanguard
        "robloxplayerbeta.exe", "windows10universal.exe",             // Roblox (Hyperion)
        "cs2.exe", "csgo.exe", "dota2.exe", "deadlock.exe",           // Valve Anti-Cheat
        "fortniteclient-win64-shipping.exe",                          // Easy Anti-Cheat
        "r5apex.exe", "r5apex_dx12.exe",                              // Apex Legends (Easy Anti-Cheat)
        "tslgame.exe", "rainbowsix.exe", "rainbowsix_be.exe",         // BattlEye
        "destiny2.exe", "escapefromtarkov.exe", "dayz_x64.exe",       // BattlEye
        "gta5.exe", "gta5_enhanced.exe",                              // BattlEye
        "cod.exe", "modernwarfare.exe", "blackops6.exe",              // Call of Duty (Ricochet)
        "overwatch.exe", "marvel-win64-shipping.exe",                 // Overwatch, Marvel Rivals
        "rocketleague.exe", "deadbydaylight-win64-shipping.exe",      // Easy Anti-Cheat
        "eldenring.exe", "nightreign.exe",                            // Easy Anti-Cheat
        "thefinals.exe", "naraka.exe", "pubg.exe",
    };

    /// Folders and files anti-cheat installs next to (or a few levels above) a game's .exe.
    static readonly string[] AntiCheatMarkers =
    {
        "EasyAntiCheat", "EasyAntiCheat_EOS", "EasyAntiCheat_x64.dll", "EasyAntiCheat_EOS_Setup.exe",
        "BattlEye", "BEClient_x64.dll", "BEService_x64.exe",
        "nProtect", "GameGuard", "XIGNCODE", "mhyprot2.sys", "ACE-Base.sys", "PnkBstrA.exe",
    };

    /// Why Rewind won't hook this game, or null if it may.
    public static string? Blocked(uint pid)
    {
        string? exe = null;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            exe = p.MainModule?.FileName;
        }
        catch (Exception e) { Log.Info("game capture: can't see the game's .exe: " + e.Message); }
        if (exe == null) return "Rewind can't see inside it (it may run as administrator or be protected).";
        var name = Path.GetFileName(exe).ToLowerInvariant();
        var title = Path.GetFileNameWithoutExtension(exe);
        if (ProtectedGames.Contains(name)) return $"{title} has kernel anti-cheat that could ban you for it.";
        var dir = new DirectoryInfo(Path.GetDirectoryName(exe)!);
        for (int up = 0; dir != null && dir.Parent != null && up < 4; up++, dir = dir.Parent)
            foreach (var marker in AntiCheatMarkers)
                if (Directory.Exists(Path.Combine(dir.FullName, marker)) || File.Exists(Path.Combine(dir.FullName, marker)))
                    return $"{title} has anti-cheat ({marker}) that could ban you for it.";
        return null;
    }

    static bool Is32Bit(uint pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        try { return IsWow64Process(h, out bool wow64) && wow64; }
        finally { CloseHandle(h); }
    }

    const uint ProcessQueryLimitedInformation = 0x1000;
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsWow64Process(IntPtr process, out bool wow64);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
