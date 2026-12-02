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

    public async Task StartAsync()
    {
        Client.DocumentChanged += d => queue.TryEnqueue(() => Apply(d));
        Client.SnapshotReceived += s => queue.TryEnqueue(() => { Snapshot = s; SnapshotChanged?.Invoke(); });
        Client.EventLogged += e => queue.TryEnqueue(() => EventLogged?.Invoke(e));
        Client.ConnectionChanged += c => queue.TryEnqueue(async () => await OnConnectionAsync(c));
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
                var document = await Client.GetDocumentAsync();
                Snapshot = await Client.GetSnapshotAsync();
                Document = document;           // a restarted service may count revisions from a lower number
                DocumentChanged?.Invoke();
                SnapshotChanged?.Invoke();
            });
        }
        ConnectionChanged?.Invoke();
    }

    private void Apply(Document document)
    {
        // An edit arrives twice, as the reply and as the broadcast, with the same revision. Apply it once.
        if (document.Revision <= Document.Revision) return;
        Document = document;
        DocumentChanged?.Invoke();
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
