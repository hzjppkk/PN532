using PN532.Contracts;

namespace PN532.Platform.Serial;

public sealed class PortRegistry : IPortOwnership
{
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.OrdinalIgnoreCase);

    public IDisposable? TryAcquire(string port, string owner, out string? holder)
    {
        lock (_leases)
        {
            if (_leases.TryGetValue(port, out var held))
            {
                holder = held.Owner;
                return null;
            }

            holder = null;
            return _leases[port] = new Lease(this, port, owner);
        }
    }

    private sealed class Lease(PortRegistry registry, string port, string owner) : IDisposable
    {
        public string Owner => owner;

        public void Dispose()
        {
            lock (registry._leases)
            {
                // A stale lease must not release a later owner.
                if (registry._leases.GetValueOrDefault(port) == this)
                    registry._leases.Remove(port);
            }
        }
    }
}
