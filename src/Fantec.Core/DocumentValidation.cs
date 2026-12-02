using Fantec.Contracts;

namespace Fantec.Core;

internal static class DocumentValidation
{
    public static string Name(string value)
    {
        Require(!string.IsNullOrWhiteSpace(value) && value.Length <= 256, "A name must contain 1–256 characters.");
        return value.Trim();
    }

    public static string Nickname(string? value)
    {
        var name = value?.Trim() ?? throw new FantecException(ErrorCode.Invalid, "A fan nickname cannot be null.");
        Require(name.Length <= 256, "A fan nickname can contain up to 256 characters.");
        return name;
    }

    public static void Validate(Document doc)
    {
        Require(doc.Fans is not null && doc.Curves is not null && doc.CustomSensors is not null && doc.Settings is not null,
            "Document collections and settings are required.");
        var fans = Unique(doc.Fans!, fan => fan.Id, "fan");
        var curves = Unique(doc.Curves!, curve => curve.Id, "curve");
        var sensors = Unique(doc.CustomSensors!, sensor => sensor.Id, "custom sensor");
        var settings = doc.Settings!;
        _ = Unique(settings.SensorPreferences, x => x.Id, "sensor preference");
        _ = Unique(settings.ProfileRules, x => x.Id, "profile rule");
        Range(settings.PumpMinimumDuty, 0, 100);
        Range(settings.CalibrationTemperatureLimit, 0, 150);
        Range(settings.StartupDelaySeconds, 0, 86400);
        Range(settings.StorageIntervalSeconds, 1, 3600);
        Range(settings.UpdateIntervalMilliseconds, 250, 5000);
        foreach (var rule in settings.CriticalRules) Range(rule.Temperature, -100, 200);
        foreach (var fan in fans.Values)
        {
            _ = Nickname(fan.Name);
            Require(fan.SystemName is not null, "A fan system name cannot be null.");
            if (fan.ManualDuty is double manual) Range(manual, 0, 100);
            Finite(fan.Offset);
            Range(fan.MinDuty, 0, 100);
            Range(fan.MaxDuty, fan.MinDuty, 100);
            Range(fan.StartDuty, 0, 100);
            Range(fan.StopDuty, 0, fan.StartDuty);
            Range(fan.StepUp, 0, double.MaxValue);
            Range(fan.StepDown, 0, double.MaxValue);
            foreach (var region in fan.AvoidRegions)
            {
                Range(region.From, 0, 100);
                Range(region.To, region.From, 100);
            }
            if (fan.Calibration is { } calibration)
            {
                Range(calibration.StartDuty, 0, 100);
                Range(calibration.StopDuty, 0, calibration.StartDuty);
                Range(calibration.MinRpm, 0, double.MaxValue);
                Range(calibration.MaxRpm, calibration.MinRpm, double.MaxValue);
                foreach (var point in calibration.Rising.Concat(calibration.Falling))
                {
                    Range(point.Duty, 0, 100);
                    Range(point.Rpm, 0, double.MaxValue);
                }
            }
        }

        foreach (var curve in curves.Values) ValidateCurve(curve);
        foreach (var sensor in sensors.Values)
        {
            _ = Name(sensor.Name);
            if (sensor is TimeAverageSensor average) Range(average.Seconds, 1, 3600);
            if (sensor is OffsetSensor offset) Finite(offset.Offset);
            if (sensor is FileSensor file && !string.IsNullOrWhiteSpace(file.Path))
                Require(Path.IsPathFullyQualified(file.Path) && !file.Path.StartsWith(@"\\", StringComparison.Ordinal),
                    "A file sensor requires an absolute local file path.");
        }
        NoCycles(sensors.Keys, id => sensors.TryGetValue(id, out var sensor) ? sensor switch
        {
            MixSensor mix => mix.SourceIds, OffsetSensor { SourceId: { } source } => [source],
            TimeAverageSensor { SourceId: { } source } => [source], _ => []
        } : [], "custom sensors");
        NoCycles(curves.Keys, id => curves.TryGetValue(id, out var curve) ? curve switch
        {
            MixCurve mix => mix.CurveIds,
            SyncCurve { FanId: { } fanId } when fans.TryGetValue(fanId, out var fan)
                && fan.ManualDuty is null && fan.CurveId is { } curveId => [curveId],
            _ => []
        } : [], "curves and fan sync");
    }

    public static void ValidateCurve(Curve curve)
    {
        _ = Name(curve.Name);
        Require(Enum.IsDefined(curve.Unit), "Unknown curve unit.");
        var max = curve.Unit == CurveUnit.Percent ? 100 : double.MaxValue;
        switch (curve)
        {
            case LinearCurve x:
                Ordered(x.MinTemperature, x.MaxTemperature);
                Range(x.MinValue, 0, max);
                Range(x.MaxValue, 0, max);
                ValidateDamping(x.Damping);
                break;
            case GraphCurve x:
                Ordered(x.RangeMin, x.RangeMax);
                Require(x.Points.Count <= 1024 && x.Points.Select(p => p.Temperature).Distinct().Count() == x.Points.Count,
                    "Graph points must have unique temperatures (up to 1024 points).");
                foreach (var point in x.Points)
                {
                    Finite(point.Temperature);
                    Range(point.Value, 0, max);
                }
                ValidateDamping(x.Damping);
                break;
            case TriggerCurve x:
                Ordered(x.IdleTemperature, x.LoadTemperature);
                Range(x.IdleValue, 0, max);
                Range(x.LoadValue, 0, max);
                Range(x.ResponseUp, 0, 3600);
                Range(x.ResponseDown, 0, 3600);
                break;
            case FlatCurve x:
                Range(x.Value, 0, max);
                break;
            case SyncCurve x:
                Finite(x.Offset);
                break;
            case AutoCurve x:
                Ordered(x.IdleTemperature, x.LoadTemperature);
                Range(x.MinValue, 0, max);
                Range(x.MaxValue, x.MinValue, max);
                Range(x.Step, 0, max);
                Range(x.Deadband, 0, 3600);
                Range(x.ResponseTime, 0, 3600);
                break;
        }
    }

    private static void ValidateDamping(Damping x)
    {
        Range(x.HysteresisUp, 0, 3600);
        Range(x.HysteresisDown, 0, 3600);
        Range(x.ResponseUp, 0, 3600);
        Range(x.ResponseDown, 0, 3600);
    }

    private static Dictionary<string, T> Unique<T>(IReadOnlyList<T> values, Func<T, string> key, string label)
    {
        Require(values is not null && values.Count <= 1024, $"Invalid {label} list.");
        var result = new Dictionary<string, T>();
        foreach (var value in values!)
            Require(value is not null && !string.IsNullOrWhiteSpace(key(value)) && result.TryAdd(key(value), value),
                $"Invalid or duplicate {label} identifier.");
        return result;
    }

    private static void NoCycles(IEnumerable<string> ids, Func<string, IEnumerable<string>> edges, string label)
    {
        var active = new HashSet<string>();
        var complete = new HashSet<string>();
        void Visit(string id)
        {
            if (complete.Contains(id)) return;
            Require(active.Add(id), $"A cycle was detected in {label} at '{id}'.");
            foreach (var child in edges(id)) Visit(child);
            active.Remove(id);
            complete.Add(id);
        }
        foreach (var id in ids) Visit(id);
    }

    private static void Ordered(double lower, double upper) => Require(double.IsFinite(lower) && double.IsFinite(upper) && lower < upper,
        "The lower temperature must be smaller than the upper temperature.");

    public static void Finite(double value) => Require(double.IsFinite(value), "Expected a finite number.");

    public static void Range(double value, double lower, double upper) =>
        Require(double.IsFinite(value) && value >= lower && value <= upper, $"Expected a number between {lower} and {upper}.");

    public static void Require(bool condition, string message)
    {
        if (!condition) throw new FantecException(ErrorCode.Invalid, message);
    }
}

