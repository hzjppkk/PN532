using System.Text.Json;

namespace PN532.Platform;

/// <summary>Application settings stored as JSON; module changes apply at the next start.</summary>
public sealed record AppSettings
{
    public IReadOnlyList<string> DisabledModules { get; init; } = [];

    /// <summary>Shell id: "modern" (new WPF UI) or "classic" (original layout). Applies at the next start.</summary>
    public string Shell { get; init; } = "modern";

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PN532", "settings.json");

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>A missing file yields defaults silently; a damaged one yields defaults plus a diagnostic.</summary>
    public static (AppSettings Settings, string? Problem) Load(string path)
    {
        if (!File.Exists(path))
            return (new AppSettings(), null);

        try
        {
            // ReadAllText strips a UTF-8 BOM, which hand-edited files often carry and the byte overload rejects.
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options);
            return settings?.DisabledModules is null || settings.Shell is null
                ? (new AppSettings(), $"配置内容无效，已使用默认值：{path}")
                : (settings, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (new AppSettings(), $"配置读取失败，已使用默认值：{ex.Message}");
        }
    }

    /// <summary>Writes through a temporary file so a failed save leaves the previous settings intact.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, Options));
        File.Move(temp, path, overwrite: true);
    }
}
