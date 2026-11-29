using System.ComponentModel;
using System.Runtime.InteropServices;
using DiskInfoToolkit.Enums;
using DiskInfoToolkit.Enums.Interop;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Storage;

namespace Fantec.Hardware;

internal sealed class LhmBackend : IDisposable
{
    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMotherboardEnabled = true,
        IsMemoryEnabled = true,
        IsStorageEnabled = true,
        IsControllerEnabled = true
    };
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly PowerNotification _powerNotification;
    private readonly Dictionary<string, IControl> _owned = new(StringComparer.Ordinal);
    private Dictionary<string, ISensor> _controls = new(StringComparer.Ordinal);
    private BackendFan[] _fanDescriptions = [];
    private bool _suspended;
    private bool _disposed;
    private long _powerEpoch;
    private HardwareStorageSettings _storage = new(true, true, 10);
    private long? _lastStoragePoll;

    public LhmBackend(TimeProvider clock)
    {
        _clock = clock;
        _powerNotification = new PowerNotification(OnPowerChanged);
        try
        {
            lock (_gate)
                _computer.Open();
        }
        catch
        {
            _powerNotification.Dispose();
            _computer.Close();
            throw;
        }
    }

    public long PowerEpoch => Interlocked.Read(ref _powerEpoch);
    public bool Suspended => Volatile.Read(ref _suspended);

    public HardwareReply ConfigureStorage(HardwareStorageSettings settings)
    {
        if (settings.IntervalSeconds is < 1 or > 3600)
            throw new IOException("The storage update interval must be between 1 and 3600 seconds.");
        lock (_gate)
        {
            if (settings != _storage)
            {
                _storage = settings;
                _lastStoragePoll = null;
            }
            return new HardwareReply();
        }
    }

    public HardwareReply Read()
    {
        lock (_gate)
        {
            if (_suspended)
                return State(fans: _fanDescriptions, sensors: []);
            var parts = Flatten(_computer.Hardware).Where(Include).ToArray();
            var now = _clock.GetTimestamp();
            var pollStorage = _lastStoragePoll is not { } last ||
                _clock.GetElapsedTime(last, now) >= TimeSpan.FromSeconds(_storage.IntervalSeconds);
            foreach (var part in parts)
                if (part.HardwareType != HardwareType.Storage || pollStorage)
                    part.Update();
            if (pollStorage)
                _lastStoragePoll = now;
            var sensors = parts.SelectMany(part => part.Sensors).ToArray();
            var discovered = sensors.Where(sensor => sensor.SensorType == SensorType.Control && sensor.Control is not null)
                .DistinctBy(Id).ToDictionary(Id, StringComparer.Ordinal);
            foreach (var pair in _owned.ToArray())
                if (!discovered.TryGetValue(pair.Key, out var control) || !ReferenceEquals(control.Control, pair.Value))
                {
                    pair.Value.SetDefault();
                    _owned.Remove(pair.Key);
                }
            _controls = discovered;
            _fanDescriptions = FanControlNames.Resolve(
                discovered.Values.Select(sensor => new FanControlLabel(
                    Id(sensor), sensor.Hardware.Identifier.ToString(), sensor.Hardware.Name, sensor.Index,
                    sensor.Name, Group(sensor.Hardware))).ToArray(),
                sensors.Where(sensor => sensor.SensorType == SensorType.Fan).Select(sensor => new FanSpeedLabel(
                    Id(sensor), sensor.Hardware.Identifier.ToString(), sensor.Index, sensor.Name)).ToArray());
            var readings = sensors.Where(sensor => sensor.SensorType is SensorType.Temperature or SensorType.Fan)
                .DistinctBy(Id).Select(sensor => new SensorReading
                {
                    Id = Id(sensor),
                    Name = sensor.Name,
                    Group = Group(sensor.Hardware),
                    Kind = sensor.SensorType == SensorType.Fan ? SensorKind.FanSpeed : SensorKind.Temperature,
                    Value = Finite(sensor.Value)
                }).ToArray();
            return State(_fanDescriptions, readings);
        }
    }

    public HardwareReply SetDuty(string? fanId, double? duty)
    {
        lock (_gate)
        {
            if (_suspended)
                return State();
            if (fanId is null)
                throw new IOException("A fan ID is required.");
            if (!_controls.TryGetValue(fanId, out var sensor))
                return State();
            if (duty is null)
            {
                if (_owned.TryGetValue(fanId, out var owned))
                {
                    owned.SetDefault();
                    _owned.Remove(fanId);
                }
            }
            else
            {
                if (!double.IsFinite(duty.Value) || duty.Value is < 0 or > 100)
                    throw new IOException("Fan duty must be between 0 and 100 percent.");
                var control = sensor.Control;
                // Track the control before issuing the write so failure still goes through restoration.
                _owned[fanId] = control;
                var target = (float)Math.Clamp(duty.Value, control.MinSoftwareValue, control.MaxSoftwareValue);
                if (control.ControlMode != ControlMode.Software || control.SoftwareValue != target)
                    control.SetSoftware(target);
            }
            return State();
        }
    }

    public HardwareReply RecoverControls(string[] ids)
    {
        lock (_gate)
        {
            // Mark the known controls as owned so Dispose retries any failed firmware reset.
            foreach (var id in ids)
                if (_controls.TryGetValue(id, out var sensor)) _owned[id] = sensor.Control;
            RestoreOwned();
            return State();
        }
    }

    public HardwareReply Restore()
    {
        lock (_gate)
        {
            RestoreOwned();
            return State();
        }
    }

    public void Dispose()
    {
        _powerNotification.Dispose();
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            try { RestoreOwned(); }
            finally { _computer.Close(); }
        }
    }

    private void RestoreOwned()
    {
        List<Exception> failures = [];
        foreach (var pair in _owned.ToArray())
            try
            {
                pair.Value.SetDefault();
                _owned.Remove(pair.Key);
            }
            catch (Exception exception)
            {
                var name = _fanDescriptions.FirstOrDefault(fan => fan.Id == pair.Key)?.Name ?? pair.Key;
                failures.Add(new IOException($"Could not restore '{name}'.", exception));
            }
        if (failures.Count != 0)
            throw new AggregateException("One or more controls could not be restored.", failures);
    }

    private void OnPowerChanged(bool suspended)
    {
        Interlocked.Increment(ref _powerEpoch);
        lock (_gate)
        {
            _suspended = suspended;
            if (suspended)
                RestoreOwned();
            else
                _lastStoragePoll = null;
        }
    }

    private bool Include(IHardware part) => part is not StorageDevice disk ||
        _storage.Enabled && (!_storage.ExcludeUsb || !IsUsb(disk));

    private static bool IsUsb(StorageDevice disk) =>
        disk.Storage.BusType == StorageBusType.BusTypeUsb ||
        disk.Storage.StorageControllerType == StorageControllerType.UASP ||
        disk.Storage.Model?.Contains("USB Device", StringComparison.OrdinalIgnoreCase) == true;

    private HardwareReply State(BackendFan[]? fans = null, SensorReading[]? sensors = null)
    {
        var duties = new Dictionary<string, double?>(StringComparer.Ordinal);
        var effective = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var pair in _controls)
        {
            var software = _owned.TryGetValue(pair.Key, out var control) ? Finite(control.SoftwareValue) : null;
            duties.Add(pair.Key, software);
            var value = software ?? Finite(pair.Value.Value);
            if (value.HasValue)
                effective.Add(pair.Key, Math.Clamp(value.Value, 0, 100));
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

internal sealed class PowerNotification : IDisposable
{
    private readonly NotifyCallback _callback;
    private readonly nint _handle;

    public PowerNotification(Action<bool> onPowerChanged)
    {
        _callback = (_, type, _) =>
        {
            try
            {
                switch (type)
                {
                    case 4: onPowerChanged(true); break;  // PBT_APMSUSPEND
                    case 7 or 18: onPowerChanged(false); break;
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
            }
            return 0;
        };
        var subscription = new Subscription { Callback = _callback };
        const uint deviceNotifyCallback = 2;
        var error = PowerRegisterSuspendResumeNotification(deviceNotifyCallback, ref subscription, out _handle);
        if (error != 0)
            throw new Win32Exception((int)error);
    }

    public void Dispose()
    {
        PowerUnregisterSuspendResumeNotification(_handle);
        GC.KeepAlive(_callback);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint NotifyCallback(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription
    {
        public NotifyCallback Callback;
        public nint Context;
    }

    [DllImport("PowrProf.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref Subscription recipient,
        out nint registrationHandle);

    [DllImport("PowrProf.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(nint registrationHandle);
}
