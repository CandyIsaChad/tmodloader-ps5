using System.Text;

namespace ManagedPs5Host;

/// <summary>
/// Dependency-free ISO/IEC 18004 Byte-mode QR code encoder (Versions 1-10, ECC Level M).
/// Plenty of capacity for Steam QR auth challenge URLs (~55 bytes -> Version 4, 33x33).
/// </summary>
internal static class QrCodeGenerator
{
    private readonly record struct VersionSpec(
        int Version,
        int Size,
        int DataCodewords,
        int EcCodewordsPerBlock,
        int Group1Blocks,
        int Group1DataCw,
        int Group2Blocks,
        int Group2DataCw,
        int[] AlignCenters
    );

    // ISO/IEC 18004 Table 9 - Error correction level M (Versions 1..10)
    private static readonly VersionSpec[] s_specsM =
    {
        new(1,  21,  16, 10, 1, 16, 0,  0, Array.Empty<int>()),
        new(2,  25,  28, 16, 1, 28, 0,  0, new[] { 6, 18 }),
        new(3,  29,  44, 26, 1, 44, 0,  0, new[] { 6, 22 }),
        new(4,  33,  64, 18, 2, 32, 0,  0, new[] { 6, 26 }),
        new(5,  37,  86, 24, 2, 43, 0,  0, new[] { 6, 30 }),
        new(6,  41, 108, 16, 4, 27, 0,  0, new[] { 6, 34 }),
        new(7,  45, 124, 18, 4, 31, 0,  0, new[] { 6, 22, 38 }),
        new(8,  49, 154, 22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
        new(9,  53, 182, 22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
        new(10, 57, 216, 26, 4, 43, 1, 44, new[] { 6, 28, 50 }),
    };

    private static readonly byte[] s_gfExp = new byte[512];
    private static readonly byte[] s_gfLog = new byte[256];

    static QrCodeGenerator()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            s_gfExp[i] = (byte)x;
            s_gfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) s_gfExp[i] = s_gfExp[i - 255];
    }

    public static (byte[] Modules, int Size) Encode(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        VersionSpec? chosen = null;
        foreach (VersionSpec spec in s_specsM)
        {
            int countBits = spec.Version <= 9 ? 8 : 16;
            int totalBits = 4 + countBits + utf8.Length * 8;
            if (totalBits <= spec.DataCodewords * 8)
            {
                chosen = spec;
                break;
            }
        }
        if (chosen == null)
        {
            throw new ArgumentException($"QR payload too long ({utf8.Length} bytes, max 213).");
        }

        VersionSpec v = chosen.Value;
        byte[] dataCw = BuildDataCodewords(utf8, v);
        byte[] finalCw = BuildInterleavedWithEcc(dataCw, v);

        int size = v.Size;
        var baseMat = new byte[size * size];
        var isFunc = new bool[size * size];

        PlaceFunctionPatterns(baseMat, isFunc, v);
        PlaceDataBits(baseMat, isFunc, finalCw, size);

        // Evaluate all 8 masks and pick the lowest penalty
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        byte[] bestMat = Array.Empty<byte>();
        for (int mask = 0; mask < 8; mask++)
        {
            byte[] cand = (byte[])baseMat.Clone();
            ApplyMask(cand, isFunc, size, mask);
            WriteFormatInfo(cand, size, mask);
            if (v.Version >= 7) WriteVersionInfo(cand, size, v.Version);
            int penalty = ComputePenalty(cand, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestMat = cand;
            }
        }

        return (bestMat, size);
    }

    private static byte[] BuildDataCodewords(byte[] payload, VersionSpec v)
    {
        int totalBits = v.DataCodewords * 8;
        var bits = new List<bool>(totalBits);
        void PushBits(int val, int len)
        {
            for (int i = len - 1; i >= 0; i--)
            {
                bits.Add(((val >> i) & 1) != 0);
            }
        }

        PushBits(0b0100, 4); // Byte mode
        PushBits(payload.Length, v.Version <= 9 ? 8 : 16);
        foreach (byte b in payload) PushBits(b, 8);

        int terminator = Math.Min(4, totalBits - bits.Count);
        PushBits(0, terminator);
        while ((bits.Count & 7) != 0) bits.Add(false);

        var cw = new byte[v.DataCodewords];
        int cwIdx = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            int val = 0;
            for (int b = 0; b < 8; b++)
            {
                val = (val << 1) | (bits[i + b] ? 1 : 0);
            }
            cw[cwIdx++] = (byte)val;
        }

        byte[] pad = { 0xEC, 0x11 };
        int p = 0;
        while (cwIdx < v.DataCodewords)
        {
            cw[cwIdx++] = pad[p & 1];
            p++;
        }
        return cw;
    }

    private static byte[] BuildInterleavedWithEcc(byte[] dataCw, VersionSpec v)
    {
        int numBlocks = v.Group1Blocks + v.Group2Blocks;
        var dataBlocks = new byte[numBlocks][];
        var eccBlocks = new byte[numBlocks][];
        byte[] gen = RsGenerator(v.EcCodewordsPerBlock);

        int off = 0;
        int maxDataLen = 0;
        for (int i = 0; i < numBlocks; i++)
        {
            int len = i < v.Group1Blocks ? v.Group1DataCw : v.Group2DataCw;
            maxDataLen = Math.Max(maxDataLen, len);
            dataBlocks[i] = new byte[len];
            Array.Copy(dataCw, off, dataBlocks[i], 0, len);
            off += len;
            eccBlocks[i] = RsCompute(dataBlocks[i], gen, v.EcCodewordsPerBlock);
        }

        var result = new byte[v.DataCodewords + numBlocks * v.EcCodewordsPerBlock];
        int rIdx = 0;
        for (int c = 0; c < maxDataLen; c++)
        {
            for (int b = 0; b < numBlocks; b++)
            {
                if (c < dataBlocks[b].Length) result[rIdx++] = dataBlocks[b][c];
            }
        }
        for (int c = 0; c < v.EcCodewordsPerBlock; c++)
        {
            for (int b = 0; b < numBlocks; b++)
            {
                result[rIdx++] = eccBlocks[b][c];
            }
        }
        return result;
    }

    private static byte GfMul(byte a, byte b)
        => (a == 0 || b == 0) ? (byte)0 : s_gfExp[s_gfLog[a] + s_gfLog[b]];

    private static byte[] RsGenerator(int degree)
    {
        var poly = new byte[] { 1 };
        for (int i = 0; i < degree; i++)
        {
            var next = new byte[poly.Length + 1];
            byte root = s_gfExp[i];
            for (int j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], root);
            }
            poly = next;
        }
        return poly;
    }

    private static byte[] RsCompute(byte[] data, byte[] gen, int ecLen)
    {
        var rem = new byte[ecLen];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecLen - 1);
            rem[ecLen - 1] = 0;
            for (int i = 0; i < ecLen; i++)
            {
                rem[i] ^= GfMul(gen[i + 1], factor);
            }
        }
        return rem;
    }

    private static void SetFunc(byte[] mat, bool[] isFunc, int size, int r, int c, bool dark)
    {
        if (r < 0 || c < 0 || r >= size || c >= size) return;
        int idx = r * size + c;
        mat[idx] = dark ? (byte)1 : (byte)0;
        isFunc[idx] = true;
    }

    private static void PlaceFinder(byte[] mat, bool[] isFunc, int size, int r0, int c0)
    {
        for (int dr = -1; dr <= 7; dr++)
        {
            for (int dc = -1; dc <= 7; dc++)
            {
                int r = r0 + dr, c = c0 + dc;
                if (r < 0 || c < 0 || r >= size || c >= size) continue;
                bool inBox = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
                bool dark = inBox && (dr == 0 || dr == 6 || dc == 0 || dc == 6 ||
                                      (dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4));
                SetFunc(mat, isFunc, size, r, c, dark);
            }
        }
    }

    private static void PlaceAlignment(byte[] mat, bool[] isFunc, int size, int cr, int cc)
    {
        for (int dr = -2; dr <= 2; dr++)
        {
            for (int dc = -2; dc <= 2; dc++)
            {
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunc(mat, isFunc, size, cr + dr, cc + dc, dist != 1);
            }
        }
    }

    private static void PlaceFunctionPatterns(byte[] mat, bool[] isFunc, VersionSpec v)
    {
        int size = v.Size;
        PlaceFinder(mat, isFunc, size, 0, 0);
        PlaceFinder(mat, isFunc, size, 0, size - 7);
        PlaceFinder(mat, isFunc, size, size - 7, 0);

        // Alignment patterns (skip corners occupied by finders)
        int[] ac = v.AlignCenters;
        for (int i = 0; i < ac.Length; i++)
        {
            for (int j = 0; j < ac.Length; j++)
            {
                if ((i == 0 && j == 0) ||
                    (i == 0 && j == ac.Length - 1) ||
                    (i == ac.Length - 1 && j == 0))
                {
                    continue;
                }
                PlaceAlignment(mat, isFunc, size, ac[i], ac[j]);
            }
        }

        // Timing patterns
        for (int i = 8; i < size - 8; i++)
        {
            SetFunc(mat, isFunc, size, 6, i, (i & 1) == 0);
            SetFunc(mat, isFunc, size, i, 6, (i & 1) == 0);
        }

        // Reserve format info strips
        for (int i = 0; i < 9; i++)
        {
            if (i != 6)
            {
                isFunc[8 * size + i] = true;
                isFunc[i * size + 8] = true;
            }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunc[8 * size + (size - 1 - i)] = true;
            if (i < 7) isFunc[(size - 1 - i) * size + 8] = true;
        }
        // Dark module
        SetFunc(mat, isFunc, size, size - 8, 8, true);

        // Reserve version info areas (v7+)
        if (v.Version >= 7)
        {
            for (int r = 0; r < 6; r++)
            {
                for (int c = 0; c < 3; c++)
                {
                    isFunc[r * size + (size - 11 + c)] = true;
                    isFunc[(size - 11 + c) * size + r] = true;
                }
            }
        }
    }

    private static void PlaceDataBits(byte[] mat, bool[] isFunc, byte[] cw, int size)
    {
        int bitIdx = 0;
        int totalBits = cw.Length * 8;
        int dir = -1;
        for (int col = size - 1; col >= 1; col -= 2)
        {
            if (col == 6) col--;
            for (int step = 0; step < size; step++)
            {
                int row = dir < 0 ? (size - 1 - step) : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = col - dx;
                    int idx = row * size + c;
                    if (!isFunc[idx])
                    {
                        bool dark = false;
                        if (bitIdx < totalBits)
                        {
                            dark = ((cw[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                            bitIdx++;
                        }
                        mat[idx] = dark ? (byte)1 : (byte)0;
                    }
                }
            }
            dir = -dir;
        }
    }

    private static bool MaskBit(int mask, int r, int c) => mask switch
    {
        0 => ((r + c) & 1) == 0,
        1 => (r & 1) == 0,
        2 => (c % 3) == 0,
        3 => ((r + c) % 3) == 0,
        4 => (((r / 2) + (c / 3)) & 1) == 0,
        5 => ((r * c) % 2 + (r * c) % 3) == 0,
        6 => (((r * c) % 2 + (r * c) % 3) & 1) == 0,
        _ => (((r + c) % 2 + (r * c) % 3) & 1) == 0,
    };

    private static void ApplyMask(byte[] mat, bool[] isFunc, int size, int mask)
    {
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                int idx = r * size + c;
                if (!isFunc[idx] && MaskBit(mask, r, c))
                {
                    mat[idx] ^= 1;
                }
            }
        }
    }

    private static void WriteFormatInfo(byte[] mat, int size, int mask)
    {
        // ECC Level M = 00
        int data = (0b00 << 3) | (mask & 7);
        int rem = data;
        for (int i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        }
        int bits = ((data << 10) | rem) ^ 0x5412;

        // Top-left horizontal & vertical
        for (int i = 0; i <= 5; i++) mat[8 * size + i] = (byte)((bits >> (14 - i)) & 1);
        mat[8 * size + 7] = (byte)((bits >> 8) & 1);
        mat[8 * size + 8] = (byte)((bits >> 7) & 1);
        mat[7 * size + 8] = (byte)((bits >> 6) & 1);
        for (int i = 0; i <= 5; i++) mat[(5 - i) * size + 8] = (byte)((bits >> (5 - i)) & 1);

        // Bottom-left vertical & top-right horizontal
        for (int i = 0; i <= 6; i++) mat[(size - 1 - i) * size + 8] = (byte)((bits >> (14 - i)) & 1);
        for (int i = 0; i <= 7; i++) mat[8 * size + (size - 8 + i)] = (byte)((bits >> (7 - i)) & 1);
    }

    private static void WriteVersionInfo(byte[] mat, int size, int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
        {
            rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
        }
        int bits = (version << 12) | rem;
        for (int i = 0; i < 18; i++)
        {
            byte bit = (byte)((bits >> i) & 1);
            int a = size - 11 + (i % 3);
            int b = i / 3;
            mat[b * size + a] = bit;
            mat[a * size + b] = bit;
        }
    }

    private static int ComputePenalty(byte[] mat, int size)
    {
        int penalty = 0;

        // Rule 1: runs of 5+ same color
        for (int r = 0; r < size; r++)
        {
            int run = 1;
            for (int c = 1; c < size; c++)
            {
                if (mat[r * size + c] == mat[r * size + c - 1])
                {
                    run++;
                    if (run == 5) penalty += 3;
                    else if (run > 5) penalty += 1;
                }
                else run = 1;
            }
        }
        for (int c = 0; c < size; c++)
        {
            int run = 1;
            for (int r = 1; r < size; r++)
            {
                if (mat[r * size + c] == mat[(r - 1) * size + c])
                {
                    run++;
                    if (run == 5) penalty += 3;
                    else if (run > 5) penalty += 1;
                }
                else run = 1;
            }
        }

        // Rule 2: 2x2 blocks
        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                byte v = mat[r * size + c];
                if (v == mat[r * size + c + 1] &&
                    v == mat[(r + 1) * size + c] &&
                    v == mat[(r + 1) * size + c + 1])
                {
                    penalty += 3;
                }
            }
        }

        // Rule 4: dark ratio deviation
        int dark = 0;
        for (int i = 0; i < mat.Length; i++) dark += mat[i];
        int pct = dark * 100 / mat.Length;
        int prev5 = Math.Abs((pct / 5) * 5 - 50) / 5;
        int next5 = Math.Abs(((pct / 5) + 1) * 5 - 50) / 5;
        penalty += Math.Min(prev5, next5) * 10;

        return penalty;
    }
}
