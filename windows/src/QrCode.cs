using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rewind;

/// A QR code for Phone access's address. Always version 4 at the lowest error correction (33 × 33, up to 78
/// characters), which is all the address needs, so none of the standard's other sizes are here.
static class QrCode
{
    const int N = 33, DataBytes = 80, CheckBytes = 20;

    public static bool[,] Make(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > 78) throw new RewindException("That's too long for a QR code.");
        var bits = new List<bool>();
        void Put(int v, int n) { for (int i = n - 1; i >= 0; i--) bits.Add((v >> i & 1) == 1); }
        Put(4, 4); // bytes
        Put(data.Length, 8);
        foreach (var b in data) Put(b, 8);
        Put(0, Math.Min(4, DataBytes * 8 - bits.Count));
        while (bits.Count % 8 != 0) bits.Add(false);
        var code = new List<int>();
        for (int i = 0; i < bits.Count; i += 8) { int v = 0; for (int j = 0; j < 8; j++) v = v << 1 | (bits[i + j] ? 1 : 0); code.Add(v); }
        for (int pad = 0xEC; code.Count < DataBytes; pad ^= 0xEC ^ 0x11) code.Add(pad);

        // Reed–Solomon check bytes.
        static int Mul(int a, int b) { int r = 0; for (; b > 0; b >>= 1) { if ((b & 1) != 0) r ^= a; a <<= 1; if ((a & 256) != 0) a ^= 0x11D; } return r; }
        var gen = new List<int> { 1 };
        for (int i = 0, root = 1; i < CheckBytes; i++, root = Mul(root, 2))
        {
            var next = new int[gen.Count + 1];
            for (int j = 0; j < gen.Count; j++) { next[j] ^= gen[j]; next[j + 1] ^= Mul(gen[j], root); }
            gen = next.ToList();
        }
        var rem = new int[CheckBytes + 1];
        foreach (var b in code)
        {
            int f = b ^ rem[0];
            for (int j = 0; j < CheckBytes; j++) rem[j] = rem[j + 1] ^ Mul(gen[j + 1], f);
        }
        code.AddRange(rem.Take(CheckBytes));

        var m = new bool[N, N];
        var used = new bool[N, N];
        void Set(int r, int c, bool v) { if (r is >= 0 and < N && c is >= 0 and < N) { m[r, c] = v; used[r, c] = true; } }
        foreach (var (r0, c0) in new[] { (3, 3), (3, N - 4), (N - 4, 3) }) // corners
            for (int y = -4; y <= 4; y++)
                for (int x = -4; x <= 4; x++) Set(r0 + y, c0 + x, Math.Max(Math.Abs(x), Math.Abs(y)) is not (2 or 4));
        for (int i = 8; i < N - 8; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        for (int y = -2; y <= 2; y++)
            for (int x = -2; x <= 2; x++) Set(26 + y, 26 + x, Math.Max(Math.Abs(x), Math.Abs(y)) != 1);
        // What kind of code this is (lowest correction, mask 0), with its own check bits.
        int kind = 1 << 3, check = kind;
        for (int i = 0; i < 10; i++) check = check << 1 ^ (check >> 9) * 0x537;
        int info = (kind << 10 | check) ^ 0x5412;
        bool Info(int i) => (info >> i & 1) == 1;
        for (int i = 0; i < 6; i++) Set(i, 8, Info(i));
        Set(7, 8, Info(6)); Set(8, 8, Info(7)); Set(8, 7, Info(8));
        for (int i = 9; i < 15; i++) Set(8, 14 - i, Info(i));
        for (int i = 0; i < 8; i++) Set(8, N - 1 - i, Info(i));
        for (int i = 8; i < 15; i++) Set(N - 15 + i, 8, Info(i));
        Set(N - 8, 8, true);
        // The bits, zigzagging up and down in pairs of columns from the right, with a checkerboard flipped over them.
        for (int right = N - 1, i = 0; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int v = 0; v < N; v++)
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j, r = (right + 1 & 2) == 0 ? N - 1 - v : v;
                    if (used[r, c]) continue;
                    if (i < code.Count * 8) { m[r, c] = (code[i >> 3] >> 7 - (i & 7) & 1) == 1; i++; }
                    m[r, c] ^= (r + c) % 2 == 0;
                }
        }
        return m;
    }

    /// Black on white, with the quiet border scanners need.
    public static BitmapSource Picture(string text)
    {
        var m = Make(text);
        const int border = 4, size = N + 2 * border;
        var px = new byte[size * size];
        Array.Fill(px, (byte)255);
        for (int r = 0; r < N; r++) for (int c = 0; c < N; c++) if (m[r, c]) px[(r + border) * size + c + border] = 0;
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, px, size);
        bmp.Freeze();
        return bmp;
    }
}
