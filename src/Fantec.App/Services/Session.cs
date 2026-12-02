using System.Diagnostics;
using Fantec.Client;
using Fantec.Contracts;
using Microsoft.UI.Dispatching;

namespace Fantec.App.Services;

/// <summary>Owns the client connection and republishes its events on the UI thread.</summary>
public sealed class Session(IFantecClient client, DispatcherQueue queue)
{
    public IFantecClient Client { get; } = client;
    public Document Document { get; private set; } = new();
    public Snapshot Snapshot { get; private set; } = new();
    public bool Connected { get; private set; }

    public event Action? DocumentChanged;
    public event Action? SnapshotChanged;
    public event Action? ConnectionChanged;
    public event Action<EventEntry>? EventLogged;
    public event Action<string>? Failed;

    private readonly TraceFile _trace = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fantec", "logs"));
    private DispatcherQueueTimer? _heartbeat;
    private long _lastBeat, _lastSnapshot;
    private volatile bool _verbose;

    public string LogFolder => _trace.Directory;

    private void Log(string source, string text)
    {
        if (_verbose) _trace.Write(source, text);
    }

    public async Task StartAsync()
    {
        if (Client is FantecClient traced)
        {
            traced.TraceReceived += text => Log("svc", text);
            traced.CallTraced += text => Log("ui", text);
        }
        Client.DocumentChanged += d => queue.TryEnqueue(() => Apply(d));
        Client.SnapshotReceived += s =>
        {
            var arrived = Stopwatch.GetTimestamp();
            var last = Interlocked.Exchange(ref _lastSnapshot, arrived);
            var gap = Stopwatch.GetElapsedTime(last, arrived).TotalMilliseconds;
            if (last != 0 && gap > 2.5 * Document.Settings.UpdateIntervalMilliseconds) Log("ui", $"no snapshot for {gap:0} ms");
            queue.TryEnqueue(() =>
            {
                var waited = Stopwatch.GetElapsedTime(arrived).TotalMilliseconds;
                if (waited > 250) Log("ui", $"snapshot {s.Sequence} waited {waited:0} ms for the UI thread");
                Snapshot = s;
                if (!Hidden) SnapshotChanged?.Invoke();
            });
        };
        Client.EventLogged += e =>
        {
            Log("svc", $"event {e.Level} {e.Message}{(e.TargetId is { } id ? $" ({id})" : "")}");
            queue.TryEnqueue(() => EventLogged?.Invoke(e));
        };
        Client.ConnectionChanged += c =>
        {
            Log("ui", c ? "connected" : "connection lost");
            queue.TryEnqueue(async () => await OnConnectionAsync(c));
        };
        try
        {
            await Client.ConnectAsync();
            if (!Connected) await OnConnectionAsync(Client.IsConnected);
        }
        catch (Exception) { ConnectionChanged?.Invoke(); }      // the client keeps trying; the window shows that it waits
    }

    private async Task OnConnectionAsync(bool connected)
    {
        Connected = connected;
        if (connected)
        {
            await RunAsync(async () =>
            {
                if (Hidden) await Client.SetWindowHiddenAsync(true);
                var document = await Client.GetDocumentAsync();
                Snapshot = await Client.GetSnapshotAsync();
                Document = document;           // a restarted service may count revisions from a lower number
                UpdateVerbose();
                DocumentChanged?.Invoke();
                SnapshotChanged?.Invoke();
            });
        }
        ConnectionChanged?.Invoke();
    }

    /// <summary>
    /// The window stays alive in the background so it reopens at once. While hidden it skips redrawing and the service
    /// polls sensors at the idle rate; on show the latest snapshot is drawn straight away.
    /// </summary>
    public bool Hidden { get; private set; }

    public async Task SetHiddenAsync(bool hidden)
    {
        Hidden = hidden;
        if (!hidden) SnapshotChanged?.Invoke();
        if (!Connected) return;
        try { await Client.SetWindowHiddenAsync(hidden); }
        catch (Exception) { }          // the next connection sends it again
    }

    private void Apply(Document document)
    {
        if (document.Revision <= Document.Revision) return;   // the service also pushes our own edit back; apply it once
        Document = document;
        UpdateVerbose();
        DocumentChanged?.Invoke();
    }

    private void UpdateVerbose()
    {
        var on = Document.Settings.VerboseLog;
        if (on == _verbose) return;
        if (!on) Log("ui", "verbose log off");
        _verbose = on;
        if (on) Log("ui", "verbose log on");
        if (_heartbeat is null)
        {
            _heartbeat = queue.CreateTimer();
            _heartbeat.Interval = TimeSpan.FromMilliseconds(100);
            _heartbeat.Tick += (_, _) =>
            {
                // The timer fires every 100 ms; a longer gap means the UI thread was busy.
                var now = Stopwatch.GetTimestamp();
                var gap = Stopwatch.GetElapsedTime(_lastBeat, now).TotalMilliseconds;
                _lastBeat = now;
                if (gap > 350) Log("ui", $"UI thread blocked {gap - 100:0} ms");
            };
        }
        _lastBeat = Stopwatch.GetTimestamp();
        if (on) _heartbeat.Start();
        else _heartbeat.Stop();
    }

    /// <summary>Runs a mutation and applies the document it returns.</summary>
    public async Task<bool> EditAsync(Func<IFantecClient, Task<Document>> edit)
    {
        try
        {
            Apply(await edit(Client));
            return true;
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex.Message);
            DocumentChanged?.Invoke();         // puts controls back to the accepted values
            return false;
        }
    }

    public async Task<bool> RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex.Message);
            return false;
        }
    }

    public Fan? Fan(string? id) => Document.Fans.FirstOrDefault(f => f.Id == id);
    public Curve? Curve(string? id) => Document.Curves.FirstOrDefault(c => c.Id == id);
    public SensorReading? Sensor(string? id) => Snapshot.Sensors.FirstOrDefault(s => s.Id == id);

    public string SensorName(string? id)
    {
        if (id is null) return "Not set";
        var nickname = Document.Settings.SensorPreferences.FirstOrDefault(p => p.Id == id)?.Nickname;
        return !string.IsNullOrWhiteSpace(nickname) ? nickname : Sensor(id)?.Name ?? "Missing sensor";
    }

    public bool Fahrenheit => Document.Settings.TemperatureUnit == TemperatureUnit.Fahrenheit;
    private double Convert(double celsius) => Math.Round(Fahrenheit ? celsius * 9 / 5 + 32 : celsius);

    public string Temperature(double? celsius) => celsius is { } c ? $"{Convert(c):0} {(Fahrenheit ? "°F" : "°C")}" : "–";
    public string TemperatureShort(double? celsius) => celsius is { } c ? $"{Convert(c):0}" : "–";
}
