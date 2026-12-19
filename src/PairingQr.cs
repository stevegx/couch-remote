using System.Text;

namespace CouchRemote;

internal static class PairingQr
{
    // QR Model 2, version 3-L, byte mode, mask 0. Pairing URLs fit in one Reed–Solomon block.
    private const int Size = 29;
    private const int DataCount = 55;
    private const int CheckCount = 15;

    public static Bitmap Draw(string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        if (bytes.Length > 53)
            throw new ArgumentOutOfRangeException(nameof(value));
        var bits = new List<bool>();
        Append(bits, 4, 4);
        Append(bits, bytes.Length, 8);
        foreach (var character in bytes)
            Append(bits, character, 8);
        Append(bits, 0, 4);
        while (bits.Count % 8 != 0)
            bits.Add(false);
        var pad = 0xEC;
        while (bits.Count < DataCount * 8)
        {
            Append(bits, pad, 8);
            pad ^= 0xEC ^ 0x11;
        }
        var payload = Enumerable.Range(0, DataCount)
            .Select(index => (byte)bits.Skip(index * 8).Take(8).Aggregate(0, (value, bit) => value * 2 + (bit ? 1 : 0)))
            .ToArray();
        foreach (var check in Check(payload))
            Append(bits, check, 8);

        var pixel = new bool[Size, Size];
        var reserved = new bool[Size, Size];
        void Set(int x, int y, bool black)
        {
            if (x < 0 || y < 0 || x >= Size || y >= Size)
                return;
            pixel[x, y] = black;
            reserved[x, y] = true;
        }

        for (var index = 0; index < Size; index++)
        {
            Set(index, 6, index % 2 == 0);
            Set(6, index, index % 2 == 0);
        }
        foreach (var (cx, cy) in new[] { (3, 3), (Size - 4, 3), (3, Size - 4) })
        {
            for (var y = -4; y <= 4; y++)
            for (var x = -4; x <= 4; x++)
            {
                var radius = Math.Max(Math.Abs(x), Math.Abs(y));
                Set(cx + x, cy + y, radius is not (2 or 4));
            }
        }
        for (var y = -2; y <= 2; y++)
        for (var x = -2; x <= 2; x++)
            Set(22 + x, 22 + y, Math.Max(Math.Abs(x), Math.Abs(y)) != 1);

        const int format = 0x77C4;
        bool FormatBit(int index) => ((format >> index) & 1) != 0;
        for (var index = 0; index < 6; index++)
            Set(8, index, FormatBit(index));
        Set(8, 7, FormatBit(6));
        Set(8, 8, FormatBit(7));
        Set(7, 8, FormatBit(8));
        for (var index = 9; index < 15; index++)
            Set(14 - index, 8, FormatBit(index));
        for (var index = 0; index < 8; index++)
            Set(Size - 1 - index, 8, FormatBit(index));
        for (var index = 8; index < 15; index++)
            Set(8, Size - 15 + index, FormatBit(index));
        Set(8, Size - 8, true);

        var offset = 0;
        for (var right = Size - 1; right > 0; right -= 2)
        {
            if (right == 6)
                right--;
            for (var step = 0; step < Size; step++)
            {
                var y = ((right + 1) & 2) == 0 ? Size - 1 - step : step;
                for (var x = right; x >= right - 1; x--)
                {
                    if (reserved[x, y])
                        continue;
                    var bit = offset < bits.Count && bits[offset];
                    pixel[x, y] = bit ^ ((x + y) % 2 == 0);
                    offset++;
                }
            }
        }

        const int scale = 4;
        var bitmap = new Bitmap((Size + 8) * scale, (Size + 8) * scale);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
            if (pixel[x, y])
                graphics.FillRectangle(Brushes.Black, (x + 4) * scale, (y + 4) * scale, scale, scale);
        return bitmap;
    }

    private static void Append(List<bool> bits, int value, int width)
    {
        for (var index = width - 1; index >= 0; index--)
            bits.Add(((value >> index) & 1) != 0);
    }

    private static byte[] Check(byte[] payload)
    {
        var generator = new byte[CheckCount];
        generator[^1] = 1;
        byte root = 1;
        for (var index = 0; index < CheckCount; index++)
        {
            for (var coefficient = 0; coefficient < CheckCount; coefficient++)
            {
                generator[coefficient] = Multiply(generator[coefficient], root);
                if (coefficient + 1 < CheckCount)
                    generator[coefficient] ^= generator[coefficient + 1];
            }
            root = Multiply(root, 2);
        }
        var remainder = new byte[CheckCount];
        foreach (var value in payload)
        {
            var factor = (byte)(value ^ remainder[0]);
            for (var index = 0; index < CheckCount; index++)
                remainder[index] = (byte)((index + 1 < CheckCount ? remainder[index + 1] : 0) ^ Multiply(generator[index], factor));
        }
        return remainder;
    }

    private static byte Multiply(byte a, byte b)
    {
        var result = 0;
        for (var index = 7; index >= 0; index--)
            result = ((result << 1) ^ ((result >> 7) * 0x11D)) ^ (((b >> index) & 1) * a);
        return (byte)result;
    }
}
