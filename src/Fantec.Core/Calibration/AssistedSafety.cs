using Fantec.Contracts;

namespace Fantec.Core;

internal sealed class AssistedTemperatureGuard
{
    private readonly double _limit;
    private readonly HashSet<string> _ignored;

    public AssistedTemperatureGuard(IReadOnlyList<SensorReading> initial, Settings settings, string operation,
        Action<SensorReading>? onIgnored)
    {
        _limit = settings.CalibrationTemperatureLimit;
        _ignored = settings.SensorPreferences.Where(preference => preference.Hidden)
            .Select(preference => preference.Id).ToHashSet(StringComparer.Ordinal);

        var primary = initial.FirstOrDefault(sensor => IsHot(sensor) && IsPrimary(sensor.Group) && !_ignored.Contains(sensor.Id));
        if (primary is not null)
            throw new FantecException(ErrorCode.Invalid,
                $"Cannot start {operation} while {primary.Group} sensor '{primary.Name}' reads {primary.Value:0.##} °C (limit {_limit:0.##} °C).");

        var ignoredAtStart = initial.Where(sensor => sensor.Kind == SensorKind.Temperature &&
            (_ignored.Contains(sensor.Id) || IsHot(sensor))).DistinctBy(sensor => sensor.Id).ToArray();
        foreach (var sensor in ignoredAtStart)
        {
            _ignored.Add(sensor.Id);
            onIgnored?.Invoke(sensor);
        }
    }

    public SensorReading? Read(IReadOnlyList<SensorReading> readings) =>
        readings.FirstOrDefault(sensor => IsHot(sensor) && !_ignored.Contains(sensor.Id));

    private bool IsHot(SensorReading sensor) => sensor.Kind == SensorKind.Temperature && sensor.Value >= _limit;

    private static bool IsPrimary(string group) => group.Equals("CPU", StringComparison.OrdinalIgnoreCase) ||
        group.Equals("GPU", StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct TachometerGap(string SensorId, bool Expired);

internal sealed class AssistedTachometerGuard(IEnumerable<string> expected)
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);
    private readonly HashSet<string> _expected = expected.ToHashSet(StringComparer.Ordinal);
    private TimeSpan _elapsed;

    public void ExpectAvailable(IReadOnlyDictionary<string, double> values) => _expected.UnionWith(values.Keys);

    public TachometerGap? Check(IReadOnlyDictionary<string, double> values, TimeSpan elapsed)
    {
        var missing = _expected.FirstOrDefault(id => !values.ContainsKey(id));
        if (missing is null)
        {
            _elapsed = TimeSpan.Zero;
            return null;
        }

        _elapsed += elapsed;
        return new TachometerGap(missing, _elapsed >= Grace);
    }

    public static IReadOnlyDictionary<string, double> ReadValues(IReadOnlyList<SensorReading> readings)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var sensor in readings)
        {
            if (sensor.Kind == SensorKind.FanSpeed && sensor.Value is double rpm && double.IsFinite(rpm) && rpm >= 0)
                values[sensor.Id] = rpm;
        }

        return values;
    }
}

internal static class AssistedSafety
{
    public static string? Restore(IControlBackend backend, IEnumerable<(Fan Fan, double? Duty)> priorOutputs)
    {
        string? failure = null;
        foreach (var (fan, duty) in priorOutputs)
        {
            try
            {
                backend.SetDuty(fan.Id, duty);
            }
            catch (Exception error)
            {
                failure ??= $"Could not restore output '{fan.DisplayName}'. {error.Message}";
            }
        }

        return failure;
    }
}

internal sealed record ProtectedCoolingFan(Fan Fan, string? Tachometer, double? RecoveryDuty);

internal sealed class AssistedCoolingGuard
{
    private readonly ProtectedCoolingFan[] _protected;

    public AssistedCoolingGuard(IControlBackend backend, IReadOnlyList<Fan> fans, double pumpMinimum)
    {
        var detected = backend.Fans.ToDictionary(fan => fan.Id, StringComparer.Ordinal);
        _protected = fans.Where(fan => (fan.Role is FanRole.CpuCooler or FanRole.Pump) && detected.ContainsKey(fan.Id))
            .Select(fan => new ProtectedCoolingFan(fan, fan.SpeedSensorId ?? detected[fan.Id].SpeedSensorId,
                backend.GetEffectiveDuty(fan.Id) >= pumpMinimum ? backend.GetDuty(fan.Id) : 100)).ToArray();
    }

    public IEnumerable<string> Tachometers => _protected.Where(fan => fan.Fan.Role == FanRole.Pump || fan.Fan.SpeedSensorId is not null)
        .Select(fan => fan.Tachometer).OfType<string>();
    public ProtectedCoolingFan? Pump(string id) => _protected.FirstOrDefault(fan => fan.Fan.Id == id && fan.Fan.Role == FanRole.Pump);
    public Fan? FanForTachometer(string id) => _protected.FirstOrDefault(fan => fan.Tachometer == id)?.Fan;

    public ProtectedCoolingFan[] StoppedPumps(IReadOnlyDictionary<string, double> values) =>
        _protected.Where(fan => fan.Fan.Role == FanRole.Pump && IsStopped(fan, values)).ToArray();

    public static string PumpStopMessage(IReadOnlyList<ProtectedCoolingFan> pumps, string operation) => pumps.Count == 1
        ? $"Pump '{pumps[0].Fan.DisplayName}' stopped during {operation}."
        : $"Pumps {string.Join(", ", pumps.Select(pump => $"'{pump.Fan.DisplayName}'"))} stopped during {operation}.";

    public IEnumerable<Fan> StoppedCpuCoolers(IReadOnlyDictionary<string, double> values) =>
        _protected.Where(fan => fan.Fan.Role == FanRole.CpuCooler && IsStopped(fan, values)).Select(fan => fan.Fan);

    private static bool IsStopped(ProtectedCoolingFan fan, IReadOnlyDictionary<string, double> values) =>
        fan.Tachometer is { } id && values.TryGetValue(id, out var rpm) && rpm == 0;
}

internal sealed class AssistedSampleClock(IControlBackend backend)
{
    private long? _prior = backend.TachometerSequence;
    private double _seconds;

    public double Read(TimeSpan elapsed)
    {
        _seconds += elapsed.TotalSeconds;
        if (backend.TachometerSequence is long sequence && sequence == _prior)
            return 0;

        _prior = backend.TachometerSequence;
        var seconds = _seconds;
        _seconds = 0;
        return seconds;
    }

    public void Reset()
    {
        _prior = backend.TachometerSequence;
        _seconds = 0;
    }
}
