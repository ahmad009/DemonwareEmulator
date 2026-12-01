using System.Collections.Concurrent;

namespace Demonware.Core.Monitoring;

public sealed record ListenerStatus(
    string Name,
    string Protocol,
    int Port,
    bool Listening,
    string Details,
    DateTimeOffset UpdatedAt
);

/// <summary>In-process listener state exposed to the local admin dashboard.</summary>
public sealed class ServiceHealthRegistry
{
    private readonly ConcurrentDictionary<string, ListenerStatus> _listeners = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string name, string protocol, int port, bool listening, string details = "") =>
        _listeners[name] = new(name, protocol, port, listening, details, DateTimeOffset.UtcNow);

    public ListenerStatus[] Snapshot() =>
        _listeners.Values.OrderBy(x => x.Port).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
}
