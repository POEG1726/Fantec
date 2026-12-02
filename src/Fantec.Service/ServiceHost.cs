using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fantec.Bios;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;

namespace Fantec.Service;

internal sealed class ServiceHost : IDisposable
{
    private readonly object gate = new();
    private readonly ServiceOptions options;
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<Session> sessions = [];
    private readonly FileStream lease;
    private readonly IControlBackend backend;
    private readonly ControlEngine engine;
    private readonly TimeProvider clock;
    private readonly PipeSecurity security;
    private readonly StartupReconciler? startup;
    private readonly Func<Task>? requestWindowsStop;
    private TaskCompletionSource<Snapshot>? snapshotRefresh;
    private readonly ServiceTrace trace;

    public ServiceHost(ServiceOptions options, IControlBackend? simulationBackend = null,
        StartupReconciler? startup = null, Func<Task>? requestWindowsStop = null)
    {
        this.options = options;
        this.startup = startup;
        this.requestWindowsStop = requestWindowsStop;
        trace = new(text => Broadcast("trace", text, uiOnly: true));
        security = MakeSecurity();
        Directory.CreateDirectory(options.DataDirectory);
        lease = new FileStream(Path.Combine(options.DataDirectory, "service.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        IControlBackend? created = null;
        try
        {
            clock = options.Speed == 1 ? TimeProvider.System : new SimulationClock(TimeProvider.System, options.Speed);
            if (options.Hardware)
            {
                var document = DocumentStore.ReadStartupDocument(options.DataDirectory) ?? new Document();
                created = HardwareProcessBackend.Start(HardwarePollingPolicy.For(document, fullRate: true));
            }
            else created = simulationBackend ?? new SimulatorBackend(clock);
            backend = created;
            var seed = backend is SimulatorBackend simulator ? simulator.CreateDocument(options.Demo) : new Document();
            engine = new ControlEngine(backend, options.DataDirectory, seed, clock, ProcessRunning);
            startup?.Update(engine.Document.Settings.StartWithWindows);
            engine.DocumentChanged += doc =>
            {
                startup?.Update(doc.Settings.StartWithWindows);
                Broadcast("documentChanged", doc);
            };
            engine.SnapshotReceived += snapshot =>
            {
                Broadcast("snapshot", snapshot);
                if (Verbose) trace.Snapshot(snapshot);
                else trace.Clear();
            };
            engine.EventLogged += entry => Broadcast("eventLogged", entry);
        }
        catch
        {
            try
            {
                created?.Restore();
                (created as IDisposable)?.Dispose();
            }
            finally
            {
                lease.Dispose();
                lifetime.Dispose();
            }
            throw;
        }
    }

    private static bool ProcessRunning(string name)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name));
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    // Administrators, SYSTEM, the service account and any signed-in user (local or remote) can use the pipe.
    private static PipeSecurity MakeSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        SecurityIdentifier[] owners = [identity.User!, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];
        foreach (var sid in owners)
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    public async Task RunAsync()
    {
        var reconcile = startup?.RunInBackground();
        var ticks = TickAsync();
        var accept = AcceptAsync();
        Exception? failure = null;
        try { await await Task.WhenAny(ticks, accept).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }

        Stop();
        try { await Task.WhenAll(ticks, accept).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { failure ??= ex; }

        try { EmergencyRestore(); }
        catch (Exception ex)
        {
            if (failure is not null) ServiceErrorLog.Write(options.DataDirectory, ex);
            failure ??= ex;
        }

        Task[] connections;
        lock (gate) connections = sessions.Select(x => x.Completion).ToArray();
        try { await Task.WhenAll(connections).ConfigureAwait(false); }
        catch (Exception ex) { failure ??= ex; }
        startup?.Complete();
        if (reconcile is not null) await reconcile.ConfigureAwait(false);
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    public void Stop() => lifetime.Cancel();

    public void SetSuspended(bool value)
    {
        lock (gate) engine.SetSuspended(value);
    }

    public void EmergencyRestore()
    {
        lock (gate) engine.RestoreOutputs();
    }

    public void Dispose()
    {
        Stop();
        try { EmergencyRestore(); }
        finally
        {
            try { (backend as IDisposable)?.Dispose(); }
            finally { lease.Dispose(); lifetime.Dispose(); }
        }
    }

    private async Task TickAsync()
    {
        var time = TimeProvider.System;
        var last = time.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(2, 250 / options.Speed)), time);
        while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
        {
            var now = time.GetTimestamp();
            lock (gate)
            {
                var delta = time.GetElapsedTime(last, now).TotalSeconds * options.Speed;
                if (engine.AssistedWorkRunning || delta >= engine.Document.Settings.UpdateIntervalMilliseconds / 1000.0 * 0.95)
                {
                    last = now;
                    if (backend is HardwareProcessBackend hardware)
                    {
                        var fullRate = engine.AssistedWorkRunning || engine.DiscoveringTachometers ||
                            sessions.Any(session => session.Kind is ClientKind.Cli or ClientKind.Mcp || (session.Kind is ClientKind.Ui && !session.Hidden));
                        hardware.Configure(HardwarePollingPolicy.For(engine.Document, fullRate));
                    }
                    var waiting = snapshotRefresh;
                    var refresh = waiting is not null && engine.NeedsSnapshotRefresh;
                    var previous = engine.Snapshot.Sequence;
                    // Use the normal engine read slot and timeout, even with several waiting clients.
                    var tickStarted = time.GetTimestamp();
                    engine.Tick(TimeSpan.FromSeconds(Math.Min(delta, 2)), refresh);
                    if (Verbose) trace.Tick(time.GetElapsedTime(tickStarted), engine.Document.Settings.UpdateIntervalMilliseconds);
                    if (waiting is not null && (engine.Snapshot.Sequence != previous || !refresh))
                    {
                        snapshotRefresh = null;
                        waiting.SetResult(engine.Snapshot);
                    }
                }
            }
        }
    }

    private async Task AcceptAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            var pipe = NamedPipeServerStreamAcl.Create(options.PipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                0, 0, security, additionalAccessRights: PipeAccessRights.ChangePermissions);
            try { await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false); }
            catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
            lock (gate)
            {
                var session = new Session(pipe, lifetime.Token);
                sessions.Add(session);
                session.Completion = Task.Run(() => RunSessionAsync(session));
            }
        }
    }

    private async Task RunSessionAsync(Session session)
    {
        using var pipe = session.Pipe;
        using var stop = session.Stop;
        var ct = stop.Token;
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var output = WriteAsync();
        try
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                PipeRequest? request;
                try { request = JsonSerializer.Deserialize(line, FantecJsonContext.Type<PipeRequest>()); }
                catch (JsonException) { break; }
                if (request is null) break;
                var arrived = Stopwatch.GetTimestamp();
                Task<Snapshot>? refresh;
                lock (gate)
                {
                    var waited = Stopwatch.GetElapsedTime(arrived);
                    var before = engine.Snapshot;
                    if (Handle(session, request, out refresh) is { } reply)
                    {
                        session.Send(reply);
                        Trace(session, request, reply, waited, Stopwatch.GetElapsedTime(arrived) - waited, before);
                    }
                }
                if (refresh is null) continue;
                var sample = await refresh.WaitAsync(ct).ConfigureAwait(false);
                var resumed = Stopwatch.GetTimestamp();      // the wait for a fresh read is not queueing
                lock (gate)
                {
                    var waited = Stopwatch.GetElapsedTime(resumed);
                    var reply = Handle(session, request, out _, sample)!;
                    session.Send(reply);
                    Trace(session, request, reply, waited, Stopwatch.GetElapsedTime(resumed) - waited, sample);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            lock (gate) sessions.Remove(session);
            stop.Cancel();
            await output.ConfigureAwait(false);
        }

        async Task WriteAsync()
        {
            try
            {
                await foreach (var packet in session.Messages.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    var text = JsonSerializer.Serialize(packet.Message, FantecJsonContext.Type<PipeMessage>());
                    if (!packet.Shutdown)
                    {
                        await writer.WriteLineAsync(text.AsMemory(), ct).ConfigureAwait(false);
                        continue;
                    }
                    try
                    {
                        if (requestWindowsStop is not null) await requestWindowsStop().ConfigureAwait(false);
                        await writer.WriteLineAsync(text.AsMemory(), ct).ConfigureAwait(false);
                    }
                    finally { Stop(); }
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { stop.Cancel(); }
        }
    }

    private void Broadcast<T>(string name, T data, bool uiOnly = false)
    {
        if (sessions.Count == 0) return;
        var push = new Packet(new PipeMessage(Event: name, Data: FantecJsonContext.Element(data)));
        foreach (var session in sessions)
            if (session.Kind is { } kind && (!uiOnly || kind == ClientKind.Ui)) session.Send(push);
    }

    private bool Verbose => engine.Document.Settings.VerboseLog;

    private void Trace(Session session, PipeRequest request, Packet reply, TimeSpan waited, TimeSpan handled, Snapshot before)
    {
        if (!Verbose || session.Kind is not { } kind || request.Method == "hello") return;
        PipeArguments? args = null;
        try { args = request.Params?.Deserialize(FantecJsonContext.Type<PipeArguments>()); }
        catch (JsonException) { }
        trace.Request(kind, request.Method, args, waited, handled, reply.Message.Error?.Code.ToString(), before, clock.GetUtcNow());
    }

    private Packet? Handle(Session session, PipeRequest request, out Task<Snapshot>? refresh, Snapshot? sample = null)
    {
        refresh = null;
        try
        {
            var args = request.Params?.Deserialize(FantecJsonContext.Type<PipeArguments>()) ?? new();
            if (session.Kind is null)
            {
                if (request.Method != "hello" || args.Kind is not { } kind || !Enum.IsDefined(kind))
                    throw new FantecException(ErrorCode.Invalid, "The first request must identify its client kind.");
                session.Kind = kind;
                return Reply(request, true);
            }
            if (sample is null && request.Method == "getSnapshot" && engine.NeedsSnapshotRefresh)
            {
                refresh = (snapshotRefresh ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return null;
            }
            var result = Dispatch(session, request.Method, args, sample);
            return new Packet(new PipeMessage(request.Id, result), request.Method == "shutdown");
        }
        catch (FanControlException ex)
        {
            engine.Log(EventLevel.Warning, ex.Message);
            return Error(request, ErrorCode.Busy, ex.Message);
        }
        catch (FantecException ex) { return Error(request, ex.Code, ex.Message); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException or NullReferenceException)
        { return Error(request, ErrorCode.Invalid, ex is NullReferenceException ? "Invalid null member." : ex.Message); }
        catch (FileNotFoundException ex) { return Error(request, ErrorCode.NotFound, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return Error(request, ErrorCode.Invalid, ex.Message); }
        catch (Exception ex)
        {
            engine.Log(EventLevel.Error, $"Operation '{request.Method}' failed. {ex.Message}");
            return Error(request, ErrorCode.Internal, "The service could not complete this operation.");
        }
    }

    private JsonElement Dispatch(Session session, string method, PipeArguments a, Snapshot? sample)
    {
        var store = engine.Store;
        return method switch
        {
            "getDocument" => Element(engine.Document),
            "getSnapshot" => Element(sample ?? engine.Snapshot),
            "getHistory" => Element(engine.GetHistory(Required(a.Ids, "ids"))),
            "getEvents" => Element(engine.Events(a.Max ?? 100)),
            "getSavedProfile" => Element(store.SavedProfile),
            "upsertFan" => Element(engine.UpsertFan(Required(a.Fan, "fan"))),
            "upsertCurve" => Mutate(() => store.Edit(doc => doc with { Curves = Upsert(doc.Curves, Required(a.Curve, "curve"), x => x.Id) })),
            "deleteCurve" => Mutate(() => store.Edit(doc => doc with { Curves = Delete(doc.Curves, Required(a.Id, "id"), x => x.Id) })),
            "reorderFans" => Element(engine.ReorderFans(Required(a.Ids, "ids"))),
            "reorderCurves" => Element(engine.ReorderCurves(Required(a.Ids, "ids"))),
            "upsertCustomSensor" => Mutate(() => store.Edit(doc => doc with
            {
                CustomSensors = Upsert(doc.CustomSensors, Required(a.Sensor, "sensor"), x => x.Id)
            })),
            "deleteCustomSensor" => Mutate(() => store.Edit(doc => doc with
            {
                CustomSensors = Delete(doc.CustomSensors, Required(a.Id, "id"), x => x.Id)
            })),
            "updateSettings" => Mutate(() => store.Edit(doc => doc with { Settings = Required(a.Settings, "settings") })),
            "evaluateCurve" => Element(engine.Evaluate(Required(a.Curve, "curve"), a.Temperature ?? throw Missing("temperature"))),
            "undo" => Mutate(store.Undo),
            "redo" => Mutate(store.Redo),
            "discardDraft" => Mutate(store.Discard),
            "restoreLastUnsaved" => Mutate(store.RestoreLastUnsaved),
            "dismissDraftNotice" => Element(store.Dismiss()),
            "saveSlot" => Mutate(() => store.SaveSlot(Index(a))),
            "loadSlot" => Element(engine.LoadSlot(Index(a))),
            "renameSlot" => Mutate(() => store.RenameSlot(Index(a), Required(a.Name, "name"))),
            "clearSlot" => Mutate(() => store.ClearSlot(Index(a))),
            "addSlot" => Mutate(store.AddSlot),
            "exportFile" => WithAction(() => session.Pipe.RunAsClient(() => store.Export(Required(a.Path, "path")))),
            "importFile" => Mutate(() => store.Import(AsClient(session, () => DocumentStore.ReadDocument(Required(a.Path, "path"))))),
            "importFanControl" => ImportFanControl(session, a),
            "setPaused" => WithAction(() => engine.SetPaused(a.Paused ?? throw Missing("paused"))),
            "boost" => WithAction(() => engine.Boost(a.Duty ?? throw Missing("duty"), a.Seconds ?? throw Missing("seconds"))),
            "overrideFan" => WithAction(() => engine.Override(Required(a.FanId, "fanId"), a.Duty ?? throw Missing("duty"),
                a.Seconds ?? throw Missing("seconds"))),
            "refreshSensors" => WithAction(engine.InvalidateSensors),
            "setWindowHidden" => WithAction(() => session.Hidden = a.Hidden ?? throw Missing("hidden")),
            "startCalibration" => StartAssisted(() => engine.StartCalibration(Required(a.FanIds, "fanIds"))),
            "cancelCalibration" => WithAction(engine.CancelCalibration),
            "startPairing" => StartAssisted(() => engine.StartPairing(Required(a.FanIds, "fanIds"))),
            "cancelPairing" => WithAction(engine.CancelPairing),
            "getBiosTargets" => Element(HwmSetupData.GetTargets()),
            "planBiosExport" => Element(HwmSetupData.Plan(Required(a.TargetId, "targetId"), engine.Document,
                // Hardware readings under their own names, plus custom sensors, whose live values pick a substitute source.
                a.Assignments, a.BaseImageBase64, [.. engine.RawSensors, .. CustomReadings()])),
            "shutdown" => Element(true),
            _ => throw new FantecException(ErrorCode.NotFound, $"Unknown method '{method}'.")
        };
    }

    private IEnumerable<SensorReading> CustomReadings()
    {
        var custom = engine.Document.CustomSensors.Select(sensor => sensor.Id).ToHashSet(StringComparer.Ordinal);
        return engine.Snapshot.Sensors.Where(sensor => custom.Contains(sensor.Id));
    }

    private JsonElement ImportFanControl(Session session, PipeArguments arguments)
    {
        engine.RequireIdle();
        var (document, report) = AsClient(session, () => FanControlImport.Read(Required(arguments.Path, "path"), engine.Document, engine.RawSensors));
        engine.Store.Import(document);
        return Element(report);
    }

    private static T AsClient<T>(Session session, Func<T> operation)
    {
        T result = default!;
        session.Pipe.RunAsClient(() => result = operation());
        return result;
    }

    private JsonElement Mutate(Func<Document> action)
    {
        engine.RequireIdle();
        return Element(action());
    }

    private JsonElement StartAssisted(Action action)
    {
        engine.RequireIdle();
        if (backend is HardwareProcessBackend hardware)
        {
            hardware.Configure(HardwarePollingPolicy.For(engine.Document, fullRate: true));
            engine.InvalidateSensors();
        }
        return WithAction(action);
    }

    private static JsonElement WithAction(Action action) { action(); return Element(true); }
    private static JsonElement Element<T>(T value) => FantecJsonContext.Element(value);
    private static int Index(PipeArguments arguments) => arguments.Index ?? throw Missing("index");
    private static T Required<T>(T? value, string name) where T : class => value ?? throw Missing(name);
    private static FantecException Missing(string name) => new(ErrorCode.Invalid, $"Missing '{name}' argument.");
    private static Packet Reply<T>(PipeRequest request, T value) => new(new PipeMessage(request.Id, Element(value)));
    private static Packet Error(PipeRequest request, ErrorCode code, string message) => new(new PipeMessage(request.Id, Error: new(code, message)));

    private static T[] Upsert<T>(IReadOnlyList<T> items, T item, Func<T, string> key) => items.Any(x => key(x) == key(item))
        ? items.Select(x => key(x) == key(item) ? item : x).ToArray() : [.. items, item];

    private static T[] Delete<T>(IReadOnlyList<T> items, string id, Func<T, string> key)
    {
        var remaining = items.Where(x => key(x) != id).ToArray();
        return remaining.Length != items.Count ? remaining : throw new FantecException(ErrorCode.NotFound, $"'{id}' was not found.");
    }

    private sealed record Packet(PipeMessage Message, bool Shutdown = false);

    private sealed class Session(NamedPipeServerStream pipe, CancellationToken ct)
    {
        public NamedPipeServerStream Pipe { get; } = pipe;
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(ct);
        public Channel<Packet> Messages { get; } = Channel.CreateBounded<Packet>(new BoundedChannelOptions(128) { SingleReader = true });
        public ClientKind? Kind { get; set; }
        public bool Hidden { get; set; }                  // a window kept open in the background
        public Task Completion { get; set; } = Task.CompletedTask;
        public void Send(Packet packet)
        {
            if (!Messages.Writer.TryWrite(packet)) Stop.Cancel();
        }
    }
}
