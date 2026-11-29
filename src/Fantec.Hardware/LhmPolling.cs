using Fantec.Hardware.Transport;
using LibreHardwareMonitor.Hardware;

namespace Fantec.Hardware;

internal sealed class LhmPolling(TimeProvider clock, HardwarePollSettings settings)
{
    private readonly Dictionary<string, long> lastUpdate = new(StringComparer.Ordinal);

    public HardwarePollSettings Settings { get; private set; } = settings;

    public void Configure(Computer computer, HardwarePollSettings settings, bool keepMotherboardForRecovery = false)
    {
        if (!Settings.DisabledGroups.SequenceEqual(settings.DisabledGroups, StringComparer.OrdinalIgnoreCase))
            lastUpdate.Clear();
        Settings = settings;
        ApplyGroups(computer, keepMotherboardForRecovery);
    }

    public void ApplyGroups(Computer computer, bool keepMotherboardForRecovery = false)
    {
        bool Enabled(string group) => !Settings.DisabledGroups.Contains(group, StringComparer.OrdinalIgnoreCase);
        computer.IsCpuEnabled = Enabled("CPU");
        computer.IsGpuEnabled = Enabled("GPU");
        computer.IsMotherboardEnabled = keepMotherboardForRecovery || Enabled("Motherboard");
        computer.IsMemoryEnabled = Enabled("Memory");
        computer.IsStorageEnabled = Enabled("Storage");
        computer.IsControllerEnabled = Enabled("Liquid cooling");
    }

    public bool ShouldUpdate(IHardware hardware, bool force, IEnumerable<string> activeControlIds)
    {
        var id = hardware.Identifier.ToString();
        var now = clock.GetTimestamp();
        if (lastUpdate.TryGetValue(id, out var previous))
        {
            if (hardware.HardwareType == HardwareType.Storage)
            {
                if (clock.GetElapsedTime(previous, now).TotalSeconds < Settings.StorageIntervalSeconds)
                    return false;
            }
            else if (!force && Settings.FastSensorIds is { } needed &&
                clock.GetElapsedTime(previous, now).TotalSeconds < Settings.IdleIntervalSeconds)
            {
                var prefix = id + "/";
                if (!needed.Any(sensor => sensor.StartsWith(prefix, StringComparison.Ordinal)) &&
                    !activeControlIds.Any(control => control.StartsWith(prefix, StringComparison.Ordinal)))
                    return false;
            }
        }

        lastUpdate[id] = now;
        return true;
    }
}
