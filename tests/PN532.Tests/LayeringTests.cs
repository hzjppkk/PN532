using System.Reflection;
using PN532.Modules.Chameleon;
using PN532.Modules.Reader;
using PN532.Presentation;

namespace PN532.Tests;

[TestClass]
public sealed class LayeringTests
{
    private static readonly string[] UiAssemblies =
        ["PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms"];

    // Keeps feature logic usable from every shell: a UI reference here would tie a module to one UI.
    [TestMethod]
    public void ModulesAndPresentationDoNotReferenceUiFrameworks()
    {
        foreach (var assembly in new[] { typeof(ReaderModule).Assembly, typeof(ChameleonModule).Assembly, typeof(HostText).Assembly })
        {
            var ui = assembly.GetReferencedAssemblies().Select(a => a.Name).Intersect(UiAssemblies).ToArray();
            Assert.IsEmpty(ui, $"{assembly.GetName().Name} references {string.Join(", ", ui)}");
        }
    }

    [TestMethod]
    public void ModulesDoNotReferenceEachOtherOrShells()
    {
        foreach (var assembly in new[] { typeof(ReaderModule).Assembly, typeof(ChameleonModule).Assembly })
        {
            var names = assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();
            var own = assembly.GetName().Name;
            Assert.IsFalse(names.Any(n => n != own && (n.StartsWith("PN532.Modules.") || n.StartsWith("PN532.Shell."))),
                $"{own} references {string.Join(", ", names)}");
        }
    }
}
