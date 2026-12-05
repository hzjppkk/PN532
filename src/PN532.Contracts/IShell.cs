namespace PN532.Contracts;

/// <summary>What a shell can see of the running application.</summary>
public interface IAppHost
{
    IDocumentWorkspace Workspace { get; }
    IAccountState Account { get; }
    IReadOnlyList<ModuleState> Modules { get; }

    /// <summary>Shells available in this build, for a "switch UI" command.</summary>
    IReadOnlyList<ShellInfo> Shells { get; }

    /// <summary>Null when the providing module is disabled or failed; shells then hide the related entries.</summary>
    T? GetService<T>() where T : class;

    bool IsLoaded(string moduleId);

    /// <summary>Persists the shell to use; takes effect at the next start.</summary>
    void SelectShellForNextStart(string shellId);
}

public sealed record ShellInfo(string Id, string DisplayName);

/// <summary>A complete user interface over the same modules and workspace, chosen at startup.</summary>
public interface IShell
{
    ShellInfo Info { get; }

    /// <summary>Runs the UI message loop on the calling STA thread until the shell closes.</summary>
    /// <param name="startupProblem">Non-fatal startup diagnostic to show, such as damaged settings.</param>
    int Run(IAppHost host, string? startupProblem);
}
