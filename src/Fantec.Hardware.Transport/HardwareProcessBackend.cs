using System.Diagnostics;
using System.Text.Json;
using Fantec.Contracts;
using Fantec.Core;

namespace Fantec.Hardware.Transport;

public sealed class HardwareHostException(string message, Exception? cause = null) : IOException(message, cause);

public sealed class HardwareProcessBackend : IControlBackend, IDisposable
{
    private static readonly TimeSpan RestoreTimeout = TimeSpan.FromSeconds(20);
    private readonly Process _process;
    private readonly TimeProvider _clock;
    private readonly string _executable;
    private readonly string _dataDirectory;
    private readonly object _gate = new();
    private IReadOnlyDictionary<string, double?> _duties = new Dictionary<string, double?>();
    private IReadOnlyDictionary<string, double> _effectiveDuties = new Dictionary<string, double>();
    private HardwarePollSettings _polling;
    private HashSet<string> _failedFans = [];
    private readonly Queue<string> _warnings = new();
    private bool _disposed;
    private HardwareHostException? _failure;
    private long _lastReadStarted;
    private double? _oldestNonStorageAge;

    private HardwareProcessBackend(Process process, TimeProvider clock, string executable, string dataDirectory,
        HardwarePollSettings polling)
    {
        _process = process;
        _clock = clock;
        _executable = executable;
        _dataDirectory = dataDirectory;
        _polling = polling;
    }

    public static HardwareProcessBackend Start(bool hardwareEnabled, string dataDirectory,
        HardwarePollSettings polling, string[] retainIds, TimeProvider? clock = null)
    {
        if (!hardwareEnabled || !OperatingSystem.IsWindows())
            throw new FantecException(ErrorCode.Unsupported, "Hardware control requires --hardware on Windows.");
        var path = Path.Combine(AppContext.BaseDirectory, "Hardware", "Fantec.Hardware.exe");
        if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "Fantec.Hardware.exe");
        if (!File.Exists(path))
            throw new HardwareHostException("Could not find Fantec.Hardware.exe in the service's Hardware folder.");

        var backend = new HardwareProcessBackend(Launch(path), clock ?? TimeProvider.System, path, dataDirectory, polling);
        try
        {
            var reply = backend.Initialize(retainIds);
            backend.Fans = Array.AsReadOnly(reply.Fans ?? throw new HardwareHostException("The hardware host did not report its controls."));
            backend.UpdateDuties(reply);
            return backend;
        }
        catch
        {
            backend.CloseTransport();
            throw;
        }
    }

    private static Process Launch(string path)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(path)
            {
                ArgumentList = { "--hardware" },
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            }) ?? throw new IOException("The process did not start.");
        }
        catch (Exception ex)
        {
            throw new HardwareHostException($"Could not start the hardware host. {ex.Message}", ex);
        }
    }

    private HardwareReply Initialize(string[] retainIds) =>
        Send(new HardwareRequest("initialize", RetainIds: retainIds, Polling: _polling, DataDirectory: _dataDirectory),
            TimeSpan.FromSeconds(30));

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
                return _oldestNonStorageAge is { } age && age + TimeProvider.System.GetElapsedTime(_lastReadStarted).TotalSeconds > 1;
        }
    }

    private HardwareReply Read(bool force = false, bool forSnapshot = false, bool includeTelemetry = false)
    {
        lock (_gate)
        {
            var started = TimeProvider.System.GetTimestamp();
            var reply = Send(new HardwareRequest("read", Force: force, ForSnapshot: forSnapshot, IncludeTelemetry: includeTelemetry));
            // Include the flight time so the cached age never understates how old the readings may be.
            _lastReadStarted = started;
            _oldestNonStorageAge = reply.OldestNonStorageAgeSeconds;
            Fans = Array.AsReadOnly(reply.Fans ?? []);
            UpdateDuties(reply);
            return reply;
        }
    }

    public double? GetDuty(string fanId)
    {
        lock (_gate)
            return _duties.GetValueOrDefault(fanId);
    }

    public void Configure(HardwarePollSettings polling)
    {
        lock (_gate)
        {
            if (_disposed || SamePolling(_polling, polling)) return;
            UpdateDuties(Send(new HardwareRequest("configurePolling", Polling: polling)));
            _polling = polling;
        }
    }

    internal static bool SamePolling(HardwarePollSettings left, HardwarePollSettings right) =>
        left.StorageIntervalSeconds == right.StorageIntervalSeconds &&
        left.ExcludeUsbStorage == right.ExcludeUsbStorage && left.IdleIntervalSeconds == right.IdleIntervalSeconds &&
        left.DisabledGroups.SequenceEqual(right.DisabledGroups) &&
        (ReferenceEquals(left.FastSensorIds, right.FastSensorIds) ||
            (left.FastSensorIds is { } a && right.FastSensorIds is { } b && a.SequenceEqual(b)));

    public double? GetActualDuty(string fanId)
    {
        lock (_gate)
            return _effectiveDuties.TryGetValue(fanId, out var duty) ? duty : null;
    }

    public bool ControlFailed(string fanId)
    {
        lock (_gate) return _failedFans.Contains(fanId);
    }

    public IReadOnlyList<string> DrainWarnings()
    {
        lock (_gate)
        {
            if (_warnings.Count == 0) return [];
            var warnings = _warnings.ToArray();
            _warnings.Clear();
            return warnings;
        }
    }

    public void SetDuty(string fanId, double? duty)
    {
        lock (_gate)
            UpdateDuties(Send(new HardwareRequest("setDuty", fanId, duty)));
    }

    public void Advance(TimeSpan elapsed)
    {
        lock (_gate)
            if (_failure is { } failure) throw failure;
    }

    public void Restore()
    {
        lock (_gate)
        {
            if (!_disposed)
                UpdateDuties(Send(new HardwareRequest("restore"), RestoreTimeout));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            try
            {
                Restore();
            }
            finally
            {
                CloseTransport();
            }
        }
    }

    private HardwareReply Send(HardwareRequest request, TimeSpan? timeout = null)
    {
        if (_failure is { } failure) throw failure;
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            _process.StandardInput.WriteLine(JsonSerializer.Serialize(request, HardwareJson.Default.HardwareRequest));
            _process.StandardInput.Flush();
            var response = _process.StandardOutput.ReadLineAsync()
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5), _clock).GetAwaiter().GetResult();
            if (response is null)
                throw new IOException("The hardware host closed the connection.");
            var reply = JsonSerializer.Deserialize(response, HardwareJson.Default.HardwareReply)
                ?? throw new IOException("The hardware host returned an empty response.");
            if (reply.Error is not null)
            {
                if (reply.RecoverableError) throw new FanControlException(reply.Error);
                throw new IOException(reply.Error);
            }
            return reply;
        }
        catch (Exception ex) when (ex is not FanControlException)
        {
            var message = $"Hardware host '{request.Operation}' failed. {ex.Message}";
            _failure = new HardwareHostException(message, ex);
            var outputs = _duties.Where(pair => pair.Value.HasValue).Select(pair => pair.Key).ToHashSet();
            if (request is { Operation: "setDuty", Duty: not null, FanId: { } fanId }) outputs.Add(fanId);
            try
            {
                // EOF lets the original owner restore. If it is gone, a fresh host can reset only the acquired IDs.
                if (CloseTransport(waitForExit: outputs.Count != 0) && outputs.Count != 0)
                {
                    using var recovery = new HardwareProcessBackend(Launch(_executable), _clock, _executable,
                        _dataDirectory, _polling with { FastSensorIds = null });
                    _ = recovery.Initialize([]);
                    _ = recovery.Send(new HardwareRequest("recoverControls", RestoreIds: outputs.ToArray()), RestoreTimeout);
                }
            }
            catch (Exception restoreError)
            {
                _failure = new HardwareHostException($"{message} Firmware recovery also failed. {restoreError.Message}",
                    new AggregateException(ex, restoreError));
            }
            throw _failure;
        }
    }

    private void UpdateDuties(HardwareReply reply)
    {
        _duties = reply.Duties ?? _duties;
        _effectiveDuties = reply.EffectiveDuties ?? _effectiveDuties;
        if (reply.FailedFans is { } failed) _failedFans = failed.ToHashSet();
        if (reply.Warnings is { } warnings)
            foreach (var warning in warnings) _warnings.Enqueue(warning);
    }

    private bool CloseTransport(bool waitForExit = false)
    {
        if (_disposed) return false;
        _disposed = true;
        try
        {
            try { _process.StandardInput.Dispose(); }
            catch (IOException) { }
            if (!waitForExit) return false;
            if (!_process.WaitForExit(9000))
                throw new TimeoutException("The original hardware host did not exit after its control pipe closed.");
            return true;
        }
        finally { _process.Dispose(); }
    }
}
