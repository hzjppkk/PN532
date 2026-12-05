namespace PN532.Contracts;

/// <summary>Stable identity of a feature module, checked by the host before initialization.</summary>
/// <param name="Id">Lowercase, stable across versions; used as the configuration key.</param>
/// <param name="Dependencies">Ids of modules that must be loaded first.</param>
public sealed record ModuleDescriptor(string Id, string DisplayName, Version Version, IReadOnlyList<string> Dependencies);

/// <summary>Entry point of a feature module. Modules carry no UI; shells present their services.</summary>
public interface IModule
{
    ModuleDescriptor Descriptor { get; }

    /// <summary>Registers services; throwing discards everything registered through this context.</summary>
    void Register(IModuleContext context);
}

/// <summary>Registration surface and shared state the host hands to one module.</summary>
public interface IModuleContext
{
    IDocumentWorkspace Workspace { get; }
    IAccountState Account { get; }
    IPortOwnership Ports { get; }

    /// <summary>Publishes a service by its contract type; one implementation per type across all modules.</summary>
    void AddService<T>(T service) where T : class;
}

public enum ModuleStatus { Loaded, Disabled, DependencyUnavailable, Failed }

public sealed record ModuleState(ModuleDescriptor Descriptor, ModuleStatus Status, string? Detail);
