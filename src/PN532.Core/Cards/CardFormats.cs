using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PN532.Core.Cards;

public enum CardFileFormat { Binary, Eml, Mct, Json }

/// <summary>Dump file codecs matching the original programs' on-disk formats, without their silent truncation.</summary>
public static class CardFormats
{
    private const string SectorHeader = "+Sector:";

    public static CardFileFormat FromPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mfd" or ".bin" or ".dump" => CardFileFormat.Binary,
        ".eml" => CardFileFormat.Eml,
        ".mct" => CardFileFormat.Mct,
        ".json" => CardFileFormat.Json,
        var ext => throw new CardFormatException($"不支持的文件类型：{ext}"),
    };

    public static CardImage Decode(ReadOnlySpan<byte> content, CardFileFormat format) => format switch
    {
        CardFileFormat.Binary => CardImage.FromBytes(content),
        CardFileFormat.Eml => DecodeBlockList(Lines(content)),
        CardFileFormat.Mct => DecodeMct(Lines(content)),
        CardFileFormat.Json => DecodeJson(content),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static byte[] Encode(CardImage image, CardFileFormat format) => format switch
    {
        CardFileFormat.Binary => image.ToBytes(),
        CardFileFormat.Eml => EncodeEml(image),
        CardFileFormat.Mct => EncodeMct(image),
        CardFileFormat.Json => EncodeJson(image),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    private static string[] Lines(ReadOnlySpan<byte> content) => Encoding.UTF8.GetString(content).TrimStart('\uFEFF')
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static CardImage DecodeBlockList(string[] lines)
    {
        var layout = CardLayout.FromByteLength((long)lines.Length * CardLayout.BlockSize)
            ?? throw new CardFormatException($"不支持的块数：{lines.Length}");
        var image = CardImage.Unknown(layout);
        for (var block = 0; block < lines.Length; block++)
            image = image.WithBlock(block, BlockText.Parse(lines[block]));
        return image;
    }

    private static CardImage DecodeMct(string[] lines)
    {
        // Without headers the file is a plain block list, which the original main program also accepts.
        if (!lines.Any(l => l.StartsWith('+')))
            return DecodeBlockList(lines);

        var sectors = new SortedDictionary<int, List<byte?[]>>();
        List<byte?[]>? current = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith('+'))
            {
                if (current is null)
                    throw new CardFormatException("块数据出现在扇区标记之前。");
                current.Add(BlockText.Parse(line));
                continue;
            }

            if (!line.StartsWith(SectorHeader, StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(line.AsSpan(SectorHeader.Length), NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out var sector)
                || CardLayout.Containing(sector) is null
                || !sectors.TryAdd(sector, current = []))
                throw new CardFormatException($"无效或重复的扇区标记：{line}");
        }

        var image = CardImage.Unknown(LayoutForPartialDump(sectors.Keys.Last()));
        foreach (var (sector, blocks) in sectors)
        {
            if (blocks.Count != CardLayout.BlocksInSector(sector))
                throw new CardFormatException($"扇区 {sector} 的块数为 {blocks.Count}，应为 {CardLayout.BlocksInSector(sector)}。");
            for (var i = 0; i < blocks.Count; i++)
                image = image.WithBlock(CardLayout.FirstBlock(sector) + i, blocks[i]);
        }

        // Sectors absent from the file stay unknown.
        return image;
    }

    // MCT carries no card size. Assume 1K unless a higher sector appears; a last sector of 4 means a Mini dump.
    private static CardLayout LayoutForPartialDump(int lastSector) =>
        CardLayout.Containing(lastSector is < 16 and not 4 ? 15 : lastSector)!;

    private static byte[] EncodeEml(CardImage image)
    {
        if (!image.IsComplete)
            throw new CardFormatException("EML 不能表示未知字节，请另存为 MCT。");

        var text = new StringBuilder();
        for (var block = 0; block < image.Layout.BlockCount; block++)
            text.Append(BlockText.Format(image.GetBlock(block), " ")).Append("\r\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    private static byte[] EncodeMct(CardImage image)
    {
        var lines = new List<string>();
        for (var sector = 0; sector < image.Layout.SectorCount; sector++)
        {
            lines.Add($"{SectorHeader} {sector}");
            for (var i = 0; i < CardLayout.BlocksInSector(sector); i++)
                lines.Add(BlockText.Format(image.GetBlock(CardLayout.FirstBlock(sector) + i)));
        }

        return Encoding.ASCII.GetBytes(string.Join('\n', lines));
    }

    private static CardImage DecodeJson(ReadOnlySpan<byte> content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("blocks", out var blocksEl) || blocksEl.ValueKind != JsonValueKind.Object)
                throw new CardFormatException("JSON 缺少 blocks 对象。");

            var parsed = new SortedDictionary<int, byte?[]>();
            foreach (var prop in blocksEl.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var blockIndex) || blockIndex < 0)
                    throw new CardFormatException($"无效的块号：{prop.Name}");
                var hex = prop.Value.GetString() ?? throw new CardFormatException($"块 {blockIndex} 数据为空。");
                parsed[blockIndex] = BlockText.Parse(hex);
            }

            CardLayout? layout = null;
            if (root.TryGetProperty("Card", out var cardEl)
                && cardEl.TryGetProperty("Blocks", out var countEl)
                && countEl.TryGetInt32(out var blockCount))
                layout = CardLayout.FromByteLength((long)blockCount * CardLayout.BlockSize);

            if (layout is null)
            {
                if (parsed.Count == 0)
                    throw new CardFormatException("JSON 未包含任何块数据。");
                var maxBlock = parsed.Keys.Max();
                var sector = maxBlock < 128 ? maxBlock / 4 : 32 + (maxBlock - 128) / 16;
                layout = LayoutForPartialDump(sector);
            }

            var image = CardImage.Unknown(layout);
            foreach (var (blockIndex, bytes) in parsed)
            {
                if (blockIndex >= layout.BlockCount)
                    throw new CardFormatException($"块号 {blockIndex} 超出卡容量（{layout.BlockCount} 块）。");
                image = image.WithBlock(blockIndex, bytes);
            }

            return image;
        }
        catch (JsonException ex)
        {
            throw new CardFormatException($"JSON 解析失败：{ex.Message}");
        }
    }

    private static byte[] EncodeJson(CardImage image)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("Card");
            writer.WriteString("UID", BlockText.Format(image.GetBlock(0).AsSpan(0, 4).ToArray()));
            writer.WriteNumber("Blocks", image.Layout.BlockCount);
            writer.WriteEndObject();

            writer.WriteStartObject("blocks");
            for (var block = 0; block < image.Layout.BlockCount; block++)
                writer.WriteString(block.ToString(CultureInfo.InvariantCulture), BlockText.Format(image.GetBlock(block)));
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}
