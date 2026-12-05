namespace PN532.Core.Cards;

public sealed record SectorAccessInfo(byte C0, byte C1, byte C2, byte C3, string Summary);

/// <summary>Encodes and decodes MIFARE Classic sector trailer access bits (bytes 6..8).</summary>
public static class AccessBits
{
    public static readonly byte[] TransportDefault = [0xFF, 0x07, 0x80];
    public static readonly byte[] ReadKeyAWriteKeyB = [0x78, 0x77, 0x88];

    public static bool TryDecode(byte b6, byte b7, byte b8, out SectorAccessInfo? info)
    {
        if (!CardChecks.AccessBitsValid(b6, b7, b8))
        {
            info = null;
            return false;
        }

        var c1 = b7 >> 4;
        var c2 = b8 & 0x0F;
        var c3 = b8 >> 4;

        var c0 = DecodeBlock(c1, c2, c3, 0);
        var c1b = DecodeBlock(c1, c2, c3, 1);
        var c2b = DecodeBlock(c1, c2, c3, 2);
        var c3b = DecodeBlock(c1, c2, c3, 3);

        info = new SectorAccessInfo(c0, c1b, c2b, c3b, Describe(c0, c1b, c2b, c3b));
        return true;
    }

    public static byte[] Encode(byte c0, byte c1, byte c2, byte c3)
    {
        if (c0 > 7 || c1 > 7 || c2 > 7 || c3 > 7)
            throw new ArgumentOutOfRangeException(nameof(c0), "Access bit values must be in 0..7.");

        int n1 = (((c0 >> 2) & 1) << 0) | (((c1 >> 2) & 1) << 1) | (((c2 >> 2) & 1) << 2) | (((c3 >> 2) & 1) << 3);
        int n2 = (((c0 >> 1) & 1) << 0) | (((c1 >> 1) & 1) << 1) | (((c2 >> 1) & 1) << 2) | (((c3 >> 1) & 1) << 3);
        int n3 = ((c0 & 1) << 0) | ((c1 & 1) << 1) | ((c2 & 1) << 2) | ((c3 & 1) << 3);

        var b6 = (byte)((~n1 & 0x0F) | ((~n2 & 0x0F) << 4));
        var b7 = (byte)((~n3 & 0x0F) | (n1 << 4));
        var b8 = (byte)(n2 | (n3 << 4));
        return [b6, b7, b8];
    }

    private static byte DecodeBlock(int c1, int c2, int c3, int blockIndex) =>
        (byte)((((c1 >> blockIndex) & 1) << 2) | (((c2 >> blockIndex) & 1) << 1) | ((c3 >> blockIndex) & 1));

    private static string Describe(byte c0, byte c1, byte c2, byte c3)
    {
        if (c0 == 0 && c1 == 0 && c2 == 0 && c3 == 1)
            return "出厂默认：Key A/B 均可读写数据与改密";
        if (c0 == 4 && c1 == 4 && c2 == 4 && c3 == 3)
            return "标准只读：Key A 仅读数据，Key B 可写数据与改密（Key B 不可读）";
        return $"数据块 [{c0},{c1},{c2}]，控制块 [{c3}]";
    }
}
