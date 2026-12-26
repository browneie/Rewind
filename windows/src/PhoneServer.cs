using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Rewind;

/// Phone access (Settings → Add-ons): a small web page of your clips for a phone on the same Wi-Fi. Its address holds
/// a random key, it's read-only, and it only ever sends files the gallery would list. (The Mac app's PhoneServer.swift
/// is the same, and both send Resources/phone.html.)
static class PhoneServer
{
    public const int Port = 47_821;
    public static string? Address { get; private set; }
    public static string? Problem { get; private set; }
    static TcpListener? listener;

    /// Brings the server in line with the settings; call on the UI thread. `restart` drops phones using an old key.
    public static void Update(bool restart = false)
    {
        var s = Settings.Shared;
        if (!s.PhoneAccess || restart)
        {
            listener?.Stop();
            listener = null;
            Address = Problem = null;
        }
        if (!s.PhoneAccess) return;
        if (s.PhoneKey.Length == 0) s.PhoneKey = NewKey();
        if (LocalIP() is not { } ip) { Address = null; Problem = "Connect this PC to your Wi-Fi first."; return; }
        Address = $"http://{ip}:{Port}/{s.PhoneKey}/";
        if (listener != null) return;
        try
        {
            var l = new TcpListener(IPAddress.Any, Port);
            l.Start();
            listener = l;
            Problem = null;
            _ = Accept(l, s.PhoneKey);
        }
        catch (Exception e)
        {
            Log.Error("phone access", e);
            Address = null;
            Problem = "Couldn't start: " + e.Message;
        }
    }

    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// This PC's address on the local network: the connection that leads to a router.
    static string? LocalIP()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses).Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
        }
        catch (NetworkInformationException) { return null; }
    }

    static async Task Accept(TcpListener l, string key)
    {
        while (true)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(); }
            catch { return; } // stopped
            var site = new PhoneSite(key, Settings.Shared.OutputDirectory, Settings.Shared.AppPrefixes.ToList());
            _ = Task.Run(async () =>
            {
                using (client)
                    try { await Serve(client.GetStream(), site); }
                    catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { } // the phone went away
                    catch (Exception e) { Log.Error("phone access", e); }
            });
        }
    }

    /// One request and its answer; the connection closes after it.
    static async Task Serve(NetworkStream net, PhoneSite site)
    {
        var buffer = new byte[16_384];
        int have = 0, end = -1;
        using (var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (end < 0)
            {
                if (have == buffer.Length) return;
                int n = await net.ReadAsync(buffer.AsMemory(have), patience.Token);
                if (n == 0) return;
                have += n;
                end = buffer.AsSpan(0, have).IndexOf("\r\n\r\n"u8);
            }
        var lines = Encoding.UTF8.GetString(buffer, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[0] is not ("GET" or "HEAD")) { await Send(net, "405 Method Not Allowed", "Content-Length: 0\r\n"); return; }
        bool headOnly = first[0] == "HEAD";
        var answer = site.Answer(first[1]);
        if (answer is { Data: { } data })
        {
            await Send(net, "200 OK", $"Content-Type: {answer.Type}\r\nContent-Length: {data.Length}\r\n");
            if (!headOnly) await net.WriteAsync(data);
            return;
        }
        if (answer is not { File: { } path }) { await Send(net, "404 Not Found", "Content-Length: 0\r\n"); return; }
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var asked = lines.FirstOrDefault(x => x.StartsWith("range:", StringComparison.OrdinalIgnoreCase))?[6..].Trim();
        var range = asked == null ? null : Range(asked, file.Length);
        if (asked != null && range == null) { await Send(net, "416 Range Not Satisfiable", $"Content-Range: bytes */{file.Length}\r\nContent-Length: 0\r\n"); return; }
        var (from, to) = range ?? (0, file.Length);
        var headers = $"Content-Type: {answer.Type}\r\nAccept-Ranges: bytes\r\nContent-Length: {to - from}\r\n";
        if (answer.Download) headers += "Content-Disposition: attachment\r\n";
        if (range != null) headers += $"Content-Range: bytes {from}-{to - 1}/{file.Length}\r\n";
        await Send(net, range == null ? "200 OK" : "206 Partial Content", headers);
        if (headOnly) return;
        file.Position = from;
        var chunk = new byte[262_144];
        for (long left = to - from; left > 0;)
        {
            int n = await file.ReadAsync(chunk.AsMemory(0, (int)Math.Min(left, chunk.Length)));
            if (n == 0) return;
            await net.WriteAsync(chunk.AsMemory(0, n));
            left -= n;
        }
    }

    static async Task Send(NetworkStream net, string status, string headers) =>
        await net.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n"));

    /// "bytes=100-199", "bytes=100-" or "bytes=-100", as from and one past the end.
    public static (long From, long To)? Range(string text, long size)
    {
        if (!text.StartsWith("bytes=") || text.Contains(',') || size <= 0) return null;
        var p = text[6..].Split('-');
        if (p.Length != 2) return null;
        if (p[0].Length == 0) return long.TryParse(p[1], out var tail) && tail > 0 ? (size - Math.Min(tail, size), size) : null;
        if (!long.TryParse(p[0], out var from) || from < 0 || from >= size) return null;
        if (p[1].Length == 0) return (from, size);
        return long.TryParse(p[1], out var to) && to >= from ? (from, Math.Min(to, size - 1) + 1) : null;
    }
}

/// What the phone page can ask for. No networking in here, so the self-test can call it.
sealed class PhoneSite(string key, string dir, List<string> prefixes)
{
    public sealed record Reply(byte[]? Data, string? File, string Type, bool Download = false);

    /// Null when there's no such thing (or the key is wrong).
    public Reply? Answer(string target)
    {
        var parts = target.Split('?', 2);
        var path = parts[0].Split('/'); // "", key, page, name
        if (path.Length < 3 || path[0].Length > 0 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(path[1]), Encoding.UTF8.GetBytes(key))) return null;
        switch (path[2])
        {
            case "" when path.Length == 3: return Page.Value is { } page ? new(page, null, "text/html; charset=utf-8") : null;
            case "clips" when path.Length == 3: return new(List(), null, "application/json");
            case "thumb" when path.Length == 4: return Clip(path[3]) is { } t && Thumb(t) is { } jpeg ? new(jpeg, null, "image/jpeg") : null;
            case "clip" when path.Length == 4:
                return Clip(path[3]) is not { } file ? null : new(null, file, Path.GetExtension(file).ToLowerInvariant() switch
                {
                    ".png" => "image/png", ".mov" => "video/quicktime", _ => "video/mp4",
                }, Download: parts.Length > 1 && parts[1] == "download");
            default: return null;
        }
    }

    /// A file the gallery would list, by its name. Never anything outside the clips folder.
    string? Clip(string encoded)
    {
        var name = Uri.UnescapeDataString(encoded);
        // ':' would reach a drive or a file's hidden streams.
        if (name.Length == 0 || name.StartsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(':')) return null;
        var path = Path.Combine(dir, name);
        return File.Exists(path) && (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0
               && (Cleanup.IsRewindFile(name, prefixes) || ClipTags.Get(path, ClipTags.Kind) != null) ? path : null;
    }

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    byte[] List() => JsonSerializer.SerializeToUtf8Bytes(ClipLibrary.Scan(dir, null, prefixes, null, int.MaxValue).Items.Select(c => new
    {
        File = Path.GetFileName(c.FilePath), Name = c.DisplayName, c.Game, Date = new DateTimeOffset(c.Date).ToUnixTimeSeconds(),
        Bytes = new FileInfo(c.FilePath).Length, Video = c.IsVideo, Favorite = c.IsFavorite,
    }), Json);

    static readonly Lazy<byte[]?> Page = new(() =>
    {
        using var s = typeof(PhoneSite).Assembly.GetManifestResourceStream("phone.html");
        if (s == null) return null;
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });

    static readonly Dictionary<string, byte[]?> Thumbs = new(StringComparer.OrdinalIgnoreCase);

    static byte[]? Thumb(string path)
    {
        lock (Thumbs) if (Thumbs.TryGetValue(path, out var done)) return done;
        byte[]? jpeg = null;
        // Explorer's thumbnails want an STA thread.
        var t = new Thread(() =>
        {
            if (ClipLibrary.ShellThumbnail(path, 480) is not { } img) return;
            var encoder = new JpegBitmapEncoder { QualityLevel = 75 };
            encoder.Frames.Add(BitmapFrame.Create(img));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            jpeg = ms.ToArray();
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (jpeg != null) lock (Thumbs) { if (Thumbs.Count > 500) Thumbs.Clear(); Thumbs[path] = jpeg; }
        return jpeg;
    }
}
