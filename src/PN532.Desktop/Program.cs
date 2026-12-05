using PN532.Desktop.Hosting;
using PN532.Platform;

namespace PN532.Desktop;

internal static class Program
{
    // Both WPF and WinForms shells require an STA thread.
    [STAThread]
    private static int Main()
    {
        var (settings, settingsProblem) = AppSettings.Load(AppSettings.DefaultPath);

        using var modules = new ModuleHost();
        modules.Initialize(ModuleCatalog.All, settings.DisabledModules.ToHashSet(StringComparer.Ordinal));

        var (shell, shellProblem) = ShellCatalog.Select(settings.Shell);
        var host = new AppHost(modules, settings, AppSettings.DefaultPath, ShellCatalog.All.Select(s => s.Info).ToList());
        var problem = string.Join("    ", new[] { settingsProblem, shellProblem }.OfType<string>());
        return shell.Run(host, problem.Length == 0 ? null : problem);
    }
}
