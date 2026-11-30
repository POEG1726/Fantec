using Fantec.Contracts;

namespace Fantec.Core;

public sealed class ControlEngine
{
    private readonly IControlBackend backend;
    private readonly TimeProvider clock;
    private readonly Func<string, bool> processRunning;
    private readonly EventJournal events;
    private readonly SensorEvaluator sensors = new();
    private readonly CurveEvaluator curves = new();
    private readonly Queue<Snapshot> history = new();
    private readonly Dictionary<string, OperatingState> fans = new();
    private readonly Dictionary<string, TimedDuty> overrides = new();
    private readonly HashSet<CriticalRule> critical = new();
    private readonly HashSet<string> seenControls = [];
    private readonly Dictionary<string, DateTimeOffset> discoveryWindows = [];
    private IReadOnlyList<SensorReading> rawSensors = [];
    private IReadOnlyList<SensorReading> storage = [];
    private DateTimeOffset nextStorage;
    private DateTimeOffset lastControl;
    private DateTimeOffset nextSnapshot;
    private readonly DateTimeOffset started;
    private TimedDuty? boost;
    private BatchCalibration? calibration;
    private AutoPairing? pairing;
    private bool suspended;
    private long sequence;

    public ControlEngine(IControlBackend backend, string dataDirectory, Document seed, TimeProvider clock,
        Func<string, bool>? processRunning = null)
    {
        this.backend = backend;
        this.clock = clock;
        this.processRunning = processRunning ?? (_ => false);
        Store = new(dataDirectory, seed, clock);
        Store.Changed += OnDocumentChanged;
        events = new EventJournal(dataDirectory);
        lastControl = started = clock.GetUtcNow();
        lastDocument = Store.Current;
        seenControls.UnionWith(Store.KnownControlIds);
        RefreshSensors();
        Publish(started, sensors.Evaluate(rawSensors, Document, started));
    }

    public DocumentStore Store { get; }
    public Document Document => Store.Current;
    public Snapshot Snapshot { get; private set; } = new();
    public TelemetryFrame? Telemetry { get; private set; }
    public IReadOnlyList<SensorReading> RawSensors => rawSensors;
    public bool Paused { get; private set; }
    public bool DiscoveringTachometers => discoveryWindows.Count != 0;
    public bool AssistedWorkRunning => calibration?.IsRunning == true || pairing?.IsRunning == true;
    public bool NeedsSnapshotRefresh => !suspended && !AssistedWorkRunning && backend.SnapshotReadNeeded;
    public bool NeedsTelemetry => !suspended && (Telemetry is null || NeedsSnapshotRefresh);
    public event Action<Document>? DocumentChanged;
    public event Action<Snapshot>? SnapshotReceived;
    public event Action<EventEntry>? EventLogged;

    public void Tick(TimeSpan elapsed, bool refreshSnapshot = false, bool includeTelemetry = false)
    {
        if (suspended) return;
        var now = clock.GetUtcNow();
        backend.Advance(elapsed);
        var snapshotDue = now.AddMilliseconds(20) >= nextSnapshot;
        IReadOnlyList<SensorReading>? readings = null;
        IReadOnlyList<TelemetryReading>? telemetry = null;
        if (snapshotDue)
        {
            telemetry = ReadSensors(forSnapshot: refreshSnapshot, includeTelemetry: includeTelemetry);
            readings = sensors.Evaluate(rawSensors, Document, now);
            if (AssistedWorkRunning && EvaluateCritical(Document.Settings, readings.ToDictionary(x => x.Id)))
            {
                CancelCalibration();
                CancelPairing();
            }
        }
        var assisted = AssistedWorkRunning;
        if (calibration?.IsRunning == true)
        {
            calibration.Tick(elapsed);
            if (!calibration.IsRunning)
            {
                if (calibration.Results.Count != 0)
                {
                    Store.Edit(doc => doc with { Fans = doc.Fans.Select(fan => calibration.Results.TryGetValue(fan.Id, out var result)
                        ? fan with { Calibration = result, StartDuty = result.StartDuty, StopDuty = result.StopDuty } : fan).ToArray() });
                    Log(EventLevel.Info, "Fan calibration completed.");
                }
                if (calibration.Error is { } error)
                    Log(EventLevel.Warning, error);
                else
                    foreach (var fan in calibration.Progress.Fans.Where(fan => fan.Error is not null))
                        Log(EventLevel.Warning, fan.Error!, fan.FanId);
            }
        }
        if (pairing?.IsRunning == true)
        {
            pairing.Tick(elapsed);
            if (!pairing.IsRunning)
            {
                if (pairing.Succeeded)
                {
                    var results = pairing.Progress.Results.ToDictionary(x => x.FanId);
                    Store.Edit(doc =>
                    {
                        var claimed = results.Values.Select(x => x.SpeedSensorId).OfType<string>().ToHashSet();
                        return doc with { Fans = doc.Fans.Select(fan => results.TryGetValue(fan.Id, out var result)
                            ? fan with { SpeedSensorId = result.SpeedSensorId }
                            : fan.SpeedSensorId is { } speed && claimed.Contains(speed) ? fan with { SpeedSensorId = null } : fan).ToArray() };
                    });
                    Log(EventLevel.Info, "Automatic fan pairing completed.");
                }
                else Log(EventLevel.Warning, pairing.Error ?? "Automatic fan pairing failed. Previous control was restored.");
            }
        }

        if (readings is null) return;
        if (!Paused && !assisted) ApplyProfileRule(now);
        Publish(now, readings, assisted, telemetry);
    }

    public void RefreshSensors() => ReadSensors(force: false);

    private IReadOnlyList<TelemetryReading>? ReadSensors(bool force = false, bool forSnapshot = false, bool includeTelemetry = false)
    {
        IReadOnlyList<TelemetryReading>? telemetry = null;
        var readings = includeTelemetry ? backend.ReadWithTelemetry(forSnapshot, out telemetry)
            : forSnapshot ? backend.ReadSnapshotSensors() : force ? backend.RefreshSensors() : backend.ReadSensors();
        var now = clock.GetUtcNow();
        var pairs = DiscoveryPairs(readings, now);
        Store.DiscoverFans(backend.Fans, pairs);
        foreach (var warning in backend.DrainWarnings()) Log(EventLevel.Warning, warning);
        if (now >= nextStorage)
        {
            storage = Document.Settings.ExcludeUsbStorage
                ? readings.Where(x => IsStorage(x) && !x.Id.Contains("usb", StringComparison.OrdinalIgnoreCase)).ToArray()
                : readings.Where(IsStorage).ToArray();
            nextStorage = now.AddSeconds(Document.Settings.StorageIntervalSeconds);
        }
        rawSensors = readings.Where(x => !IsStorage(x)).Concat(storage).ToArray();
        return telemetry;
    }

    private Dictionary<string, string> DiscoveryPairs(IReadOnlyList<SensorReading> readings, DateTimeOffset now)
    {
        var pairs = new Dictionary<string, string>();
        if (!backend.PairOnDiscovery) return pairs;

        var controls = backend.Fans;
        var assigned = Document.Fans.Select(fan => fan.SpeedSensorId).OfType<string>().ToHashSet();
        var positive = readings.Where(sensor => sensor.Kind == SensorKind.FanSpeed && sensor.Value is > 0 and var rpm && double.IsFinite(rpm))
            .Select(sensor => sensor.Id).ToHashSet();
        var uniqueTachs = controls.Where(fan => fan.SpeedSensorId is not null)
            .GroupBy(fan => fan.SpeedSensorId!).Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();

        foreach (var fan in controls)
        {
            if (seenControls.Add(fan.Id) && fan.SpeedSensorId is not null) discoveryWindows[fan.Id] = now.AddSeconds(5);
            if (!discoveryWindows.TryGetValue(fan.Id, out var until) || now > until ||
                fan.SpeedSensorId is not { } tach || !uniqueTachs.Contains(tach) || assigned.Contains(tach)) continue;
            if (fan.Role != FanRole.Gpu && !positive.Contains(tach)) continue;
            pairs[fan.Id] = tach;
            assigned.Add(tach);
            discoveryWindows.Remove(fan.Id);
        }
        foreach (var id in discoveryWindows.Where(window => now > window.Value).Select(window => window.Key).ToArray())
            discoveryWindows.Remove(id);
        return pairs;
    }

    private static bool IsStorage(SensorReading reading) =>
        reading.Group.Equals("Storage", StringComparison.OrdinalIgnoreCase);

    public void InvalidateSensors()
    {
        nextStorage = default;
        ReadSensors(force: true);
    }

    public void ResetMinMax() => sensors.ResetMinMax();

    public Document LoadSlot(int index)
    {
        RequireIdle();
        var document = Store.LoadSlot(index, manual: true);
        Log(EventLevel.Info, $"Loaded profile {index + 1}.");
        return document;
    }

    public void SetPaused(bool paused)
    {
        if (paused) RestoreOutputs();
        else Store.ResumeProfileRules();
        Paused = paused;
        Log(EventLevel.Info, paused ? "Fan control paused." : "Fan control and automatic profile rules resumed.");
    }

    public void SetSuspended(bool value)
    {
        if (value) RestoreOutputs();
        suspended = value;
        lastControl = clock.GetUtcNow();
    }

    public void RestoreOutputs()
    {
        try
        {
            if (calibration?.IsRunning == true) calibration.Cancel();
            if (pairing?.IsRunning == true) pairing.Cancel();
        }
        finally
        {
            fans.Clear();
            backend.Restore();
        }
    }

    public void Boost(double duty, double seconds)
    {
        RequireIdle();
        boost = Timed(duty, seconds);
    }

    public void Override(string fanId, double duty, double seconds)
    {
        RequireIdle();
        _ = FindFan(fanId);
        if (Timed(duty, seconds) is { } next) overrides[fanId] = next;
        else overrides.Remove(fanId);
    }

    private TimedDuty? Timed(double duty, double seconds)
    {
        DocumentValidation.Finite(seconds);
        if (seconds <= 0) return null;
        DocumentValidation.Range(duty, 0, 100);
        DocumentValidation.Range(seconds, 0, TimeSpan.FromDays(365).TotalSeconds);
        return new TimedDuty(duty, clock.GetUtcNow().AddSeconds(seconds));
    }

    public Fan FindFan(string id) => Document.Fans.FirstOrDefault(fan => fan.Id == id)
        ?? throw new FantecException(ErrorCode.NotFound, $"Fan '{id}' was not found.");

    public Document UpsertFan(Fan requested)
    {
        RequireIdle();
        var current = FindFan(requested.Id);
        var fan = requested with { Name = DocumentValidation.Nickname(requested.Name), SystemName = current.SystemName };
        if ((current.Role == FanRole.Pump) != (fan.Role == FanRole.Pump))
            fan = fan with { Calibration = null, StartDuty = 0, StopDuty = 0 };
        var changed = Store.Edit(doc => doc with { Fans = doc.Fans.Select(x => x.Id == fan.Id ? fan : x).ToArray() });
        discoveryWindows.Remove(fan.Id);
        return changed;
    }

    public void StartCalibration(IReadOnlyList<string> fanIds)
    {
        RequireAssistedReady();
        var selected = SelectFans(fanIds);
        calibration = new BatchCalibration(backend, selected, Document.Settings, clock,
            sensor => LogIgnoredTemperature("calibration", sensor), Document.Fans);
        Log(EventLevel.Info, "Fan calibration started.");
    }

    public void CancelCalibration()
    {
        if (calibration?.IsRunning != true) return;
        calibration.Cancel();
        Log(EventLevel.Info, "Fan calibration cancelled.");
    }

    public void StartPairing(IReadOnlyList<string> fanIds)
    {
        RequireAssistedReady();
        pairing = new AutoPairing(backend, SelectFans(fanIds), Document.Settings,
            sensor => LogIgnoredTemperature("pairing", sensor), Document.Fans);
        Log(EventLevel.Info, "Automatic fan pairing started.");
    }

    private void LogIgnoredTemperature(string operation, SensorReading sensor) =>
        Log(EventLevel.Info, $"The {operation} temperature guard is ignoring '{sensor.Name}' ({sensor.Group}) for this run.", sensor.Id);

    public void CancelPairing()
    {
        if (pairing?.IsRunning != true) return;
        pairing.Cancel();
        Log(EventLevel.Info, "Automatic fan pairing cancelled.");
    }

    public void RequireIdle()
    {
        if (AssistedWorkRunning) throw new FantecException(ErrorCode.Busy, "An assisted operation is running.");
    }

    private void RequireAssistedReady()
    {
        RequireIdle();
        if (Paused || suspended) throw new FantecException(ErrorCode.Busy, "Fan control is paused.");
        if (critical.Count != 0) throw new FantecException(ErrorCode.Busy, "A critical temperature override is active.");
    }

    private Fan[] SelectFans(IReadOnlyList<string> ids)
    {
        DocumentValidation.Require(ids.Count > 0, "Select at least one fan.");
        var installed = backend.Fans.Select(x => x.Id).ToHashSet();
        var selection = ids.Distinct().Select(FindFan).ToArray();
        var missing = selection.FirstOrDefault(fan => !installed.Contains(fan.Id));
        if (missing is not null)
            throw new FantecException(ErrorCode.NotFound, $"Fan '{missing.DisplayName}' is unavailable.");
        return selection;
    }

    public IReadOnlyList<EventEntry> Events(int max)
    {
        DocumentValidation.Range(max, 0, 10000);
        return events.Latest(max);
    }

    public History GetHistory(IReadOnlyList<string> ids)
    {
        var selected = (ids.Count == 0
            ? Snapshot.Sensors.Select(x => x.Id).Concat(Snapshot.Fans.Select(x => x.Id)).Concat(Snapshot.Curves.Select(x => x.Id))
            : ids).Distinct().ToArray();
        var snapshots = history.ToArray();
        return new History(snapshots.FirstOrDefault()?.When ?? clock.GetUtcNow(), 1, selected.Select(id =>
            new HistorySeries(id, snapshots.Select(s => s.Sensors.FirstOrDefault(x => x.Id == id)?.Value
                ?? s.Curves.FirstOrDefault(x => x.Id == id)?.Output
                ?? s.Fans.FirstOrDefault(x => x.Id == id)?.Duty).ToArray())).ToArray());
    }

    public double? Evaluate(Curve curve, double temperature)
    {
        DocumentValidation.ValidateCurve(curve);
        DocumentValidation.Finite(temperature);
        var definitions = Document.Curves.ToDictionary(x => x.Id);
        definitions[curve.Id] = curve;
        var visiting = new HashSet<string>();
        var preview = new CurveEvaluator();
        double Read(Curve candidate)
        {
            if (!visiting.Add(candidate.Id)) return double.NaN;
            var value = preview.Evaluate(candidate, temperature, clock.GetUtcNow(), true,
                (id, unit) => definitions.TryGetValue(id, out var child) && child.Unit == unit ? Read(child) : double.NaN,
                (id, unit) => Snapshot.Fans.FirstOrDefault(x => x.Id == id) is { } f
                    ? (unit == CurveUnit.Percent ? f.Duty ?? EffectiveDuty(f.Id) : f.Rpm ?? double.NaN)
                    : double.NaN);
            visiting.Remove(candidate.Id);
            return value;
        }
        return ControlMath.Finite(Read(curve));
    }

    public void Log(EventLevel level, string message, string? id = null)
    {
        var entry = new EventEntry(clock.GetUtcNow(), level, message, id);
        events.Add(entry);
        EventLogged?.Invoke(entry);
    }

    private void OnDocumentChanged(Document doc)
    {
        seenControls.UnionWith(doc.Fans.Select(fan => fan.Id));
        if (discoveryWindows.Count > 0)
            foreach (var fan in doc.Fans.Where(fan => fan.SpeedSensorId is not null)) discoveryWindows.Remove(fan.Id);
        if (!ReferenceEquals(lastDocument?.Curves, doc.Curves) || !ReferenceEquals(lastDocument?.Fans, doc.Fans)) curves.Reset();
        if (!ReferenceEquals(lastDocument?.CustomSensors, doc.CustomSensors)) sensors.ResetCustomState();
        if (!ReferenceEquals(lastDocument?.Settings, doc.Settings)) nextStorage = default;
        lastDocument = doc;
        DocumentChanged?.Invoke(doc);
    }

    private Document? lastDocument;

    private void ApplyProfileRule(DateTimeOffset now)
    {
        if (Store.ProfileRulesSuspended) return;
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, clock.LocalTimeZone).DateTime);
        foreach (var rule in Document.Settings.ProfileRules.Where(x => x.Enabled).OrderBy(x => x.Priority))
        {
            if (!Document.Slots.Any(slot => slot.Index == rule.SlotIndex && slot.HasData)) continue;
            if (rule.ProcessName is { Length: > 0 } name && !processRunning(name)) continue;
            if (rule.From is { } from && rule.To is { } to && from > to)
            {
                if (local < from && local >= to) continue;
            }
            else if ((rule.From is { } start && local < start) || (rule.To is { } end && local >= end)) continue;
            if (Document.ActiveSlot != rule.SlotIndex)
            {
                Store.LoadSlot(rule.SlotIndex);
                Log(EventLevel.Info, $"Profile rule '{rule.Id}' loaded profile {rule.SlotIndex + 1}.");
            }
            break;
        }
    }

    private void Publish(DateTimeOffset now, IReadOnlyList<SensorReading> readings, bool assisted = false,
        IReadOnlyList<TelemetryReading>? telemetry = null)
    {
        var doc = Document;
        var read = readings.ToDictionary(x => x.Id);
        var definitions = doc.Curves.ToDictionary(x => x.Id);
        var configured = doc.Fans.ToDictionary(x => x.Id);
        var installed = backend.Fans.ToDictionary(x => x.Id);
        var curveReadings = new Dictionary<string, CurveReading>();
        var fanReadings = new Dictionary<string, FanReading>();
        var visitedCurves = new HashSet<string>();
        var visitedFans = new HashSet<string>();
        var settle = Math.Clamp((now - lastControl).TotalSeconds, 0, 2);
        var criticalNow = EvaluateCritical(doc.Settings, read);
        var firmware = Paused || suspended || (now - started).TotalSeconds < doc.Settings.StartupDelaySeconds;
        if (boost is { } timed && timed.Until <= now) boost = null;
        foreach (var id in overrides.Where(x => x.Value.Until <= now).Select(x => x.Key).ToArray()) overrides.Remove(id);

        double ReadCurve(string id, CurveUnit unit)
        {
            if (!definitions.TryGetValue(id, out var curve) || curve.Unit != unit) return double.NaN;
            if (curveReadings.TryGetValue(id, out var known)) return known.Output ?? double.NaN;
            if (!visitedCurves.Add(id)) return double.NaN;
            var input = CurveEvaluator.Source(curve) is { } source ? read.GetValueOrDefault(source)?.Value : null;
            var value = curves.Evaluate(curve, input ?? double.NaN, now, false, ReadCurve, (fanId, syncUnit) =>
            {
                if (fanId is null || !configured.TryGetValue(fanId, out var fan)) return double.NaN;
                var followed = ReadFan(fan);
                return syncUnit == CurveUnit.Rpm ? followed.Rpm ?? double.NaN
                    : followed.Duty ?? (installed.ContainsKey(fan.Id) ? backend.GetEffectiveDuty(fan.Id) : double.NaN);
            });
            visitedCurves.Remove(id);
            curveReadings[id] = new CurveReading { Id = id, Input = input, Output = ControlMath.Finite(value) };
            return value;
        }

        FanReading ReadFan(Fan fan)
        {
            if (fanReadings.TryGetValue(fan.Id, out var known)) return known;
            var rpm = fan.SpeedSensorId is { } speed ? read.GetValueOrDefault(speed)?.Value : null;
            var actual = installed.ContainsKey(fan.Id) ? backend.GetActualDuty(fan.Id) : null;
            var reading = new FanReading
            {
                Id = fan.Id, Rpm = rpm, Status = FanStatus.Firmware, Actual = actual,
                InHiddenGroup = fan.Hidden || (doc.Settings.HideUnpaired && fan.SpeedSensorId is null)
            };
            if (!installed.TryGetValue(fan.Id, out var control))
            {
                fanReadings[fan.Id] = reading;
                return reading;
            }
            if (!visitedFans.Add(fan.Id)) return reading;
            var duty = backend.GetDuty(fan.Id);
            var overrideDuty = overrides.GetValueOrDefault(fan.Id);
            if (assisted)
            {
                reading = reading with { Duty = duty, Target = duty, Status = duty is null ? FanStatus.Firmware : FanStatus.Calibrating };
            }
            else if (firmware || (boost is null && overrideDuty is null &&
                (!fan.Enabled || (!criticalNow && fan.ManualDuty is null && string.IsNullOrEmpty(fan.CurveId)))))
            {
                if (duty is not null)
                {
                    if (!TrySetDuty(fan, null))
                        reading = reading with { Duty = duty, Status = FanStatus.ControlFailed };
                }
                if (reading.Status == FanStatus.Firmware) fans.Remove(fan.Id);
            }
            else
            {
                var state = fans.GetValueOrDefault(fan.Id);
                if (state is null) fans[fan.Id] = state = new();
                var previous = duty ?? actual ?? backend.GetEffectiveDuty(fan.Id);
                var status = FanStatus.Following;
                double value;
                if (criticalNow) { value = 100; status = FanStatus.Critical; }
                else if (overrideDuty is not null) { value = overrideDuty.Duty; status = FanStatus.Override; }
                else if (boost is { } active) { value = active.Duty; status = FanStatus.Boost; }
                else if (fan.ManualDuty is { } manual) { value = manual; status = FanStatus.Manual; }
                else if (fan.CurveId is { } id && definitions.TryGetValue(id, out var definition))
                {
                    value = ReadCurve(id, definition.Unit);
                    if (definition.Unit == CurveUnit.Rpm) value = DutyForRpm(fan.Calibration, value, previous);
                }
                else value = double.NaN;

                if (!double.IsFinite(value)) { value = 100; status = FanStatus.SensorMissing; }
                var direct = status is FanStatus.Critical or FanStatus.SensorMissing;
                var pumpFloor = fan.Role == FanRole.Pump ? doc.Settings.PumpMinimumDuty : 0;
                var target = direct ? value : Pipeline(fan, state, value, previous, rpm, now, status, pumpFloor);
                var applied = direct ? target : Math.Clamp(target, Math.Max(0, previous - fan.StepDown * settle),
                    Math.Min(100, previous + fan.StepUp * settle));
                applied = Math.Max(applied, pumpFloor);

                if (rpm == 0 && applied > 0 && applied >= fan.StartDuty && !backend.ControlFailed(fan.Id))
                {
                    if (state.StoppedSince is null)
                    {
                        state.StoppedSince = now;
                        state.StallWait = StallWait(control, actual, applied, fan.StartDuty);
                    }
                    if ((now - state.StoppedSince.Value).TotalSeconds >= state.StallWait && !direct)
                    {
                        applied = 100;
                        target = 100;
                        status = FanStatus.Stalled;
                    }
                    if ((now - state.StoppedSince.Value).TotalSeconds >= state.StallWait && !state.StallAlerted)
                    {
                        state.StallAlerted = true;
                        Log(EventLevel.Error, $"Fan '{fan.DisplayName}' has stalled.", fan.Id);
                    }
                }
                else
                {
                    state.StoppedSince = null;
                    state.StallAlerted = false;
                }

                CheckDrift(fan, state, state.LastActual ?? previous, actual ?? applied, rpm, now);
                state.LastActual = actual;
                var accepted = duty == applied || TrySetDuty(fan, applied);
                reading = reading with
                {
                    Duty = accepted ? applied : duty, Target = target,
                    Status = accepted ? status : FanStatus.ControlFailed
                };
            }
            if (backend.ControlFailed(fan.Id)) reading = reading with { Status = FanStatus.ControlFailed };
            visitedFans.Remove(fan.Id);
            fanReadings[fan.Id] = reading;
            return reading;
        }

        foreach (var fan in doc.Fans) _ = ReadFan(fan);
        foreach (var curve in doc.Curves) _ = ReadCurve(curve.Id, curve.Unit);
        lastControl = now;
        nextSnapshot = nextSnapshot == default || now - nextSnapshot >= TimeSpan.FromSeconds(1)
            ? now.AddSeconds(1) : nextSnapshot.AddSeconds(1);
        Snapshot = new Snapshot
        {
            Sequence = ++sequence, When = now, Simulated = backend.Simulated, Paused = Paused,
            BoostSecondsRemaining = boost is { } b ? (b.Until - now).TotalSeconds : null,
            Fans = doc.Fans.OrderBy(x => x.Order).Select(fan => fanReadings[fan.Id]).ToArray(),
            Sensors = readings, Curves = doc.Curves.Select(curve => curveReadings[curve.Id]).ToArray(),
            Calibration = calibration?.Progress ?? new(), Pairing = pairing?.Progress ?? new()
        };
        if (telemetry is not null && doc.Settings.DisabledSources.Count != 0)
            telemetry = telemetry.Where(reading => !doc.Settings.DisabledSources.Contains(reading.Group, StringComparer.OrdinalIgnoreCase)).ToArray();
        Telemetry = telemetry is null ? null : new(Snapshot.Sequence, Snapshot.When, telemetry);
        history.Enqueue(Snapshot);
        while (history.Count > 600) history.Dequeue();
        SnapshotReceived?.Invoke(Snapshot);
    }

    private bool TrySetDuty(Fan fan, double? duty)
    {
        if (!fans.TryGetValue(fan.Id, out var state)) fans[fan.Id] = state = new();
        try
        {
            backend.SetDuty(fan.Id, duty);
            state.CommandFailed = false;
            return true;
        }
        catch (FanControlException error)
        {
            if (!state.CommandFailed) Log(EventLevel.Warning, $"Fan '{fan.DisplayName}' control failed. {error.Message}", fan.Id);
            state.CommandFailed = true;
            return false;
        }
    }

    private static double StallWait(BackendFan control, double? actual, double command, double startDuty)
    {
        if (actual is not { } observed) return 5;
        var threshold = startDuty > 0 ? startDuty : Math.Max(command, 1);
        if (observed >= threshold) return 5;
        var delay = control.OutputDelaySeconds.GetValueOrDefault();
        var ramp = control.OutputRampPercentPerSecond is > 0 and var speed
            ? Math.Max(0, Math.Min(threshold, command) - observed) / speed : 0;
        return 5 + Math.Clamp(delay + ramp, 0, 30);
    }

    private double EffectiveDuty(string id) => backend.Fans.Any(fan => fan.Id == id) ? backend.GetEffectiveDuty(id) : double.NaN;

    private bool EvaluateCritical(Settings settings, Dictionary<string, SensorReading> readings)
    {
        var enabled = settings.CriticalRules.Where(x => x.Enabled).ToHashSet();
        critical.IntersectWith(enabled);
        foreach (var rule in enabled)
        {
            if (readings.GetValueOrDefault(rule.SensorId)?.Value is not { } temperature) continue;
            if (temperature >= rule.Temperature && critical.Add(rule))
                Log(EventLevel.Warning, $"Critical temperature reached ({temperature:F1}°C).", rule.SensorId);
            else if (temperature <= rule.Temperature - 5 && critical.Remove(rule))
                Log(EventLevel.Info, "Critical temperature override cleared.", rule.SensorId);
        }
        return critical.Count != 0;
    }

    private static double Pipeline(Fan fan, OperatingState state, double value, double previous, double? rpm,
        DateTimeOffset now, FanStatus status, double pumpFloor)
    {
        var target = status is FanStatus.Override or FanStatus.Boost ? value : ControlMath.Offset(value, fan.Offset, fan.OffsetMode);
        if (!double.IsFinite(target)) return 100;
        var regions = fan.AvoidRegions.OrderBy(x => x.From).ToArray();
        for (var i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            var end = region.To;
            while (i + 1 < regions.Length && regions[i + 1].From < end) end = Math.Max(end, regions[++i].To);
            if (target > region.From && target < end)
                target = target - region.From < end - target ? region.From : end;
        }
        var minimum = Math.Max(fan.MinDuty, pumpFloor);
        var maximum = Math.Max(fan.MaxDuty, minimum);
        target = Math.Clamp(target, minimum, maximum);
        if (fan.Role != FanRole.Pump && target <= fan.StopDuty && minimum <= fan.StopDuty)
        {
            state.KickSince = null;
            return 0;
        }
        if (rpm is > 0 || (rpm is null && previous > 0))
        {
            state.KickSince = null;
            return target;
        }
        state.KickSince ??= now;
        return Math.Min(maximum, Math.Max(target, fan.StartDuty + (now - state.KickSince.Value).TotalSeconds * 5));
    }

    private static double DutyForRpm(Calibration? calibration, double rpm, double previous)
    {
        if (!double.IsFinite(rpm) || calibration is null) return double.NaN;
        if (rpm == 0) return 0;
        var rising = Inverse(calibration.Rising, rpm);
        var falling = Inverse(calibration.Falling, rpm);
        if (!double.IsFinite(rising)) return falling;
        return rising < previous && double.IsFinite(falling) ? falling : rising;
    }

    private static double Inverse(IReadOnlyList<CalibrationPoint> table, double rpm)
    {
        var sorted = table.Where(x => x.Rpm > 0).OrderBy(x => x.Rpm).ThenBy(x => x.Duty).ToArray();
        if (sorted.Length < 2) return double.NaN;
        if (rpm <= sorted[0].Rpm) return sorted[0].Duty;
        for (var i = 1; i < sorted.Length; i++)
            if (rpm <= sorted[i].Rpm)
                return ControlMath.Interpolate(rpm, sorted[i-1].Rpm, sorted[i].Rpm, sorted[i-1].Duty, sorted[i].Duty);
        return sorted[^1].Duty;
    }

    private void CheckDrift(Fan fan, OperatingState state, double prior, double applied, double? rpm, DateTimeOffset now)
    {
        if (rpm is not > 0 || fan.Calibration is not { } calibration || Math.Abs(prior - applied) > 0.5)
        {
            state.DriftSince = null;
            state.DriftAlerted = false;
            return;
        }
        bool OutsideTolerance(IReadOnlyList<CalibrationPoint> points)
        {
            var expected = ControlMath.Graph(applied, points.Select(x => new CurvePoint(x.Duty, x.Rpm)).ToArray());
            return double.IsFinite(expected) && Math.Abs(expected - rpm.Value) > Math.Max(100, expected * 0.2);
        }

        if (!OutsideTolerance(calibration.Rising) || !OutsideTolerance(calibration.Falling))
        {
            state.DriftSince = null;
            state.DriftAlerted = false;
            return;
        }
        state.DriftSince ??= now;
        if (!state.DriftAlerted && (now - state.DriftSince.Value).TotalSeconds >= 10)
        {
            state.DriftAlerted = true;
            Log(EventLevel.Warning, $"Fan '{fan.DisplayName}' differs from its calibrated speed.", fan.Id);
        }
    }

    private sealed class OperatingState
    {
        public DateTimeOffset? KickSince;
        public double? LastActual;
        public double StallWait;
        public bool CommandFailed;
        public DateTimeOffset? StoppedSince;
        public DateTimeOffset? DriftSince;
        public bool StallAlerted;
        public bool DriftAlerted;
    }

    private sealed record TimedDuty(double Duty, DateTimeOffset Until);
}
