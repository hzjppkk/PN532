using System.Globalization;

namespace PN532.Core.Cards;

/// <summary>Hex text of one block; "--" marks an unknown byte.</summary>
public static class BlockText
{
    public static string Format(IReadOnlyList<byte?> bytes, string separator = "") =>
        string.Join(separator, bytes.Select(b => b?.ToString("X2", CultureInfo.InvariantCulture) ?? "--"));

    /// <summary>Accepts spaces and colons between bytes; a half-unknown byte ("A-") is rejected.</summary>
    public static byte?[] Parse(string text)
    {
        var compact = text.Replace(" ", "").Replace(":", "");
        if (compact.Length != CardLayout.BlockSize * 2)
            throw new CardFormatException($"块数据应为 32 个字符，实际为 {compact.Length} 个。");

        var result = new byte?[CardLayout.BlockSize];
        for (var i = 0; i < result.Length; i++)
        {
            var pair = compact.AsSpan(i * 2, 2);
            if (pair is "--")
                continue;
            if (!char.IsAsciiHexDigit(pair[0]) || !char.IsAsciiHexDigit(pair[1]))
                throw new CardFormatException($"无法识别的字节：{pair}");
            result[i] = byte.Parse(pair, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return result;
    }
}
