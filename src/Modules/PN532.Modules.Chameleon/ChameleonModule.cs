using PN532.Contracts;
using PN532.Platform.Serial;

namespace PN532.Modules.Chameleon;

/// <summary>Chameleon GP emulation module entry; shares the PCR532 port with the reader role.</summary>
public sealed class ChameleonModule(ISerialPorts? ports = null) : IModule
{
    public ModuleDescriptor Descriptor { get; } = new("chameleon", "变色龙", new Version(0, 2), []);

    public void Register(IModuleContext context)
    {
        var serial = ports ?? new WindowsSerialPorts();
        context.AddService<IChameleonService>(new ChameleonService(serial, context.Ports));
        context.AddService<IUltraService>(new UltraService(serial, context.Ports));
    }
}
