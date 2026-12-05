using PN532.Contracts;
using PN532.Platform.Serial;

namespace PN532.Modules.Reader;

/// <summary>PN532/PCR532 reader module entry.</summary>
/// <param name="leaveEmulation">For units that also have the Chameleon role (docs/findings.md section 2).</param>
public sealed class ReaderModule(ISerialPorts? ports = null, bool leaveEmulation = false) : IModule
{
    public ModuleDescriptor Descriptor { get; } = new("reader", "读卡器", new Version(0, 2), []);

    public void Register(IModuleContext context) =>
        context.AddService<IReaderService>(new ReaderService(ports ?? new WindowsSerialPorts(), context.Ports, leaveEmulation));
}
