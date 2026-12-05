using System.Buffers.Binary;

namespace PN532.Core.Cards;

/// <summary>Encodes and decodes MIFARE Classic 16-byte value blocks (value, ~value, value, addr, ~addr, addr, ~addr).</summary>
public static class ValueBlock
{
    public static bool TryDecode(ReadOnlySpan<byte?> block, out int value, out byte address)
    {
        value = 0;
        address = 0;
        if (block.Length != CardLayout.BlockSize)
            return false;

        Span<byte> raw = stackalloc byte[CardLayout.BlockSize];
        for (var i = 0; i < CardLayout.BlockSize; i++)
        {
            if (!block[i].HasValue)
                return false;
            raw[i] = block[i]!.Value;
        }

        var v1 = BinaryPrimitives.ReadInt32LittleEndian(raw[0..4]);
        var vInv = BinaryPrimitives.ReadInt32LittleEndian(raw[4..8]);
        var v2 = BinaryPrimitives.ReadInt32LittleEndian(raw[8..12]);
        if (v1 != v2 || v1 != ~vInv)
            return false;

        var a1 = raw[12];
        var aInv1 = raw[13];
        var a2 = raw[14];
        var aInv2 = raw[15];
        if (a1 != a2 || aInv1 != aInv2 || a1 != (byte)~aInv1)
            return false;

        value = v1;
        address = a1;
        return true;
    }

    public static byte[] Encode(int value, byte address)
    {
        var raw = new byte[CardLayout.BlockSize];
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), value);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4, 4), ~value);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8, 4), value);
        raw[12] = address;
        raw[13] = (byte)~address;
        raw[14] = address;
        raw[15] = (byte)~address;
        return raw;
    }
}
