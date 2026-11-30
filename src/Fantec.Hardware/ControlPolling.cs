namespace Fantec.Hardware;

internal sealed class ControlPolling(TimeProvider clock)
{
    private static readonly TimeSpan ReleaseWindow = TimeSpan.FromSeconds(15);
    private HashSet<string> _active = new(StringComparer.Ordinal);
    private HashSet<string> _next = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _released = new(StringComparer.Ordinal);

    public void Observe(IEnumerable<string> active)
    {
        _next.Clear();
        _next.UnionWith(active);
        var now = clock.GetTimestamp();
        foreach (var id in _active)
            if (!_next.Contains(id))
                _released[id] = now;
        foreach (var (id, timestamp) in _released)
            if (_next.Contains(id) || clock.GetElapsedTime(timestamp, now) >= ReleaseWindow)
                _released.Remove(id);
        (_active, _next) = (_next, _active);
    }

    public bool NeedsFastPolling(string hardwarePrefix) =>
        _active.Any(id => id.StartsWith(hardwarePrefix, StringComparison.Ordinal)) ||
        _released.Keys.Any(id => id.StartsWith(hardwarePrefix, StringComparison.Ordinal));
}
