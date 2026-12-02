using System.Diagnostics;
using System.Text.Json;
using Fantec.Contracts;
using Fantec.Core;

namespace Fantec.Hardware.Transport;

// Talks to Fantec.Hardware.exe over its redirected streams. A reply that takes longer than five seconds is
// skipped: reads keep the last values and the next call drops the late reply before it sends again.
public sealed class HardwareProcessBackend : IControlBackend, IDisposable
{
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);
    private readonly Process _process;
    private readonly object _gate = new();
    private IReadOnlyDictionary<string, double?> _duties = new Dictionary<string, double?>();
    private IReadOnlyDictionary<string, double> _effectiveDuties = new Dictionary<string, double>();
    private HardwarePollSettings _polling;
    private HardwareReply _lastRead = new();
    private Task<string?>? _late;
    private bool _disposed;
    private long _lastReadStarted;

    private HardwareProcessBackend(Process process, HardwarePollSettings polling)
    {
        _process = process;
        _polling = polling;
    }

    public static HardwareProcessBackend Start(HardwarePollSettings polling)
    {
        var process = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Hardware", "Fantec.Hardware.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        var backend = new HardwareProcessBackend(process, polling);
        try
        {
            // Opening LibreHardwareMonitor can take a while, so the first reply has no time limit.
            backend._lastReadStarted = TimeProvider.System.GetTimestamp();
            var reply = backend.Send(new HardwareRequest("initialize", Polling: polling), Timeout.InfiniteTimeSpan)!;
            backend._lastRead = reply;
            backend.Fans = Array.AsReadOnly(reply.Fans ?? []);
            return backend;
        }
        catch
        {
            backend.Close();
            throw;
        }
    }

    public bool Simulated => false;
    public bool PairOnDiscovery => true;
    public IReadOnlyList<BackendFan> Fans { get; private set; } = [];

    public IReadOnlyList<SensorReading> ReadSensors() => Read().Sensors ?? [];
    public IReadOnlyList<SensorReading> RefreshSensors() => Read(force: true).Sensors ?? [];
    public IReadOnlyList<SensorReading> ReadSnapshotSensors() => Read(forSnapshot: true).Sensors ?? [];

    public IReadOnlyList<SensorReading> ReadWithTelemetry(bool forSnapshot, out IReadOnlyList<TelemetryReading> telemetry)
    {
        var reply = Read(forSnapshot: forSnapshot, includeTelemetry: true);
        telemetry = reply.Telemetry ?? [];
        return reply.Sensors ?? [];
    }

    public bool SnapshotReadNeeded
    {
        get
        {
            lock (_gate)
                return _lastRead.OldestNonStorageAgeSeconds is { } age &&
                    age + TimeProvider.System.GetElapsedTime(_lastReadStarted).TotalSeconds > 1;
        }
    }

    private HardwareReply Read(bool force = false, bool forSnapshot = false, bool includeTelemetry = false)
    {
        lock (_gate)
        {
            var started = TimeProvider.System.GetTimestamp();
            HardwareReply? reply = null;
            try { reply = Send(new HardwareRequest("read", Force: force, ForSnapshot: forSnapshot, IncludeTelemetry: includeTelemetry)); }
            catch (FanControlException) { }
            if (reply is null)
                return _lastRead;
            // Include the flight time so the cached age never understates how old the readings may be.
            _lastReadStarted = started;
            _lastRead = reply;
            Fans = Array.AsReadOnly(reply.Fans ?? []);
            return reply;
        }
    }

    public double? GetDuty(string fanId)
    {
        lock (_gate)
            return _duties.GetValueOrDefault(fanId);
    }

    public double? GetActualDuty(string fanId)
    {
        lock (_gate)
            return _effectiveDuties.TryGetValue(fanId, out var duty) ? duty : null;
    }

    public void Configure(HardwarePollSettings polling)
    {
        lock (_gate)
        {
            if (_disposed || SamePolling(_polling, polling)) return;
            try
            {
                if (Send(new HardwareRequest("configurePolling", Polling: polling)) is not null)
                    _polling = polling;
            }
            catch (FanControlException) { }
        }
    }

    internal static bool SamePolling(HardwarePollSettings left, HardwarePollSettings right) =>
        left.StorageIntervalSeconds == right.StorageIntervalSeconds &&
        left.ExcludeUsbStorage == right.ExcludeUsbStorage && left.IdleIntervalSeconds == right.IdleIntervalSeconds &&
        left.DisabledGroups.SequenceEqual(right.DisabledGroups) &&
        (ReferenceEquals(left.FastSensorIds, right.FastSensorIds) ||
            (left.FastSensorIds is { } a && right.FastSensorIds is { } b && a.SequenceEqual(b)));

    public void SetDuty(string fanId, double? duty)
    {
        lock (_gate)
            Send(new HardwareRequest("setDuty", fanId, duty));
    }

    public void Advance(TimeSpan elapsed) { }

    public void Restore()
    {
        lock (_gate)
        {
            if (!_disposed)
                Send(new HardwareRequest("restore"), TimeSpan.FromSeconds(20));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            try { Restore(); }
            finally { Close(); }
        }
    }

    // End of input makes the host hand every fan back to the firmware and exit.
    private void Close()
    {
        _disposed = true;
        try { _process.StandardInput.Dispose(); }
        catch (IOException) { }
        _process.Dispose();
    }

    // Returns null when the host did not answer in time.
    private HardwareReply? Send(HardwareRequest request, TimeSpan? timeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_late is { } late)
        {
            if (!late.IsCompleted)
                return null;
            _late = null;
            if (late.Result is null)
                throw new IOException("The hardware host closed the connection.");
        }

        _process.StandardInput.WriteLine(JsonSerializer.Serialize(request, HardwareJson.Default.HardwareRequest));
        _process.StandardInput.Flush();
        var read = _process.StandardOutput.ReadLineAsync();
        if (!read.Wait(timeout ?? ReplyTimeout))
        {
            _late = read;
            return null;
        }
        var line = read.Result ?? throw new IOException("The hardware host closed the connection.");
        var reply = JsonSerializer.Deserialize(line, HardwareJson.Default.HardwareReply)!;
        if (reply.Error is not null)
            throw new FanControlException(reply.Error);
        _duties = reply.Duties ?? _duties;
        _effectiveDuties = reply.EffectiveDuties ?? _effectiveDuties;
        return reply;
    }
}
