using System.ComponentModel;
using System.Runtime.InteropServices;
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
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly LhmPolling _polling;
    private readonly NctFanJournal? _journal;
    private readonly HashSet<string> _retainIds;
    private readonly PowerNotification _powerNotification;
    private readonly Dictionary<string, IControl> _owned = new(StringComparer.Ordinal);
    private readonly Dictionary<IHardware, LhmNctFanDevice?> _devices = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, NctFanSession> _nct = new(StringComparer.Ordinal);
    private readonly HashSet<string> _blocked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];
    private Dictionary<string, ISensor> _controls = new(StringComparer.Ordinal);
    private BackendFan[] _fanDescriptions = [];
    private bool _suspended;
    private bool _disposed;
    private long _powerEpoch;

    public LhmBackend(TimeProvider clock, string dataDirectory, HardwarePollSettings polling, IReadOnlyList<string> retainIds)
    {
        _clock = clock;
        _polling = new LhmPolling(clock, polling);
        _retainIds = retainIds.ToHashSet(StringComparer.Ordinal);
        try { _journal = new NctFanJournal(dataDirectory, WindowsBootIdentity.Get()); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            WarnOnce("nct-journal", $"Nuvoton fan controls are read-only because restore persistence is unavailable. {exception.Message}");
        }
        StorageDevice.ExcludeUsbDevices = polling.ExcludeUsbStorage;
        ApplyGroups();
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

    public HardwareReply ConfigurePolling(HardwarePollSettings settings)
    {
        if (settings.StorageIntervalSeconds is < 1 or > 3600 || settings.IdleIntervalSeconds is < 1 or > 3600)
            throw new FanControlException("Hardware polling intervals must be between 1 and 3600 seconds.");
        lock (_gate)
        {
            foreach (var (id, control) in _owned.ToArray())
            {
                if (!_controls.TryGetValue(id, out var sensor) || !IsDisabled(sensor.Hardware, settings))
                    continue;
                control.SetDefault();
                _owned.Remove(id);
            }
            if (settings.DisabledGroups.Contains("Motherboard", StringComparer.OrdinalIgnoreCase))
            {
                _retainIds.Clear();
                foreach (var session in _nct.Values)
                    TryRelease(session);
            }
            StorageDevice.ExcludeUsbDevices = settings.ExcludeUsbStorage;
            _polling.Configure(settings);
            ApplyGroups();
            return State();
        }
    }

    public HardwareReply Read(bool force = false, bool forSnapshot = false, bool includeTelemetry = false)
    {
        lock (_gate)
        {
            if (_suspended)
                return State(fans: _fanDescriptions, sensors: []);
            var parts = Flatten(_computer.Hardware).Where(Include).ToArray();
            var active = _owned.Keys.Concat(_nct.Values.Where(session => session.AppliedDuty is not null)
                .Select(session => session.Id)).ToArray();
            foreach (var part in parts)
                if (_polling.ShouldUpdate(part.Identifier.ToString(), part.HardwareType == HardwareType.Storage, force, forSnapshot, active))
                    part.Update();
            DiscoverNctDevices(parts);
            var sensors = parts.Where(part => !IsDisabled(part, _polling.Settings)).SelectMany(part => part.Sensors)
                .DistinctBy(Id).ToArray();
            _blocked.Clear();
            var discovered = sensors.Where(sensor => sensor.SensorType == SensorType.Control && sensor.Control is not null)
                .Where(MappableControl).ToDictionary(Id, StringComparer.Ordinal);
            foreach (var pair in _owned.ToArray())
                if (!discovered.TryGetValue(pair.Key, out var control) || !ReferenceEquals(control.Control, pair.Value))
                {
                    pair.Value.SetDefault();
                    _owned.Remove(pair.Key);
                }
            _controls = discovered;
            RecoverOrphans();
            foreach (var (id, session) in _nct)
            {
                var observation = discovered.TryGetValue(id, out var current) ? Finite(current.Value) : null;
                if (session.Observe(observation) is { } warning)
                    _warnings.Add(warning);
            }
            if (!HasPendingRestore && _polling.Settings.DisabledGroups.Contains("Motherboard", StringComparer.OrdinalIgnoreCase))
                ApplyGroups();
            _fanDescriptions = FanControlNames.Resolve(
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
            return State(_fanDescriptions, readings) with
            {
                OldestNonStorageAgeSeconds = oldestAge,
                Telemetry = includeTelemetry ? ReadTelemetry(sensors) : null
            };
        }
    }

    private static TelemetryReading[] ReadTelemetry(IEnumerable<ISensor> sensors)
    {
        var readings = new List<TelemetryReading>();
        var labels = new List<HardwareSensorLabel>();
        foreach (var sensor in sensors)
        {
            var kind = sensor.SensorType switch
            {
                SensorType.Power => TelemetryKind.Power,
                SensorType.Clock => TelemetryKind.Clock,
                SensorType.Load => TelemetryKind.Load,
                _ => (TelemetryKind?)null
            };
            if (kind is null) continue;
            var group = Group(sensor.Hardware);
            if (!TelemetrySensors.Includes(group, kind.Value, sensor.Name)) continue;

            var id = Id(sensor);
            readings.Add(new(id, sensor.Name, group, kind.Value, Finite(sensor.Value)));
            labels.Add(new(id, sensor.Hardware.Identifier.ToString(), sensor.Hardware.Name, sensor.Name));
        }
        var names = SensorNames.FormatHardwareNames(labels);
        return readings.Select(reading => reading with { Name = names[reading.Id] }).ToArray();
    }

    public HardwareReply SetDuty(string? fanId, double? duty)
    {
        lock (_gate)
        {
            if (_suspended)
                return State();
            if (fanId is null)
                throw new FanControlException("A fan ID is required.");
            if (duty is { } requested && (!double.IsFinite(requested) || requested is < 0 or > 100))
                throw new FanControlException("Fan duty must be between 0 and 100 percent.");
            if (duty is null && _nct.TryGetValue(fanId, out var managed))
            {
                _retainIds.Remove(fanId);
                managed.Restore();
                return State();
            }
            if (_blocked.Contains(fanId))
                throw new FanControlException($"Fan '{fanId}' has no supported LibreHardwareMonitor control mapping.");
            if (!_controls.TryGetValue(fanId, out var sensor))
                return State();
            if (duty is not null && IsDisabled(sensor.Hardware, _polling.Settings))
                throw new FanControlException($"The source group for fan '{fanId}' is disabled.");
            if (_devices.GetValueOrDefault(sensor.Hardware) is { } device)
            {
                var session = GetSession(fanId, sensor.Name, sensor.Index, device);
                if (duty is { } next)
                {
                    _retainIds.Add(fanId);
                    session.Set(next, Finite(sensor.Value));
                }
                else
                {
                    _retainIds.Remove(fanId);
                    session.Restore();
                }
                return State();
            }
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
            foreach (var id in ids)
            {
                _retainIds.Remove(id);
                if (_nct.TryGetValue(id, out var session))
                    TryRelease(session);
                else if (_controls.TryGetValue(id, out var sensor) && LhmNctFanDevice.ChipName(sensor.Hardware) is null)
                {
                    sensor.Control.SetDefault();
                    _owned.Remove(id);
                }
            }
            RecoverOrphans();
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
        _retainIds.Clear();
        List<Exception> failures = [];
        RecoverOrphans();
        foreach (var session in _nct.Values)
            try { session.Restore(); }
            catch (FanControlException exception) { failures.Add(exception); }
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
            throw new FanControlException(string.Join(" ", failures.Select(failure => failure.Message)));
    }

    private void OnPowerChanged(bool suspended)
    {
        Interlocked.Increment(ref _powerEpoch);
        lock (_gate)
        {
            _suspended = suspended;
            if (suspended)
                RestoreOwned();
        }
    }

    private bool Include(IHardware part) => part is not StorageDevice disk ||
        (!_polling.Settings.ExcludeUsbStorage || !IsUsb(disk));

    private static bool IsDisabled(IHardware part, HardwarePollSettings settings) =>
        settings.DisabledGroups.Contains(Group(part), StringComparer.OrdinalIgnoreCase);

    private bool HasPendingRestore => _journal?.Pending.Any() == true;

    private void DiscoverNctDevices(IHardware[] parts)
    {
        foreach (var (old, adapter) in _devices.ToArray())
            if (!parts.Contains(old, ReferenceEqualityComparer.Instance))
            {
                _devices.Remove(old);
                foreach (var stale in _nct.Where(pair => ReferenceEquals(adapter, pair.Value.Device)).ToArray())
                    _nct.Remove(stale.Key);
            }
        foreach (var part in parts)
        {
            if (LhmNctFanDevice.ChipName(part) is not { } chip || _devices.ContainsKey(part))
                continue;
            LhmNctFanDevice? adapter = null;
            if (_journal is not null)
                try { adapter = new LhmNctFanDevice(part, chip); }
                catch (Exception exception) when (exception is InvalidDataException or ArgumentException or MemberAccessException)
                {
                    WarnOnce(part.Identifier.ToString(),
                        $"{part.Name} is using ordinary LibreHardwareMonitor fan control without persistent recovery. {exception.Message}");
                }
            _devices.Add(part, adapter);
        }
    }

    private bool MappableControl(ISensor sensor)
    {
        if (!_devices.TryGetValue(sensor.Hardware, out var device) || device?.IsMapped(sensor.Index) == true)
            return true;
        if (device is null && _journal is not null &&
            (_journal.Pending.All(entry => entry.FanId != Id(sensor))) &&
            (LhmNctFanDevice.ChipName(sensor.Hardware) == "nct6687dr"
                ? sensor.Index is >= 0 and <= 3 or >= 9 and <= 15 : sensor.Index is >= 0 and <= 7))
            return true;
        _blocked.Add(Id(sensor));
        return false;
    }

    private void RecoverOrphans()
    {
        if (_journal is null)
            return;
        foreach (var entry in _journal.Pending.ToArray())
        {
            if (_retainIds.Contains(entry.FanId) && _controls.ContainsKey(entry.FanId))
                continue;
            var adapter = _devices.Values.FirstOrDefault(device => device?.Identity == entry.Chip);
            if (adapter is null || !adapter.IsMapped(entry.Index))
            {
                WarnOnce(entry.FanId, $"Saved Nuvoton settings for '{entry.FanId}' await the matching supported chip.");
                continue;
            }
            var session = GetSession(entry.FanId, _controls.GetValueOrDefault(entry.FanId)?.Name ?? entry.FanId,
                entry.Index, adapter);
            if (!session.Restoring)
                TryRelease(session);
        }
    }

    private NctFanSession GetSession(string id, string label, int index, LhmNctFanDevice device)
    {
        if (!_nct.TryGetValue(id, out var session) || !ReferenceEquals(session.Device, device))
        {
            session = new NctFanSession(device, index, id, label, _journal!, _clock);
            _nct[id] = session;
        }
        return session;
    }

    private void TryRelease(NctFanSession session)
    {
        try { session.Restore(); }
        catch (FanControlException exception) { WarnOnce("restore-" + session.Id, exception.Message); }
    }

    private void WarnOnce(string key, string message)
    {
        if (_warned.Add(key))
            _warnings.Add(message);
    }

    private static bool IsUsb(StorageDevice disk) => disk.Storage.IsUsbConnected;

    private void ApplyGroups()
    {
        bool Enabled(string group) => !_polling.Settings.DisabledGroups.Contains(group, StringComparer.OrdinalIgnoreCase);
        _computer.IsCpuEnabled = Enabled("CPU");
        _computer.IsGpuEnabled = Enabled("GPU");
        _computer.IsMotherboardEnabled = HasPendingRestore || Enabled("Motherboard");
        _computer.IsMemoryEnabled = Enabled("Memory");
        _computer.IsStorageEnabled = Enabled("Storage");
        _computer.IsControllerEnabled = Enabled("Liquid cooling");
    }

    private HardwareReply State(BackendFan[]? fans = null, SensorReading[]? sensors = null)
    {
        var duties = new Dictionary<string, double?>(StringComparer.Ordinal);
        var effective = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var pair in _controls)
        {
            var software = _nct.TryGetValue(pair.Key, out var session) ? session.AppliedDuty
                : _owned.TryGetValue(pair.Key, out var control) ? Finite(control.SoftwareValue) : null;
            duties.Add(pair.Key, software);
            var value = Finite(pair.Value.Value);
            if (value.HasValue)
                effective.Add(pair.Key, Math.Clamp(value.Value, 0, 100));
        }
        var warnings = _warnings.ToArray();
        _warnings.Clear();
        return new HardwareReply(fans, sensors, duties, effective,
            Warnings: warnings, FailedFans: _nct.Values.Where(session => session.Failed).Select(session => session.Id).ToArray());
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
