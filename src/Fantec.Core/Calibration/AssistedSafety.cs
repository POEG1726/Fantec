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
    public static string? Restore(IControlBackend backend, IEnumerable<(string Id, double? Duty)> priorOutputs)
    {
        string? failure = null;
        foreach (var (id, duty) in priorOutputs)
        {
            try
            {
                backend.SetDuty(id, duty);
            }
            catch (Exception error)
            {
                failure ??= $"Could not restore output '{id}': {error.Message}";
            }
        }

        return failure;
    }
}
