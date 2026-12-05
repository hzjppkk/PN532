using PN532.Contracts;
#if CHAMELEON
using PN532.Modules.Chameleon;
#endif
using PN532.Modules.Reader;

namespace PN532.Desktop.Hosting;

/// <summary>Modules built into this release. Login is added at M5 (docs/archive/rewrite-plan.md).</summary>
public static class ModuleCatalog
{
    private static readonly WindowsBlePorts SharedPorts = new();

    public static IReadOnlyList<IModule> All { get; } =
    [
#if CHAMELEON
        new ReaderModule(SharedPorts, leaveEmulation: true),
        new ChameleonModule(SharedPorts),
#else
        new ReaderModule(SharedPorts),
#endif
    ];
}
