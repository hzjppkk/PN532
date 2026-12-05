using System.Windows;
using PN532.Contracts;

namespace PN532.Shell.Modern;

/// <summary>Single-screen Fluent WPF shell.</summary>
public sealed class ModernShell : IShell
{
    public ShellInfo Info { get; } = new("modern", "新界面");

    public int Run(IAppHost host, string? startupProblem)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var styles = new ResourceDictionary
        {
            Source = new Uri("/PN532.Shell.Modern;component/Styles.xaml", UriKind.Relative),
        };
        app.Resources.MergedDictionaries.Add(styles);
        return app.Run(new MainWindow(host, startupProblem));
    }
}
