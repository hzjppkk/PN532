using PN532.Contracts;
using PN532.Platform.Serial;

namespace PN532.Desktop.Hosting;

/// <summary>Registers explicitly listed modules in dependency order and keeps their services.</summary>
public sealed class ModuleHost : IDisposable
{
    private readonly Dictionary<Type, object> _services = [];
    private readonly List<ModuleState> _states = [];

    public DocumentWorkspace Workspace { get; } = new();
    public IAccountState Account { get; } = new AnonymousAccount();
    public IPortOwnership Ports { get; } = new PortRegistry();
    public IReadOnlyList<ModuleState> States => _states;

    public T? GetService<T>() where T : class => _services.GetValueOrDefault(typeof(T)) as T;

    public bool IsLoaded(string moduleId) =>
        _states.Any(s => s.Descriptor.Id == moduleId && s.Status == ModuleStatus.Loaded);

    /// <summary>Releases device sessions and other disposable services.</summary>
    public void Dispose()
    {
        foreach (var service in _services.Values.OfType<IDisposable>())
            service.Dispose();
    }

    public void Initialize(IEnumerable<IModule> modules, IReadOnlySet<string> disabled)
    {
        var pending = modules.ToList();
        var resolved = new Dictionary<string, ModuleStatus>(StringComparer.Ordinal);
        var known = pending.Select(m => m.Descriptor.Id).ToHashSet(StringComparer.Ordinal);

        // Repeat passes until no module can be resolved; leftovers are part of a dependency cycle.
        bool progressed;
        do
        {
            progressed = false;
            foreach (var module in pending.ToList())
            {
                var d = module.Descriptor;
                if (disabled.Contains(d.Id))
                {
                    Resolve(module, ModuleStatus.Disabled, null);
                    continue;
                }

                var missing = d.Dependencies.FirstOrDefault(id => !known.Contains(id) || disabled.Contains(id));
                if (missing is not null)
                {
                    Resolve(module, ModuleStatus.DependencyUnavailable, missing);
                    continue;
                }

                if (!d.Dependencies.All(resolved.ContainsKey))
                    continue;

                var failedDependency = d.Dependencies.FirstOrDefault(id => resolved[id] != ModuleStatus.Loaded);
                if (failedDependency is not null)
                {
                    Resolve(module, ModuleStatus.DependencyUnavailable, failedDependency);
                    continue;
                }

                var context = new Context(this);
                try
                {
                    module.Register(context);
                    foreach (var (type, service) in context.Services)
                        _services.Add(type, service);
                    Resolve(module, ModuleStatus.Loaded, null);
                }
                catch (Exception ex)
                {
                    Resolve(module, ModuleStatus.Failed, ex.Message);
                }
            }
        }
        while (progressed && pending.Count > 0);

        foreach (var module in pending)
            _states.Add(new ModuleState(module.Descriptor, ModuleStatus.DependencyUnavailable, "cycle"));

        void Resolve(IModule module, ModuleStatus status, string? detail)
        {
            resolved[module.Descriptor.Id] = status;
            _states.Add(new ModuleState(module.Descriptor, status, detail));
            pending.Remove(module);
            progressed = true;
        }
    }

    private sealed class Context(ModuleHost host) : IModuleContext
    {
        public IDocumentWorkspace Workspace => host.Workspace;
        public IAccountState Account => host.Account;
        public IPortOwnership Ports => host.Ports;
        public Dictionary<Type, object> Services { get; } = [];

        public void AddService<T>(T service) where T : class
        {
            ArgumentNullException.ThrowIfNull(service);
            if (host._services.ContainsKey(typeof(T)) || !Services.TryAdd(typeof(T), service))
                throw new InvalidOperationException($"Service {typeof(T).Name} is already registered.");
        }
    }
}
