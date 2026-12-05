namespace PN532.Core.Cards;

/// <summary>Immutable card content; every byte is either known or unknown. Safe to hand to a running task.</summary>
public sealed class CardImage
{
    private readonly byte?[] _data;

    private CardImage(CardLayout layout, byte?[] data)
    {
        Layout = layout;
        _data = data;
    }

    public CardLayout Layout { get; }

    public bool IsComplete => Array.TrueForAll(_data, b => b.HasValue);

    public static CardImage Unknown(CardLayout layout) => new(layout, new byte?[layout.ByteLength]);

    public static CardImage FromBytes(ReadOnlySpan<byte> data)
    {
        var layout = CardLayout.FromByteLength(data.Length)
            ?? throw new CardFormatException($"不支持的数据长度：{data.Length} 字节。");
        var copy = new byte?[data.Length];
        for (var i = 0; i < data.Length; i++)
            copy[i] = data[i];
        return new CardImage(layout, copy);
    }

    /// <summary>Returns null for an unknown byte.</summary>
    public byte? this[int offset] => _data[offset];

    public byte?[] GetBlock(int block) =>
        _data.AsSpan(block * CardLayout.BlockSize, CardLayout.BlockSize).ToArray();

    public CardImage WithBlock(int block, IReadOnlyList<byte?> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(block);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(block, Layout.BlockCount);
        if (bytes.Count != CardLayout.BlockSize)
            throw new ArgumentException("A block has 16 bytes.", nameof(bytes));

        var data = (byte?[])_data.Clone();
        for (var i = 0; i < bytes.Count; i++)
            data[block * CardLayout.BlockSize + i] = bytes[i];
        return new CardImage(Layout, data);
    }

    /// <summary>Raw content for formats and transfers that cannot express unknown bytes.</summary>
    public byte[] ToBytes() => IsComplete
        ? Array.ConvertAll(_data, b => b!.Value)
        : throw new CardFormatException("数据含未知字节，无法生成完整 Dump。");

    public bool ContentEquals(CardImage other) => Layout == other.Layout && _data.AsSpan().SequenceEqual(other._data);
}
