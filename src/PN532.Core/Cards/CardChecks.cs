namespace PN532.Core.Cards;

/// <summary>Consistency checks; unknown bytes are never reported as errors.</summary>
public static class CardChecks
{
    /// <summary>Each access condition bit is stored once plain and once inverted in trailer bytes 6..8.</summary>
    public static bool AccessBitsValid(byte b6, byte b7, byte b8) =>
        (b6 & 0x0F) == (~(b7 >> 4) & 0x0F)
        && (b6 >> 4) == (~b8 & 0x0F)
        && (b7 & 0x0F) == (~(b8 >> 4) & 0x0F);

    /// <summary>XOR of the 4-byte UID.</summary>
    public static byte ComputeBcc(ReadOnlySpan<byte> uid4)
    {
        if (uid4.Length < 4)
            throw new ArgumentException("4-byte UID is required.", nameof(uid4));
        return (byte)(uid4[0] ^ uid4[1] ^ uid4[2] ^ uid4[3]);
    }

    public static byte[] FixBlock0Bcc(ReadOnlySpan<byte> block0)
    {
        if (block0.Length != CardLayout.BlockSize)
            throw new ArgumentException("Block 0 must be 16 bytes.", nameof(block0));
        var copy = block0.ToArray();
        copy[4] = ComputeBcc(copy);
        return copy;
    }

    public static CardImage CreateBlankImage(CardLayout layout)
    {
        var bytes = new byte[layout.ByteLength];
        // Default MIFARE Classic transport trailer: FF..FF, access bits FF 07 80 69, FF..FF.
        ReadOnlySpan<byte> defaultTrailer =
            [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x80, 0x69, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        for (var sector = 0; sector < layout.SectorCount; sector++)
        {
            var offset = CardLayout.TrailerBlock(sector) * CardLayout.BlockSize;
            defaultTrailer.CopyTo(bytes.AsSpan(offset, CardLayout.BlockSize));
        }

        return CardImage.FromBytes(bytes);
    }

    public static IEnumerable<string> Run(CardImage image)
    {
        // BCC applies to 4-byte UID cards only; a 7-byte UID card legitimately fails it, hence the hedged wording.
        if (image[0] is { } u0 && image[1] is { } u1 && image[2] is { } u2 && image[3] is { } u3 && image[4] is { } bcc
            && (u0 ^ u1 ^ u2 ^ u3) != bcc)
            yield return $"块 0 的 BCC 与 4 字节 UID 不符（应为 {u0 ^ u1 ^ u2 ^ u3:X2}；7 字节 UID 卡不适用）。";

        for (var sector = 0; sector < image.Layout.SectorCount; sector++)
        {
            var offset = CardLayout.TrailerBlock(sector) * CardLayout.BlockSize;
            if (image[offset + 6] is { } b6 && image[offset + 7] is { } b7 && image[offset + 8] is { } b8
                && !AccessBitsValid(b6, b7, b8))
                yield return $"扇区 {sector} 访问位无效（{b6:X2}{b7:X2}{b8:X2}），写入此值会永久锁死该扇区。";
        }
    }
}
