using PN532.Core.Cards;

namespace PN532.Platform;

/// <summary>Persists deduplicated 12-hex MIFARE Classic keys under %LOCALAPPDATA%\PN532\keys.txt.</summary>
public sealed class KeyStore(string? path = null)
{
    public static readonly IReadOnlyList<string> DefaultKeys =
    [
        "FFFFFFFFFFFF",
        "A0A1A2A3A4A5",
        "D3F7D3F7D3F7",
        "000000000000",
        "B0B1B2B3B4B5",
        "4D3A99C351DD",
        "1A982C7E459A",
        "AABBCCDDEEFF",
    ];

    public string FilePath { get; } = path ?? DefaultPath;

    private static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PN532", "keys.txt");

    public IReadOnlyList<string> Load()
    {
        if (!File.Exists(FilePath))
            return [.. DefaultKeys];

        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in File.ReadLines(FilePath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (IsValidKey(line))
            {
                var upper = line.ToUpperInvariant();
                if (seen.Add(upper))
                    keys.Add(upper);
            }
        }

        return keys.Count > 0 ? keys : [.. DefaultKeys];
    }

    public IReadOnlyList<string> MergeAndSave(IEnumerable<string> hexKeys)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var existing in Load())
        {
            if (seen.Add(existing))
                merged.Add(existing);
        }

        foreach (var raw in hexKeys)
        {
            var key = raw.Trim();
            if (IsValidKey(key))
            {
                var upper = key.ToUpperInvariant();
                if (seen.Add(upper))
                    merged.Add(upper);
            }
        }

        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = FilePath + ".tmp";
        File.WriteAllLines(temp, merged);
        File.Move(temp, FilePath, overwrite: true);
        return merged;
    }

    public (IReadOnlyList<string> Keys, int AddedCount) ImportFile(string dictPath)
    {
        var before = Load();
        var incoming = new List<string>();
        foreach (var raw in File.ReadLines(dictPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (IsValidKey(line))
                incoming.Add(line);
        }

        var merged = MergeAndSave(incoming);
        return (merged, merged.Count - before.Count);
    }

    public static IReadOnlyList<string> ExtractKeys(CardImage image)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Span<byte> buf = stackalloc byte[6];

        for (var sector = 0; sector < image.Layout.SectorCount; sector++)
        {
            var trailer = image.GetBlock(CardLayout.TrailerBlock(sector));
            AddIfComplete(trailer.AsSpan(0, 6), buf, seen, result);
            AddIfComplete(trailer.AsSpan(10, 6), buf, seen, result);
        }

        return result;

        static void AddIfComplete(ReadOnlySpan<byte?> slice, Span<byte> target, HashSet<string> seen, List<string> list)
        {
            for (var i = 0; i < 6; i++)
            {
                if (!slice[i].HasValue)
                    return;
                target[i] = slice[i]!.Value;
            }

            var hex = Convert.ToHexString(target);
            if (seen.Add(hex))
                list.Add(hex);
        }
    }

    private static bool IsValidKey(string value) => value.Length == 12 && value.All(char.IsAsciiHexDigit);

    public static IReadOnlyList<string> LoadCommunityKeys()
    {
        var asm = typeof(KeyStore).Assembly;
        var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("community_keys.txt", StringComparison.Ordinal));
        if (resName is null)
            return [.. DefaultKeys];

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream is null)
            return [.. DefaultKeys];

        using var reader = new StreamReader(stream);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (IsValidKey(line))
            {
                var upper = line.ToUpperInvariant();
                if (seen.Add(upper))
                    list.Add(upper);
            }
        }

        return list;
    }
}
