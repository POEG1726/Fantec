using System.Diagnostics;
using System.Text.Json;
using Fantec.Contracts;
using Fantec.Core;

namespace Fantec.Hardware.Transport;

public sealed class HardwareHostException(string message, Exception? cause = null) : IOException(message, cause);

public sealed class HardwareProcessBackend : IControlBackend, IDisposable
{
    private readonly Process _process;
    private readonly TimeProvider _clock;
    private readonly string _executable;
    private readonly object _gate = new();
    private IReadOnlyDictionary<string, double?> _duties = new Dictionary<string, double?>();
    private IReadOnlyDictionary<string, double> _effectiveDuties = new Dictionary<string, double>();
    private HardwareStorageSettings? _storageSettings;
    private bool _disposed;
    private HardwareHostException? _failure;

    private HardwareProcessBackend(Process process, TimeProvider clock, string executable)
    {
        _process = process;
        _clock = clock;
        _executable = executable;
    }

    public static HardwareProcessBackend Start(bool hardwareEnabled, TimeProvider? clock = null)
    {
        if (!hardwareEnabled || !OperatingSystem.IsWindows())
            throw new FantecException(ErrorCode.Unsupported, "Hardware control requires --hardware on Windows.");
        var path = Path.Combine(AppContext.BaseDirectory, "Hardware", "Fantec.Hardware.exe");
        if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "Fantec.Hardware.exe");
        if (!File.Exists(path))
            throw new HardwareHostException("Could not find Fantec.Hardware.exe in the service's Hardware folder.");

        var backend = new HardwareProcessBackend(Launch(path), clock ?? TimeProvider.System, path);
        try
        {
            var reply = backend.Send(new HardwareRequest("initialize"), TimeSpan.FromSeconds(30));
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

    public bool Simulated => false;
    public IReadOnlyList<BackendFan> Fans { get; private set; } = [];

    public IReadOnlyList<SensorReading> ReadSensors()
    {
        lock (_gate)
        {
            var reply = Send(new HardwareRequest("read"));
            Fans = Array.AsReadOnly(reply.Fans ?? []);
            UpdateDuties(reply);
            return reply.Sensors ?? [];
        }
    }

    public double? GetDuty(string fanId)
    {
        lock (_gate)
            return _duties.GetValueOrDefault(fanId);
    }

    public void Configure(Settings settings)
    {
        var storage = new HardwareStorageSettings(!settings.DisabledSources.Contains("Storage", StringComparer.OrdinalIgnoreCase),
            settings.ExcludeUsbStorage, settings.StorageIntervalSeconds);
        lock (_gate)
        {
            if (_disposed || storage == _storageSettings)
                return;
            _ = Send(new HardwareRequest("configureStorage", Storage: storage));
            _storageSettings = storage;
        }
    }

    public double GetEffectiveDuty(string fanId)
    {
        lock (_gate)
            return _effectiveDuties.GetValueOrDefault(fanId, 40);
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
                UpdateDuties(Send(new HardwareRequest("restore")));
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
                throw new IOException(reply.Error);
            return reply;
        }
        catch (Exception ex)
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
                    using var recovery = new HardwareProcessBackend(Launch(_executable), _clock, _executable);
                    _ = recovery.Send(new HardwareRequest("initialize"), TimeSpan.FromSeconds(15));
                    _ = recovery.Send(new HardwareRequest("recoverControls", RestoreIds: outputs.ToArray()));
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
