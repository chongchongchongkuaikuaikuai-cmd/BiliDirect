using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BiliDirect;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code encoder (Byte mode, EC Level L, Versions 1..12).
/// Zero external NuGet dependencies.
/// </summary>
public static class QrCodeGen
{
    private readonly record struct VersionSpec(int Version, int DataCodewords, int EcPerBlock, int Group1Blocks, int Group1Data, int Group2Blocks, int Group2Data, int[] AlignCenters);

    // ISO/IEC 18004 Table 9 - EC Level L (Versions 1 to 12, supports up to 367 UTF-8 bytes)
    private static readonly VersionSpec[] Specs =
    {
        new(1,  19,  7, 1, 19, 0,  0, Array.Empty<int>()),
        new(2,  34, 10, 1, 34, 0,  0, new[] { 6, 18 }),
        new(3,  55, 15, 1, 55, 0,  0, new[] { 6, 22 }),
        new(4,  80, 20, 1, 80, 0,  0, new[] { 6, 26 }),
        new(5, 108, 26, 1, 108, 0, 0, new[] { 6, 30 }),
        new(6, 136, 18, 2, 68, 0,  0, new[] { 6, 34 }),
        new(7, 156, 20, 2, 78, 0,  0, new[] { 6, 22, 38 }),
        new(8, 194, 24, 2, 97, 0,  0, new[] { 6, 24, 42 }),
        new(9, 232, 30, 2, 116, 0, 0, new[] { 6, 26, 46 }),
        new(10, 274, 18, 2, 68, 2, 69, new[] { 6, 28, 50 }),
        new(11, 324, 20, 4, 81, 0,  0, new[] { 6, 30, 54 }),
        new(12, 370, 24, 2, 92, 2, 93, new[] { 6, 32, 58 }),
    };

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeGen()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) GfExp[i] = GfExp[i - 255];
    }

    private static byte GfMul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static byte[] RsGenerator(int degree)
    {
        byte[] poly = { 1 };
        for (int i = 0; i < degree; i++)
        {
            byte[] next = new byte[poly.Length + 1];
            byte factor = GfExp[i];
            for (int j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], factor);
            }
            poly = next;
        }
        return poly;
    }

    private static byte[] RsRemainder(byte[] data, int ecLen)
    {
        byte[] gen = RsGenerator(ecLen);
        byte[] rem = new byte[ecLen];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecLen - 1);
            rem[ecLen - 1] = 0;
            for (int i = 0; i < ecLen; i++)
                rem[i] ^= GfMul(gen[i + 1], factor);
        }
        return rem;
    }

    public static bool[,] Encode(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        VersionSpec? chosen = null;
        foreach (var s in Specs)
        {
            int countBits = s.Version <= 9 ? 8 : 16;
            int neededBits = 4 + countBits + payload.Length * 8;
            if (neededBits <= s.DataCodewords * 8)
            {
                chosen = s;
                break;
            }
        }
        if (chosen == null) throw new InvalidOperationException("QR payload too long.");
        var spec = chosen.Value;

        // Build bit stream: Byte Mode (0100) + length + bytes + terminator + pad
        var bits = new List<bool>(spec.DataCodewords * 8);
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, payload.Length, spec.Version <= 9 ? 8 : 16);
        foreach (byte b in payload) AppendBits(bits, b, 8);

        int capBits = spec.DataCodewords * 8;
        int term = Math.Min(4, capBits - bits.Count);
        AppendBits(bits, 0, term);
        while (bits.Count % 8 != 0) bits.Add(false);

        byte[] dataBytes = new byte[spec.DataCodewords];
        int idx = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (int k = 0; k < 8; k++) val = (byte)((val << 1) | (bits[i + k] ? 1 : 0));
            dataBytes[idx++] = val;
        }
        byte[] padBytes = { 0xEC, 0x11 };
        int padIdx = 0;
        while (idx < dataBytes.Length) dataBytes[idx++] = padBytes[padIdx++ & 1];

        // Split into RS blocks & compute EC
        var dataBlocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();
        int offset = 0;
        for (int i = 0; i < spec.Group1Blocks; i++)
        {
            byte[] blk = new byte[spec.Group1Data];
            Array.Copy(dataBytes, offset, blk, 0, spec.Group1Data);
            offset += spec.Group1Data;
            dataBlocks.Add(blk);
            ecBlocks.Add(RsRemainder(blk, spec.EcPerBlock));
        }
        for (int i = 0; i < spec.Group2Blocks; i++)
        {
            byte[] blk = new byte[spec.Group2Data];
            Array.Copy(dataBytes, offset, blk, 0, spec.Group2Data);
            offset += spec.Group2Data;
            dataBlocks.Add(blk);
            ecBlocks.Add(RsRemainder(blk, spec.EcPerBlock));
        }

        // Interleave data + EC codewords
        var allCodewords = new List<byte>();
        int maxData = Math.Max(spec.Group1Data, spec.Group2Data);
        for (int i = 0; i < maxData; i++)
            foreach (var blk in dataBlocks)
                if (i < blk.Length) allCodewords.Add(blk[i]);
        for (int i = 0; i < spec.EcPerBlock; i++)
            foreach (var ec in ecBlocks)
                allCodewords.Add(ec[i]);

        int size = spec.Version * 4 + 17;
        bool[,] baseMod = new bool[size, size];
        bool[,] isFunc = new bool[size, size];

        DrawFunctionPatterns(baseMod, isFunc, spec, size);
        DrawCodewords(baseMod, isFunc, allCodewords, size);

        // Pick best mask (0..7)
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,] bestMatrix = baseMod;

        for (int m = 0; m < 8; m++)
        {
            bool[,] candidate = (bool[,])baseMod.Clone();
            ApplyMask(candidate, isFunc, size, m);
            DrawFormatBits(candidate, size, m);
            if (spec.Version >= 7) DrawVersionBits(candidate, size, spec.Version);
            int p = ComputePenalty(candidate, size);
            if (p < bestPenalty)
            {
                bestPenalty = p;
                bestMask = m;
                bestMatrix = candidate;
            }
        }
        _ = bestMask;
        return bestMatrix;
    }

    public static BitmapSource RenderBitmap(string text, int pixelsPerModule = 6, int quietZone = 4)
    {
        bool[,] matrix = Encode(text);
        int modCount = matrix.GetLength(0);
        int imgSize = (modCount + quietZone * 2) * pixelsPerModule;
        int stride = imgSize * 4;
        byte[] pixels = new byte[imgSize * stride];

        // Fill white background
        Array.Fill(pixels, (byte)255);

        for (int y = 0; y < modCount; y++)
        {
            for (int x = 0; x < modCount; x++)
            {
                if (!matrix[y, x]) continue;
                int py0 = (y + quietZone) * pixelsPerModule;
                int px0 = (x + quietZone) * pixelsPerModule;
                for (int dy = 0; dy < pixelsPerModule; dy++)
                {
                    int row = (py0 + dy) * stride;
                    for (int dx = 0; dx < pixelsPerModule; dx++)
                    {
                        int off = row + (px0 + dx) * 4;
                        pixels[off] = 24;      // B
                        pixels[off + 1] = 24;  // G
                        pixels[off + 2] = 32;  // R
                        pixels[off + 3] = 255; // A
                    }
                }
            }
        }

        var wb = new WriteableBitmap(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, imgSize, imgSize), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    private static void AppendBits(List<bool> list, int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            list.Add(((value >> i) & 1) != 0);
    }

    private static void SetFunc(bool[,] mod, bool[,] isFunc, int x, int y, bool dark)
    {
        mod[y, x] = dark;
        isFunc[y, x] = true;
    }

    private static void DrawFinder(bool[,] mod, bool[,] isFunc, int size, int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx, y = cy + dy;
                if (x < 0 || x >= size || y < 0 || y >= size) continue;
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunc(mod, isFunc, x, y, dist != 2 && dist != 4);
            }
        }
    }

    private static void DrawAlignment(bool[,] mod, bool[,] isFunc, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                SetFunc(mod, isFunc, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    private static void DrawFunctionPatterns(bool[,] mod, bool[,] isFunc, VersionSpec spec, int size)
    {
        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunc(mod, isFunc, 6, i, i % 2 == 0);
            SetFunc(mod, isFunc, i, 6, i % 2 == 0);
        }

        // Finder patterns + separators
        DrawFinder(mod, isFunc, size, 3, 3);
        DrawFinder(mod, isFunc, size, size - 4, 3);
        DrawFinder(mod, isFunc, size, 3, size - 4);

        // Alignment patterns
        int[] centers = spec.AlignCenters;
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == centers.Length - 1) || (i == centers.Length - 1 && j == 0))
                    continue;
                DrawAlignment(mod, isFunc, centers[i], centers[j]);
            }
        }

        // Reserve format info areas & dark module
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6) { isFunc[8, i] = true; isFunc[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunc[8, size - 1 - i] = true;
            isFunc[size - 1 - i, 8] = true;
        }
        SetFunc(mod, isFunc, 8, size - 8, true);

        // Reserve version info areas for Version >= 7
        if (spec.Version >= 7)
        {
            for (int i = 0; i < 6; i++)
                for (int j = 0; j < 3; j++)
                {
                    isFunc[i, size - 11 + j] = true;
                    isFunc[size - 11 + j, i] = true;
                }
        }
    }

    private static void DrawCodewords(bool[,] mod, bool[,] isFunc, List<byte> data, int size)
    {
        int bitIdx = 0;
        int totalBits = data.Count * 8;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (!isFunc[y, x] && bitIdx < totalBits)
                    {
                        mod[y, x] = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] mod, bool[,] isFunc, int size, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isFunc[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => false
                };
                if (invert) mod[y, x] = !mod[y, x];
            }
        }
    }

    private static void DrawFormatBits(bool[,] mod, int size, int mask)
    {
        // EC Level L = 01 (binary)
        int data = (0b01 << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // First copy
        for (int i = 0; i <= 5; i++) mod[i, 8] = ((bits >> i) & 1) != 0;
        mod[7, 8] = ((bits >> 6) & 1) != 0;
        mod[8, 8] = ((bits >> 7) & 1) != 0;
        mod[8, 7] = ((bits >> 8) & 1) != 0;
        for (int i = 9; i < 15; i++) mod[8, 14 - i] = ((bits >> i) & 1) != 0;

        // Second copy
        for (int i = 0; i < 8; i++) mod[8, size - 1 - i] = ((bits >> i) & 1) != 0;
        for (int i = 8; i < 15; i++) mod[size - 15 + i, 8] = ((bits >> i) & 1) != 0;
        mod[size - 8, 8] = true;
    }

    private static void DrawVersionBits(bool[,] mod, int size, int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
        int bits = (version << 12) | rem;
        for (int i = 0; i < 18; i++)
        {
            bool bit = ((bits >> i) & 1) != 0;
            int a = size - 11 + i % 3;
            int b = i / 3;
            mod[b, a] = bit;
            mod[a, b] = bit;
        }
    }

    private static int ComputePenalty(bool[,] mod, int size)
    {
        int penalty = 0;
        // Rule 1: adjacent modules in row/col
        for (int y = 0; y < size; y++)
        {
            int run = 1;
            for (int x = 1; x < size; x++)
            {
                if (mod[y, x] == mod[y, x - 1]) { run++; if (run == 5) penalty += 3; else if (run > 5) penalty++; }
                else run = 1;
            }
        }
        for (int x = 0; x < size; x++)
        {
            int run = 1;
            for (int y = 1; y < size; y++)
            {
                if (mod[y, x] == mod[y - 1, x]) { run++; if (run == 5) penalty += 3; else if (run > 5) penalty++; }
                else run = 1;
            }
        }
        // Rule 2: 2x2 blocks
        for (int y = 0; y < size - 1; y++)
            for (int x = 0; x < size - 1; x++)
                if (mod[y, x] == mod[y, x + 1] && mod[y, x] == mod[y + 1, x] && mod[y, x] == mod[y + 1, x + 1])
                    penalty += 3;
        return penalty;
    }
}
