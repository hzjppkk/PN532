using PN532.Contracts;
using PN532.Shell.Modern;

namespace PN532.Desktop.Hosting;

/// <summary>Shells built into this release; the first is the default.</summary>
public static class ShellCatalog
{
    public static IReadOnlyList<IShell> All { get; } = [new ModernShell()];

    /// <summary>Falls back to the default shell when the configured id is unknown.</summary>
    public static (IShell Shell, string? Problem) Select(string id) =>
        All.FirstOrDefault(s => s.Info.Id == id) is { } shell
            ? (shell, null)
            : (All[0], $"未知界面“{id}”，已使用{All[0].Info.DisplayName}");
}
