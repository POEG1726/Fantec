using Fantec.Hardware.Transport;

namespace Fantec.Hardware;

internal sealed class LhmPolling(TimeProvider clock, HardwarePollSettings settings)
{
    private readonly Dictionary<string, long> lastUpdate = new(StringComparer.Ordinal);

    public HardwarePollSettings Settings { get; private set; } = settings;

    public void Configure(HardwarePollSettings settings)
    {
        if (!Settings.DisabledGroups.SequenceEqual(settings.DisabledGroups, StringComparer.OrdinalIgnoreCase))
            lastUpdate.Clear();
        Settings = settings;
    }

    public double? OldestNonStorageAge(IEnumerable<string> ids)
    {
        var now = clock.GetTimestamp();
        return ids.Select(id => (double?)clock.GetElapsedTime(lastUpdate[id], now).TotalSeconds).Max();
    }

    public bool ShouldUpdate(string id, bool storage, bool force, bool snapshot, IReadOnlyList<string> active)
    {
        var now = clock.GetTimestamp();
        if (lastUpdate.TryGetValue(id, out var previous))
        {
            var age = clock.GetElapsedTime(previous, now).TotalSeconds;
            if (storage)
            {
                if (age < Settings.StorageIntervalSeconds)
                    return false;
            }
            else if (!force && Settings.FastSensorIds is { } needed && age < Settings.IdleIntervalSeconds &&
                (!snapshot || age <= 1))
            {
                var prefix = id + "/";
                if (!needed.Any(sensor => sensor.StartsWith(prefix, StringComparison.Ordinal)) &&
                    !active.Any(control => control.StartsWith(prefix, StringComparison.Ordinal)))
                    return false;
            }
        }

        lastUpdate[id] = now;
        return true;
    }
}
