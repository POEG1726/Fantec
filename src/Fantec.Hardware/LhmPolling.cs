using Fantec.Hardware.Transport;
using LibreHardwareMonitor.Hardware;

namespace Fantec.Hardware;

internal sealed class LhmPolling(TimeProvider clock, HardwarePollSettings settings)
{
    private readonly Dictionary<string, long> lastUpdate = new(StringComparer.Ordinal);
    private readonly ControlPolling controls = new(clock);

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

    public void ObserveControls(IEnumerable<string> active) => controls.Observe(active);

    public bool ShouldUpdate(IHardware hardware, bool force)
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
                    !controls.NeedsFastPolling(prefix))
                    return false;
            }
        }

        lastUpdate[id] = now;
        return true;
    }
}
