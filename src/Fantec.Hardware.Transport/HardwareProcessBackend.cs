using System.Diagnostics;
using System.Text.Json;
using Fantec.Contracts;
using Fantec.Core;

namespace Fantec.Hardware.Transport;

public sealed class HardwareProcessBackend : IControlBackend, IDisposable
{
    private readonly Process _process;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private IReadOnlyDictionary<string, double?> _duties = new Dictionary<string, double?>();
    private IReadOnlyDictionary<string, double> _effectiveDuties = new Dictionary<string, double>();
    private HardwareStorageSettings? _storageSettings;
    private bool _disposed;

    private HardwareProcessBackend(Process process, TimeProvider clock)
    {
        _process = process;
        _clock = clock;
    }

    public static HardwareProcessBackend Start(bool hardwareEnabled, TimeProvider? clock = null)
    {
        if (!hardwareEnabled || !OperatingSystem.IsWindows())
            throw new FantecException(ErrorCode.Unsupported, "Hardware control requires --hardware on Windows.");
        var path = Path.Combine(AppContext.BaseDirectory, "Fantec.Hardware.exe");
        if (!File.Exists(path))
            throw new FantecException(ErrorCode.Unsupported, "Install the managed Fantec.Hardware host next to the service.");
        var process = Process.Start(new ProcessStartInfo(path)
        {
            ArgumentList = { "--hardware" },
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        }) ?? throw new IOException("Could not start the hardware host.");
        var backend = new HardwareProcessBackend(process, clock ?? TimeProvider.System);
        try
        {
            var reply = backend.Send(new HardwareRequest("initialize"), TimeSpan.FromSeconds(30));
            backend.Fans = Array.AsReadOnly(reply.Fans ?? throw new IOException("The hardware host did not report its controls."));
            backend.UpdateDuties(reply);
            return backend;
        }
        catch
        {
            backend.CloseTransport();
            throw;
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

    public void Advance(TimeSpan elapsed) { }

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
        catch
        {
            // Closing the wire forces the host to restore immediately on EOF or the watchdog deadline.
            CloseTransport();
            throw;
        }
    }

    private void UpdateDuties(HardwareReply reply)
    {
        _duties = reply.Duties ?? _duties;
        _effectiveDuties = reply.EffectiveDuties ?? _effectiveDuties;
    }

    private void CloseTransport()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _process.StandardInput.Dispose(); }
        catch (IOException) { }
        finally { _process.Dispose(); }
    }
}
