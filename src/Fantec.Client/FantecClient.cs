using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fantec.Contracts;

namespace Fantec.Client;

public sealed class FantecClient(ClientKind kind = ClientKind.Ui, string pipeName = "fantec-v1") : IFantecClient
{
    private readonly string namedPipe = CheckPipeName(pipeName);
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<Action> notifications = Channel.CreateUnbounded<Action>();
    private TaskCompletionSource<Connection> ready = NewReady();
    private Connection? current;
    private Task? worker;
    private Task? events;
    private long nextId;
    private bool disposed;

    public bool IsConnected => Volatile.Read(ref current) is not null;
    public event Action<Snapshot>? SnapshotReceived;
    public event Action<Document>? DocumentChanged;
    public event Action<EventEntry>? EventLogged;
    public event Action<bool>? ConnectionChanged;
    /// <summary>Verbose log lines from the service, while its VerboseLog setting is on.</summary>
    public event Action<string>? TraceReceived;
    /// <summary>One line per finished call: method, arguments, round trip and result. Raised on the calling thread.</summary>
    public event Action<string>? CallTraced;

    public async Task ConnectAsync(CancellationToken ct = default) => await GetConnectionAsync(ct).ConfigureAwait(false);

    private static string CheckPipeName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['\\', '/', ':']) < 0
            ? name : throw new ArgumentException("Invalid pipe name.", nameof(pipeName));

    private static TaskCompletionSource<Connection> NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<Connection> GetConnectionAsync(CancellationToken ct)
    {
        Task<Connection> task;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            worker ??= Task.Run(RunAsync);
            events ??= Task.Run(DispatchAsync);
            task = ready.Task;
        }
        try { return await task.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw Disconnected(); }
    }

    private async Task RunAsync()
    {
        var ct = lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeClientStream(".", namedPipe, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Impersonation);
            Connection? connection = null;
            try
            {
                await pipe.ConnectAsync(750, ct).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                connection = new Connection(writer);
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(TimeSpan.FromSeconds(2));
                await WriteAsync(writer, new PipeRequest(0, "hello", FantecJsonContext.Element(new PipeArguments { Kind = kind })),
                    handshake.Token).ConfigureAwait(false);
                var hello = await ReadAsync(reader, handshake.Token).ConfigureAwait(false);
                if (hello is not { Id: 0, Error: null }) throw Disconnected();
                lock (gate)
                {
                    current = connection;
                    ready.TrySetResult(connection);
                    notifications.Writer.TryWrite(() => Invoke(ConnectionChanged, true));
                }
                while (await ReadAsync(reader, ct).ConfigureAwait(false) is { } message)
                {
                    if (message.Id is { } id && connection.Pending.TryRemove(id, out var reply))
                        reply.TrySetResult(message);
                    if (message.Event is not null)
                        notifications.Writer.TryWrite(() => Dispatch(message));
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
                or OperationCanceledException or JsonException or FantecException)
            {
                // The next connection uses a fresh stream. An uncertain write is never replayed.
            }
            finally
            {
                lock (gate)
                {
                    if (connection is not null && ReferenceEquals(current, connection))
                    {
                        current = null;
                        ready = NewReady();
                        notifications.Writer.TryWrite(() => Invoke(ConnectionChanged, false));
                    }
                }
                connection?.Fail();
            }
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task DispatchAsync()
    {
        await foreach (var action in notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { action(); }
            catch (JsonException) { }
        }
    }

    private void Dispatch(PipeMessage message)
    {
        if (message.Data is not { } data) return;
        switch (message.Event)
        {
            case "snapshot": Invoke(SnapshotReceived, data.Deserialize(FantecJsonContext.Type<Snapshot>())!); break;
            case "documentChanged": Invoke(DocumentChanged, data.Deserialize(FantecJsonContext.Type<Document>())!); break;
            case "eventLogged": Invoke(EventLogged, data.Deserialize(FantecJsonContext.Type<EventEntry>())!); break;
            case "trace": Invoke(TraceReceived, data.GetString() ?? ""); break;
        }
    }

    private static void Invoke<T>(Action<T>? subscribers, T value)
    {
        if (subscribers is null) return;
        foreach (Action<T> subscriber in subscribers.GetInvocationList())
        {
            try { subscriber(value); }
            catch (Exception) { }
        }
    }

    private static async Task<PipeMessage?> ReadAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        return line is null ? null : JsonSerializer.Deserialize(line, FantecJsonContext.Type<PipeMessage>());
    }

    private static Task WriteAsync(StreamWriter writer, PipeRequest request, CancellationToken ct) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(request, FantecJsonContext.Type<PipeRequest>()).AsMemory(), ct);

    private static FantecException Disconnected() => new(ErrorCode.NotConnected, "The Fantec service is not connected.");

    private async Task<TResult> CallAsync<TResult>(string method, PipeArguments? args, CancellationToken ct)
    {
        if (CallTraced is null) return await SendAsync<TResult>(method, args, ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try { return await SendAsync<TResult>(method, args, ct).ConfigureAwait(false); }
        catch (FantecException ex) { outcome = ex.Code.ToString(); throw; }
        catch (Exception ex) { outcome = ex.GetType().Name; throw; }
        finally
        {
            var summary = TraceText.Arguments(args);
            Invoke(CallTraced, $"{method}{(summary.Length == 0 ? "" : " " + summary)} {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms {outcome}");
        }
    }

    private async Task<TResult> SendAsync<TResult>(string method, PipeArguments? args, CancellationToken ct)
    {
        var connection = await GetConnectionAsync(ct).ConfigureAwait(false);
        var id = Interlocked.Increment(ref nextId);
        var pending = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = pending;
        try
        {
            await connection.WriteGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (connection.Closed) throw Disconnected();
                await WriteAsync(connection.Writer, new PipeRequest(id, method, args is null ? null : FantecJsonContext.Element(args)),
                    lifetime.Token).ConfigureAwait(false);
            }
            finally { connection.WriteGate.Release(); }

            var response = await pending.Task.WaitAsync(ct).ConfigureAwait(false);
            if (response.Error is { } error) throw new FantecException(error.Code, error.Message);
            if (response.Result is not { } value) return default!;
            return value.Deserialize(FantecJsonContext.Type<TResult>())!;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { throw Disconnected(); }
        finally { connection.Pending.TryRemove(id, out _); }
    }

    public Task<Document> GetDocumentAsync(CancellationToken ct = default) =>
        CallAsync<Document>("getDocument", null, ct);

    public Task<Snapshot> GetSnapshotAsync(CancellationToken ct = default) =>
        CallAsync<Snapshot>("getSnapshot", null, ct);

    public Task<History> GetHistoryAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
        CallAsync<History>("getHistory", new() { Ids = ids }, ct);

    public Task<IReadOnlyList<EventEntry>> GetEventsAsync(int max, CancellationToken ct = default) =>
        CallAsync<IReadOnlyList<EventEntry>>("getEvents", new() { Max = max }, ct);

    public Task<Document> UpsertFanAsync(Fan fan, CancellationToken ct = default) =>
        CallAsync<Document>("upsertFan", new() { Fan = fan }, ct);

    public Task<Document> UpsertCurveAsync(Curve curve, CancellationToken ct = default) =>
        CallAsync<Document>("upsertCurve", new() { Curve = curve }, ct);

    public Task<Document> DeleteCurveAsync(string id, CancellationToken ct = default) =>
        CallAsync<Document>("deleteCurve", new() { Id = id }, ct);

    public Task<Document> ReorderFansAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
        CallAsync<Document>("reorderFans", new() { Ids = ids }, ct);

    public Task<Document> ReorderCurvesAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
        CallAsync<Document>("reorderCurves", new() { Ids = ids }, ct);

    public Task<Document> UpsertCustomSensorAsync(CustomSensor sensor, CancellationToken ct = default) =>
        CallAsync<Document>("upsertCustomSensor", new() { Sensor = sensor }, ct);

    public Task<Document> DeleteCustomSensorAsync(string id, CancellationToken ct = default) =>
        CallAsync<Document>("deleteCustomSensor", new() { Id = id }, ct);

    public Task<Document> UpdateSettingsAsync(Settings settings, CancellationToken ct = default) =>
        CallAsync<Document>("updateSettings", new() { Settings = settings }, ct);

    public Task<double?> EvaluateCurveAsync(Curve curve, double temperature, CancellationToken ct = default) =>
        CallAsync<double?>("evaluateCurve", new() { Curve = curve, Temperature = temperature }, ct);

    public Task<Document> UndoAsync(CancellationToken ct = default) =>
        CallAsync<Document>("undo", null, ct);

    public Task<Document> RedoAsync(CancellationToken ct = default) =>
        CallAsync<Document>("redo", null, ct);

    public Task<Document> DiscardDraftAsync(CancellationToken ct = default) =>
        CallAsync<Document>("discardDraft", null, ct);

    public Task<Document> RestoreLastUnsavedAsync(CancellationToken ct = default) =>
        CallAsync<Document>("restoreLastUnsaved", null, ct);

    public Task<Document> DismissDraftNoticeAsync(CancellationToken ct = default) =>
        CallAsync<Document>("dismissDraftNotice", null, ct);

    public Task<ProfileData> GetSavedProfileAsync(CancellationToken ct = default) =>
        CallAsync<ProfileData>("getSavedProfile", null, ct);

    public Task<Document> SaveSlotAsync(int index, CancellationToken ct = default) =>
        CallAsync<Document>("saveSlot", new() { Index = index }, ct);

    public Task<Document> LoadSlotAsync(int index, CancellationToken ct = default) =>
        CallAsync<Document>("loadSlot", new() { Index = index }, ct);

    public Task<Document> ClearSlotAsync(int index, CancellationToken ct = default) =>
        CallAsync<Document>("clearSlot", new() { Index = index }, ct);

    public Task<Document> RenameSlotAsync(int index, string name, CancellationToken ct = default) =>
        CallAsync<Document>("renameSlot", new() { Index = index, Name = name }, ct);

    public Task<Document> AddSlotAsync(CancellationToken ct = default) =>
        CallAsync<Document>("addSlot", null, ct);

    public Task ExportFileAsync(string path, CancellationToken ct = default) =>
        CallAsync<bool>("exportFile", new() { Path = path }, ct);

    public Task<Document> ImportFileAsync(string path, CancellationToken ct = default) =>
        CallAsync<Document>("importFile", new() { Path = path }, ct);

    public Task<ImportReport> ImportFanControlAsync(string path, CancellationToken ct = default) =>
        CallAsync<ImportReport>("importFanControl", new() { Path = path }, ct);

    public Task SetPausedAsync(bool paused, CancellationToken ct = default) =>
        CallAsync<bool>("setPaused", new() { Paused = paused }, ct);

    public Task BoostAsync(double duty, double seconds, CancellationToken ct = default) =>
        CallAsync<bool>("boost", new() { Duty = duty, Seconds = seconds }, ct);

    public Task OverrideFanAsync(string fanId, double duty, double seconds, CancellationToken ct = default) =>
        CallAsync<bool>("overrideFan", new() { FanId = fanId, Duty = duty, Seconds = seconds }, ct);

    public Task RefreshSensorsAsync(CancellationToken ct = default) =>
        CallAsync<bool>("refreshSensors", null, ct);

    public Task SetWindowHiddenAsync(bool hidden, CancellationToken ct = default) =>
        CallAsync<bool>("setWindowHidden", new() { Hidden = hidden }, ct);

    public Task StartCalibrationAsync(IReadOnlyList<string> fanIds, CancellationToken ct = default) =>
        CallAsync<bool>("startCalibration", new() { FanIds = fanIds }, ct);

    public Task CancelCalibrationAsync(CancellationToken ct = default) =>
        CallAsync<bool>("cancelCalibration", null, ct);

    public Task StartPairingAsync(IReadOnlyList<string> fanIds, CancellationToken ct = default) =>
        CallAsync<bool>("startPairing", new() { FanIds = fanIds }, ct);

    public Task CancelPairingAsync(CancellationToken ct = default) =>
        CallAsync<bool>("cancelPairing", null, ct);

    public Task<IReadOnlyList<BiosTarget>> GetBiosTargetsAsync(CancellationToken ct = default) =>
        CallAsync<IReadOnlyList<BiosTarget>>("getBiosTargets", null, ct);

    public Task<BiosPlan> PlanBiosExportAsync(string targetId, IReadOnlyList<BiosAssignment>? assignments, string? baseImageBase64, CancellationToken ct = default) =>
        CallAsync<BiosPlan>("planBiosExport", new() { TargetId = targetId, Assignments = assignments, BaseImageBase64 = baseImageBase64 }, ct);

    public Task ShutdownAsync(CancellationToken ct = default) =>
        CallAsync<bool>("shutdown", null, ct);

    public async ValueTask DisposeAsync()
    {
        Task? task;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            ready.TrySetCanceled(lifetime.Token);
            task = worker;
        }
        if (task is not null) await task.ConfigureAwait(false);
        notifications.Writer.TryComplete();
        lifetime.Dispose();
    }

    private sealed class Connection(StreamWriter writer)
    {
        private int closed;
        public bool Closed => Volatile.Read(ref closed) != 0;
        public StreamWriter Writer { get; } = writer;
        public SemaphoreSlim WriteGate { get; } = new(1);
        public ConcurrentDictionary<long, TaskCompletionSource<PipeMessage>> Pending { get; } = new();

        public void Fail()
        {
            Interlocked.Exchange(ref closed, 1);
            foreach (var reply in Pending.Values) reply.TrySetException(Disconnected());
        }
    }
}
