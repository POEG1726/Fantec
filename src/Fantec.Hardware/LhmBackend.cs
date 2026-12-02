using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Storage;
using StorageBusType = DiskInfoToolkit.Devices.StorageBusType;

namespace Fantec.Hardware;

internal sealed class LhmBackend : IDisposable
{
    private readonly Computer _computer = new();
    // Memory reads every DIMM's SPD over SMBus, about 0.6 s per module (3.6 s with four DDR5 sticks).
    // It opens on its own thread so the fans and the other sensors are ready first.
    private readonly Computer _memory = new();
    private readonly object _memoryGate = new();
    private bool? _memoryWanted;
    private int _memoryChanges;
    private readonly LhmPolling _polling;
    private readonly Dictionary<string, IControl> _owned = new(StringComparer.Ordinal);
    private Dictionary<string, ISensor> _controls = new(StringComparer.Ordinal);

    public LhmBackend(TimeProvider clock, HardwarePollSettings polling)
    {
        _polling = new LhmPolling(clock, polling);
        StorageDevice.ExcludeUsbDevices = polling.ExcludeUsbStorage;
        _memory.Open();
        ApplyGroups();
        _computer.Open();
    }

    public HardwareReply ConfigurePolling(HardwarePollSettings settings)
    {
        foreach (var (id, control) in _owned.ToArray())
        {
            if (!_controls.TryGetValue(id, out var sensor) || !IsDisabled(sensor.Hardware, settings))
                continue;
            control.SetDefault();
            _owned.Remove(id);
        }
        StorageDevice.ExcludeUsbDevices = settings.ExcludeUsbStorage;
        _polling.Configure(settings);
        ApplyGroups();
        return State();
    }

    public HardwareReply Read(bool force = false, bool forSnapshot = false)
    {
        // Skip memory while its thread is opening it, instead of waiting.
        var memory = Monitor.TryEnter(_memoryGate);
        try
        {
            var hardware = memory ? _computer.Hardware.Concat(_memory.Hardware) : _computer.Hardware;
            return Read(hardware, force, forSnapshot) with { SensorsPending = !memory || Volatile.Read(ref _memoryChanges) > 0 };
        }
        finally
        {
            if (memory) Monitor.Exit(_memoryGate);
        }
    }

    private HardwareReply Read(IEnumerable<IHardware> hardware, bool force, bool forSnapshot)
    {
        var parts = Flatten(hardware).Where(Include).ToArray();
        var active = _owned.Keys.ToArray();
        foreach (var part in parts)
            if (_polling.ShouldUpdate(part.Identifier.ToString(), part.HardwareType == HardwareType.Storage, force, forSnapshot, active))
                part.Update();
        var sensors = parts.Where(part => !IsDisabled(part, _polling.Settings)).SelectMany(part => part.Sensors)
            .DistinctBy(Id).ToArray();
        var discovered = sensors.Where(sensor => sensor.SensorType == SensorType.Control && sensor.Control is not null && HasPwmRegister(sensor))
            .ToDictionary(Id, StringComparer.Ordinal);
        foreach (var pair in _owned.ToArray())
            if (!discovered.TryGetValue(pair.Key, out var control) || !ReferenceEquals(control.Control, pair.Value))
            {
                pair.Value.SetDefault();
                _owned.Remove(pair.Key);
            }
        _controls = discovered;
        var fans = FanControlNames.Resolve(
            discovered.Values.Select(sensor => new FanControlLabel(
                Id(sensor), sensor.Hardware.Identifier.ToString(), sensor.Hardware.Name, sensor.Index,
                sensor.Name, Group(sensor.Hardware))).ToArray(),
            sensors.Where(sensor => sensor.SensorType == SensorType.Fan).Select(sensor => new FanSpeedLabel(
                Id(sensor), sensor.Hardware.Identifier.ToString(), sensor.Index, sensor.Name)).ToArray());
        var liveSensors = sensors.Where(sensor => sensor.SensorType == SensorType.Fan ||
                sensor.SensorType == SensorType.Temperature && !SensorNames.IsTemperatureMetadata(sensor.Name,
                    sensor.Hardware is StorageDevice disk && disk.Storage.BusType == StorageBusType.Nvme)).ToArray();
        var names = SensorNames.FormatHardwareNames(liveSensors.Select(sensor => new HardwareSensorLabel(
            Id(sensor), sensor.Hardware.Identifier.ToString(), sensor.Hardware.Name, sensor.Name,
            sensor.SensorType == SensorType.Temperature && sensor.Hardware is StorageDevice)));
        var readings = liveSensors
            .Select(sensor => new SensorReading
            {
                Id = Id(sensor),
                Name = names[Id(sensor)],
                Group = Group(sensor.Hardware),
                Kind = sensor.SensorType == SensorType.Fan ? SensorKind.FanSpeed : SensorKind.Temperature,
                Value = Finite(sensor.Value)
            }).ToArray();
        var oldestAge = _polling.OldestNonStorageAge(parts.Where(part => part.HardwareType != HardwareType.Storage &&
            !IsDisabled(part, _polling.Settings)).Select(part => part.Identifier.ToString()));
        return State(fans, readings) with { OldestNonStorageAgeSeconds = oldestAge };
    }

    public HardwareReply SetDuty(string? fanId, double? duty)
    {
        if (fanId is null || !_controls.TryGetValue(fanId, out var sensor))
            return State();
        var control = sensor.Control;
        if (duty is null)
        {
            // LibreHardwareMonitor hands the header back to the firmware setting it saved before the first write.
            if (_owned.Remove(fanId))
                control.SetDefault();
        }
        else
        {
            _owned[fanId] = control;
            control.SetSoftware((float)Math.Clamp(duty.Value, control.MinSoftwareValue, control.MaxSoftwareValue));
        }
        return State();
    }

    public HardwareReply Restore()
    {
        foreach (var control in _owned.Values)
            control.SetDefault();
        _owned.Clear();
        return State();
    }

    public void Dispose()
    {
        try { Restore(); }
        finally
        {
            _computer.Close();
            lock (_memoryGate) _memory.Close();
        }
    }

    private bool Include(IHardware part) => part is not StorageDevice disk ||
        !_polling.Settings.ExcludeUsbStorage || !disk.Storage.IsUsbConnected;

    private static bool IsDisabled(IHardware part, HardwarePollSettings settings) =>
        settings.DisabledGroups.Contains(Group(part), StringComparer.OrdinalIgnoreCase);

    // Nuvoton NCT668x chips report more control sensors than they have PWM registers for.
    private static bool HasPwmRegister(ISensor sensor)
    {
        var identifier = sensor.Hardware.Identifier.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries);
        return identifier switch
        {
            ["lpc", "nct6687dr", _] => sensor.Index is >= 0 and <= 3 or >= 9 and <= 15,
            ["lpc", "nct6683d" or "nct6686d" or "nct6687d", _] => sensor.Index is >= 0 and <= 7,
            _ => true
        };
    }

    private void ApplyGroups()
    {
        bool Enabled(string group) => !_polling.Settings.DisabledGroups.Contains(group, StringComparer.OrdinalIgnoreCase);
        _computer.IsCpuEnabled = Enabled("CPU");
        _computer.IsGpuEnabled = Enabled("GPU");
        _computer.IsMotherboardEnabled = Enabled("Motherboard");
        _computer.IsStorageEnabled = Enabled("Storage");
        _computer.IsControllerEnabled = Enabled("Liquid cooling");

        var memory = Enabled("Memory");
        if (_memoryWanted == memory) return;
        _memoryWanted = memory;
        Interlocked.Increment(ref _memoryChanges);
        Task.Run(() =>
        {
            try
            {
                // Apply the latest choice: two quick changes may run in either order.
                lock (_memoryGate) _memory.IsMemoryEnabled = _memoryWanted == true;
            }
            catch (Exception) { }      // memory sensors are then missing, the rest keeps working
            finally { Interlocked.Decrement(ref _memoryChanges); }
        });
    }

    private HardwareReply State(BackendFan[]? fans = null, SensorReading[]? sensors = null)
    {
        var duties = new Dictionary<string, double?>(StringComparer.Ordinal);
        var effective = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var pair in _controls)
        {
            duties.Add(pair.Key, _owned.TryGetValue(pair.Key, out var control) ? Finite(control.SoftwareValue) : null);
            if (Finite(pair.Value.Value) is { } value)
                effective.Add(pair.Key, Math.Clamp(value, 0, 100));
        }
        return new HardwareReply(fans, sensors, duties, effective);
    }

    private static string Id(ISensor sensor) => sensor.Identifier.ToString();

    private static double? Finite(float? value) => value is float number && float.IsFinite(number) ? number : null;

    private static IEnumerable<IHardware> Flatten(IEnumerable<IHardware> parts)
    {
        foreach (var part in parts)
        {
            yield return part;
            foreach (var child in Flatten(part.SubHardware))
                yield return child;
        }
    }

    private static string Group(IHardware part) => part.HardwareType switch
    {
        HardwareType.Cpu => "CPU",
        HardwareType.GpuAmd or HardwareType.GpuIntel or HardwareType.GpuNvidia => "GPU",
        HardwareType.Memory => "Memory",
        HardwareType.Storage => "Storage",
        HardwareType.Cooler => "Liquid cooling",
        _ => part.Parent is { } parent ? Group(parent) : "Motherboard"
    };
}
