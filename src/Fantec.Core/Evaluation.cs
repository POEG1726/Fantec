using Fantec.Contracts;

namespace Fantec.Core;

internal static class ControlMath
{
    public static double Offset(double value, double offset, OffsetMode mode) =>
        mode == OffsetMode.Proportional ? value * (1 + offset / 100) : value + offset;

    public static double Mix(MixFunction mode, IEnumerable<double> inputs, bool allowMissing = false)
    {
        var values = (allowMissing ? inputs.Where(double.IsFinite) : inputs).ToArray();
        if (values.Length == 0 || values.Any(value => !double.IsFinite(value))) return double.NaN;
        return mode switch
        {
            MixFunction.Max => values.Max(),
            MixFunction.Min => values.Min(),
            MixFunction.Average => values.Average(),
            MixFunction.Sum => values.Sum(),
            MixFunction.Subtract => values[0] - values.Skip(1).Sum(),
            _ => double.NaN
        };
    }

    public static double Interpolate(double x, double left, double right, double y0, double y1) =>
        right <= left ? y1 : y0 + (y1 - y0) * Math.Clamp((x - left) / (right - left), 0, 1);

    public static double Graph(double temperature, IReadOnlyList<CurvePoint> points)
    {
        if (points.Count == 0) return double.NaN;
        var ordered = points.OrderBy(x => x.Temperature).ToArray();
        if (temperature <= ordered[0].Temperature) return ordered[0].Value;
        for (var i = 1; i < ordered.Length; i++)
        {
            if (temperature <= ordered[i].Temperature)
                return Interpolate(temperature, ordered[i-1].Temperature, ordered[i].Temperature,
                    ordered[i-1].Value, ordered[i].Value);
        }
        return ordered[^1].Value;
    }

    public static double? Finite(double value) => double.IsFinite(value) ? value : null;
}

internal sealed class SensorEvaluator
{
    private readonly Dictionary<string, Queue<(DateTimeOffset When, double Value)>> averages = new();
    private readonly Dictionary<string, (double Min, double Max)> extrema = new();

    public void ResetMinMax() => extrema.Clear();
    public void ResetCustomState() => averages.Clear();

    public IReadOnlyList<SensorReading> Evaluate(IEnumerable<SensorReading> readings, Document document, DateTimeOffset now)
    {
        var disabled = document.Settings.DisabledSources.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = readings.Where(sensor => !disabled.Contains(sensor.Group) && !disabled.Contains(sensor.Id))
            .Select(sensor => sensor with { Value = ControlMath.Finite(sensor.Value ?? double.NaN) })
            .ToDictionary(sensor => sensor.Id);
        var custom = document.CustomSensors.ToDictionary(sensor => sensor.Id);
        var visiting = new HashSet<string>();
        double Get(string? id)
        {
            if (id is null) return double.NaN;
            if (result.TryGetValue(id, out var reading)) return reading.Value ?? double.NaN;
            if (!custom.TryGetValue(id, out var sensor) || !visiting.Add(id)) return double.NaN;
            var value = sensor switch
            {
                MixSensor mix => ControlMath.Mix(mix.Function, mix.SourceIds.Select(Get), mix.AllowMissing),
                OffsetSensor offset => ControlMath.Offset(Get(offset.SourceId), offset.Offset, offset.OffsetMode),
                TimeAverageSensor time => Average(time, Get(time.SourceId), now),
                FileSensor file => ReadFile(file.Path),
                _ => double.NaN
            };
            visiting.Remove(id);
            result[id] = new SensorReading
            {
                Id = id, Name = sensor.Name, Group = "Custom", Kind = SensorKind.Temperature, Value = ControlMath.Finite(value)
            };
            return value;
        }

        foreach (var sensor in custom.Values) _ = Get(sensor.Id);
        var preferences = document.Settings.SensorPreferences.ToDictionary(x => x.Id);
        return result.Values.Select(sensor =>
        {
            var name = preferences.GetValueOrDefault(sensor.Id)?.Nickname;
            if (sensor.Value is { } value)
            {
                var previous = extrema.GetValueOrDefault(sensor.Id, (value, value));
                extrema[sensor.Id] = (Math.Min(previous.Item1, value), Math.Max(previous.Item2, value));
            }
            return extrema.TryGetValue(sensor.Id, out var bounds)
                ? sensor with { Name = name ?? sensor.Name, Min = bounds.Min, Max = bounds.Max }
                : sensor with { Name = name ?? sensor.Name, Min = null, Max = null };
        }).ToArray();
    }

    private double Average(TimeAverageSensor sensor, double value, DateTimeOffset now)
    {
        if (!averages.TryGetValue(sensor.Id, out var samples)) averages[sensor.Id] = samples = new();
        var start = now.AddSeconds(-sensor.Seconds);
        while (samples.TryPeek(out var first) && first.When < start) samples.Dequeue();
        if (!double.IsFinite(value)) return double.NaN;
        if (samples.Count == 0 || samples.Last().When != now) samples.Enqueue((now, value));
        return samples.Average(sample => sample.Value);
    }

    private static double ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return double.NaN;
            using var reader = File.OpenText(path);
            Span<char> line = stackalloc char[128];
            var length = 0;
            while (length < line.Length && reader.Read() is var character && character >= 0 && character is not ('\r' or '\n'))
                line[length++] = (char)character;
            return length < line.Length && double.TryParse(line[..length], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : double.NaN;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return double.NaN;
        }
    }
}

internal sealed class CurveEvaluator
{
    private readonly Dictionary<string, State> states = new();

    public void Reset() => states.Clear();

    public double Evaluate(Curve curve, double input, DateTimeOffset now, bool preview,
        Func<string, CurveUnit, double> otherCurve, Func<string?, CurveUnit, double> fan)
    {
        if (curve is FlatCurve flat) return Clamp(flat.Value, curve.Unit);
        if (curve is SyncCurve sync) return Clamp(ControlMath.Offset(fan(sync.FanId, curve.Unit), sync.Offset, sync.OffsetMode), curve.Unit);
        if (curve is MixCurve mix) return Clamp(ControlMath.Mix(mix.Function,
            mix.CurveIds.Select(id => otherCurve(id, curve.Unit))), curve.Unit);
        if (!double.IsFinite(input)) return double.NaN;

        var state = preview ? new State() : GetState(curve.Id);
        var value = curve switch
        {
            LinearCurve linear => ControlMath.Interpolate(
                Damp(input, linear.MinTemperature, linear.MaxTemperature, linear.Damping, state, now),
                linear.MinTemperature, linear.MaxTemperature, linear.MinValue, linear.MaxValue),
            GraphCurve graph => ControlMath.Graph(graph.Points.Count == 0 ? input :
                Damp(input, graph.Points.Min(p => p.Temperature), graph.Points.Max(p => p.Temperature), graph.Damping, state, now),
                graph.Points),
            TriggerCurve trigger => Trigger(input, trigger, state, now),
            AutoCurve auto => Auto(input, auto, state, now),
            _ => double.NaN
        };
        return Clamp(value, curve.Unit);
    }

    public static string? Source(Curve curve) => curve switch
    {
        LinearCurve linear => linear.SourceId,
        GraphCurve graph => graph.SourceId,
        TriggerCurve trigger => trigger.SourceId,
        AutoCurve auto => auto.SourceId,
        _ => null
    };

    private static double Clamp(double value, CurveUnit unit) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, unit == CurveUnit.Percent ? 100 : double.MaxValue) : double.NaN;

    private State GetState(string id)
    {
        if (!states.TryGetValue(id, out var state)) states[id] = state = new();
        return state;
    }

    private static double Damp(double input, double min, double max, Damping damping, State state, DateTimeOffset now)
    {
        var temperature = Math.Clamp(input, min, max);
        var direction = Math.Sign(temperature - (state.Value ?? temperature));
        if (state.Value is null || (damping.IgnoreAtLimits && (input <= min || input >= max)))
        {
            state.Value = temperature;
            state.Direction = 0;
        }
        // Hysteresis uses the raw input, so a held value close to an end still reaches it when the input goes past.
        else if (direction == 0 || Math.Abs(input - state.Value.Value) < (direction > 0 ? damping.HysteresisUp : damping.HysteresisDown))
        {
            state.Direction = 0;
        }
        else if (Ready(state, direction, direction > 0 ? damping.ResponseUp : damping.ResponseDown, now))
        {
            state.Value = temperature;
            state.Direction = 0;
        }
        return state.Value.Value;
    }

    private static double Trigger(double input, TriggerCurve curve, State state, DateTimeOffset now)
    {
        if (state.Value is null) state.Value = input >= curve.LoadTemperature ? 1 : 0;
        var direction = state.Value == 0 && input >= curve.LoadTemperature ? 1
            : state.Value == 1 && input <= curve.IdleTemperature ? -1 : 0;
        if (direction == 0) state.Direction = 0;
        else if (Ready(state, direction, direction > 0 ? curve.ResponseUp : curve.ResponseDown, now))
        {
            state.Value = direction > 0 ? 1 : 0;
            state.Direction = 0;
        }
        return state.Value == 1 ? curve.LoadValue : curve.IdleValue;
    }

    private static double Auto(double input, AutoCurve curve, State state, DateTimeOffset now)
    {
        var edge = Math.Max(curve.IdleTemperature, curve.LoadTemperature - curve.Deadband);
        if (input < edge || state.Value is null)
        {
            state.Value = ControlMath.Interpolate(input, curve.IdleTemperature, curve.LoadTemperature, curve.MinValue, curve.MaxValue);
            state.When = now;
            state.LastInput = input;
            return state.Value.Value;
        }
        var direction = input > curve.LoadTemperature && input >= state.LastInput ? 1
            : input < curve.LoadTemperature && input <= state.LastInput ? -1 : 0;
        if ((now - state.When).TotalSeconds >= curve.ResponseTime * (direction < 0 ? 2 : 1))
        {
            state.Value = Math.Clamp(state.Value.Value + direction * curve.Step * (direction < 0 ? 0.5 : 1),
                curve.MinValue, curve.MaxValue);
            state.LastInput = input;
            state.When = now;
        }
        return state.Value.Value;
    }

    private static bool Ready(State state, int direction, double seconds, DateTimeOffset now)
    {
        if (direction != state.Direction)
        {
            state.Direction = direction;
            state.When = now;
        }
        return (now - state.When).TotalSeconds >= seconds;
    }

    private sealed class State
    {
        public double? Value;
        public double LastInput;
        public int Direction;
        public DateTimeOffset When;
    }
}
