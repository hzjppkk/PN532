using PN532.Contracts;
using PN532.Platform;

namespace PN532.Desktop.Hosting;

/// <summary>Exposes the module host and settings to the selected shell.</summary>
public sealed class AppHost(ModuleHost modules, AppSettings settings, string settingsPath, IReadOnlyList<ShellInfo> shells) : IAppHost
{
    private AppSettings _settings = settings;

    public IDocumentWorkspace Workspace => modules.Workspace;
    public IAccountState Account => modules.Account;
    public IReadOnlyList<ModuleState> Modules => modules.States;
    public IReadOnlyList<ShellInfo> Shells => shells;

    public T? GetService<T>() where T : class => modules.GetService<T>();

    public bool IsLoaded(string moduleId) => modules.IsLoaded(moduleId);

    public void SelectShellForNextStart(string shellId)
    {
        if (shells.All(s => s.Id != shellId))
            throw new ArgumentException($"Unknown shell '{shellId}'.", nameof(shellId));
        _settings = _settings with { Shell = shellId };
        _settings.Save(settingsPath);
    }
}
