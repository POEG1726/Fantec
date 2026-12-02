using Fantec.Contracts;

namespace Fantec.Bios;

internal sealed class CurveShape
{
    private readonly CurvePoint[] _points;

    private CurveShape(IEnumerable<CurvePoint> points) => _points = points.ToArray();

    public IEnumerable<double> Breaks => _points.Select(p => p.Temperature);

    public double At(double temperature)
    {
        if (temperature <= _points[0].Temperature)
            return _points[0].Value;
        if (temperature >= _points[^1].Temperature)
            return _points[^1].Value;
        var lower = 1;
        var upper = _points.Length - 1;
        while (lower < upper)
        {
            var middle = (lower + upper) / 2;
            if (temperature > _points[middle].Temperature)
                lower = middle + 1;
            else
                upper = middle;
        }
        var right = _points[lower];
        if (temperature == right.Temperature)
            return right.Value;
        var left = _points[lower - 1];
        var fraction = (temperature - left.Temperature) / (right.Temperature - left.Temperature);
        return double.Lerp(left.Value, right.Value, fraction);
    }

    // Mixes keep the inputs the BIOS can read with this source; each one left out is added to leftOut.
    public static CurveShape FromFan(Fan fan, Document document, string source, IReadOnlyList<SensorReading>? sensors,
        List<string> leftOut)
    {
        var stack = new HashSet<string>(StringComparer.Ordinal);
        var completed = new Dictionary<string, CurveShape?>(StringComparer.Ordinal);
        var reasons = new List<string>();
        var followed = false;       // a kept input reads the source
        // When no sensor under the curve reads this source, the ones the BIOS cannot read at all follow it instead.
        var substitute = !LeafSensors(fan, document).Any(id => BiosSource(id, document, sensors) == source);
        var shape = fan.ManualDuty is double manual
            ? Constant(manual)
            : Resolve(fan.CurveId ?? throw new ExportRefusal("The fan needs a curve or manual duty."));
        // Left with only fixed values after leaving sensors out, the BIOS would run a flat duty: refuse instead.
        if (shape is null || (reasons.Count > 0 && !followed))
            throw new ExportRefusal($"The curve does not map to the BIOS source '{source}': {string.Join("; ", reasons)}.");
        if (!double.IsFinite(fan.Offset) || !double.IsFinite(fan.MinDuty) || !double.IsFinite(fan.MaxDuty) ||
            fan.MinDuty < 0 || fan.MaxDuty > 100 || fan.MinDuty > fan.MaxDuty)
            throw new ExportRefusal("The fan has invalid offset or duty bounds.");
        var requested = shape.Map(value => fan.OffsetMode == OffsetMode.Proportional
            ? value * (1 + fan.Offset / 100) : value + fan.Offset).Clamp(fan.MinDuty, fan.MaxDuty);
        if (fan.Role != FanRole.Pump)
            return requested;
        var minimum = document.Settings.PumpMinimumDuty;
        if (!double.IsFinite(minimum) || minimum is < 0 or > 100)
            throw new ExportRefusal("The pump minimum duty must be within 0–100 percent.");
        return requested.Clamp(minimum, 100);

        // Null when the curve depends only on sensors this source cannot follow.
        CurveShape? Resolve(string id)
        {
            if (completed.TryGetValue(id, out var cached))
                return cached;
            if (!stack.Add(id))
                throw new ExportRefusal("The curve references contain a cycle.");
            try
            {
                var curve = document.Curves.FirstOrDefault(c => c.Id == id) ??
                    throw new ExportRefusal($"Curve '{id}' does not exist.");
                if (curve.Unit != CurveUnit.Percent)
                    throw new ExportRefusal($"'{curve.Name}' uses RPM mode.");
                var value = curve switch
                {
                    FlatCurve flat => Constant(flat.Value),
                    LinearCurve linear when linear.MinTemperature < linear.MaxTemperature => Shape(linear, linear.SourceId,
                        [new(linear.MinTemperature, linear.MinValue), new(linear.MaxTemperature, linear.MaxValue)]),
                    LinearCurve => throw new ExportRefusal("The linear curve's maximum temperature must exceed its minimum."),
                    GraphCurve graph => Shape(graph, graph.SourceId, graph.Points),
                    MixCurve mix => Mix(mix),
                    _ => throw new ExportRefusal($"'{curve.Name}' has a curve type this BIOS cannot represent.")
                };
                var result = value?.Clamp(0, 100);
                completed.Add(id, result);
                return result;
            }
            finally
            {
                stack.Remove(id);
            }
        }

        CurveShape? Shape(Curve curve, string? sourceId, IEnumerable<CurvePoint> points)
        {
            var mapped = BiosSource(sourceId, document, sensors);
            if (mapped == source)
            {
                followed = true;
                return FromPoints(points);
            }
            var name = SensorName(sourceId, document, sensors);
            if (mapped is null && substitute && sourceId is not null)
            {
                followed = true;
                leftOut.Add($"For '{fan.DisplayName}', '{curve.Name}' follows {source} in the BIOS: '{name}' has no BIOS temperature source.");
                return FromPoints(points);
            }
            var reason = mapped is null ? $"'{name}' has no BIOS temperature source" : $"'{name}' uses {mapped}, not {source}";
            reasons.Add(reason);
            leftOut.Add($"For '{fan.DisplayName}', '{curve.Name}' is left out: {reason}.");
            return null;
        }

        CurveShape? Mix(MixCurve mix)
        {
            if (mix.CurveIds.Count == 0)
                throw new ExportRefusal($"'{mix.Name}' has no inputs.");
            // A mix left with no input is left out too; its inputs already said why.
            var inputs = mix.CurveIds.Select(Resolve).OfType<CurveShape>().ToArray();
            if (inputs.Length == 0)
                return null;
            var breaks = new SortedSet<double>(inputs.SelectMany(input => input.Breaks));
            if (mix.Function is MixFunction.Min or MixFunction.Max)
            {
                var originalBreaks = breaks.ToArray();
                for (var i = 1; i < originalBreaks.Length; i++)
                {
                    var left = originalBreaks[i - 1];
                    var right = originalBreaks[i];
                    var leftValues = inputs.Select(input => input.At(left)).ToArray();
                    var rightValues = inputs.Select(input => input.At(right)).ToArray();
                    for (var a = 0; a < inputs.Length; a++)
                        for (var b = a + 1; b < inputs.Length; b++)
                            AddCrossing(breaks, left, right, leftValues[a] - leftValues[b],
                                rightValues[a] - rightValues[b]);
                }
            }
            return FromPoints(breaks.Select(t => new CurvePoint(t, MixAt(t))));

            double MixAt(double t)
            {
                var values = inputs.Select(input => input.At(t));
                return mix.Function switch
                {
                    MixFunction.Max => values.Max(),
                    MixFunction.Min => values.Min(),
                    MixFunction.Average => values.Average(),
                    MixFunction.Sum => values.Sum(),
                    MixFunction.Subtract => inputs[0].At(t) - values.Skip(1).Sum(),
                    _ => throw new ExportRefusal("The mix function is invalid.")
                };
            }
        }
    }

    // The BIOS source used by most sensor curves under the fan's curve, the first in input order on a tie. When the BIOS
    // reads none of them, the source whose live reading is nearest the first sensor's, so the curve's temperatures
    // stay about where they are. Null for a flat curve or manual duty, or without readings to compare.
    public static string? SourceOf(Fan fan, Document document, IReadOnlyList<SensorReading>? sensors)
    {
        var leaves = LeafSensors(fan, document);
        var mapped = leaves.Select(id => BiosSource(id, document, sensors)).OfType<string>()
            .GroupBy(source => source).OrderByDescending(group => group.Count()).FirstOrDefault()?.Key;
        if (mapped is not null || leaves.Count == 0)
            return mapped;
        if (sensors?.FirstOrDefault(s => s.Id == leaves[0])?.Value is not double reading)
            return null;
        return sensors.Where(s => s.Kind == SensorKind.Temperature && s.Value is not null)
            .Select(s => (Source: BiosSource(s.Id, document, sensors), Distance: Math.Abs(s.Value!.Value - reading)))
            .Where(x => x.Source is not null).OrderBy(x => x.Distance).FirstOrDefault().Source;
    }

    // The sensors of the Graph and Linear curves under the fan's curve, depth first in input order.
    private static List<string> LeafSensors(Fan fan, Document document)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (fan.ManualDuty is null)
            Collect(fan.CurveId);
        return ids;

        void Collect(string? id)
        {
            if (id is null || !seen.Add(id))
                return;
            switch (document.Curves.FirstOrDefault(c => c.Id == id))
            {
                case LinearCurve { SourceId: { } source }: ids.Add(source); break;
                case GraphCurve { SourceId: { } source }: ids.Add(source); break;
                case MixCurve mix: foreach (var input in mix.CurveIds) Collect(input); break;
            }
        }
    }

    private static string SensorName(string? id, Document document, IReadOnlyList<SensorReading>? sensors) =>
        sensors?.FirstOrDefault(s => s.Id == id)?.Name ?? document.CustomSensors.FirstOrDefault(s => s.Id == id)?.Name ??
        id ?? "no sensor";

    private static CurveShape Constant(double value) => FromPoints([new(0, value), new(100, value)]);

    internal static CurveShape FromPoints(IEnumerable<CurvePoint> points)
    {
        var sorted = points.OrderBy(p => p.Temperature).ToArray();
        if (sorted.Length == 0 || sorted.Any(p => !double.IsFinite(p.Temperature) || !double.IsFinite(p.Value)) ||
            sorted.Zip(sorted.Skip(1)).Any(pair => pair.First.Temperature >= pair.Second.Temperature))
            throw new ExportRefusal("The curve must have finite points with distinct temperatures.");
        var shape = new CurveShape(sorted);
        return new CurveShape(shape.Breaks.Where(t => t is > 0 and < 100)
            .Prepend(0).Append(100).Select(t => new CurvePoint(t, shape.At(t))));
    }

    private CurveShape Map(Func<double, double> map) =>
        FromPoints(_points.Select(point => point with { Value = map(point.Value) }));

    private CurveShape Clamp(double minimum, double maximum)
    {
        var breaks = new SortedSet<double>(Breaks);
        for (var i = 1; i < _points.Length; i++)
        {
            var left = _points[i - 1];
            var right = _points[i];
            AddCrossing(breaks, left.Temperature, right.Temperature, left.Value - minimum, right.Value - minimum);
            AddCrossing(breaks, left.Temperature, right.Temperature, left.Value - maximum, right.Value - maximum);
        }
        return new CurveShape(breaks.Select(t => new CurvePoint(t, Math.Clamp(At(t), minimum, maximum))));
    }

    private static void AddCrossing(SortedSet<double> breaks, double left, double right, double leftDifference,
        double rightDifference)
    {
        if (leftDifference == 0 || rightDifference == 0 || Math.Sign(leftDifference) == Math.Sign(rightDifference))
            return;
        var crossing = double.Lerp(left, right, -leftDifference / (rightDifference - leftDifference));
        if (crossing > left && crossing < right)
            breaks.Add(crossing);
    }

    private static string? BiosSource(string? id, Document document, IReadOnlyList<SensorReading>? sensors)
    {
        if (id is null)
            return null;
        // A time average only smooths its sensor in time, so the BIOS can read that sensor. Other custom sensors have no source.
        var custom = document.CustomSensors.FirstOrDefault(sensor => sensor.Id == id);
        if (custom is not null)
            return custom is TimeAverageSensor average ? BiosSource(average.SourceId, document, sensors) : null;
        var mapped = id.Trim().ToLowerInvariant() switch
        {
            "cpu core" or "cpu package" or "cpu (tctl/tdie)" or "cpu.core" or "cpu.package" or "temp.cpu.package" => "CPU Core",
            "system" or "motherboard.system" or "temp.board.system" => "System",
            "mos" or "motherboard.mos" or "temp.board.mos" => "MOS",
            "chipset a" or "motherboard.chipset" or "temp.board.chipset" => "Chipset A",
            _ => null
        };
        if (mapped is not null)
            return mapped;
        var sensor = sensors?.FirstOrDefault(s => s.Id == id && s.Kind == SensorKind.Temperature);
        // A name that repeats across devices carries a "Device: " prefix (SensorNames.FormatHardwareNames).
        var name = sensor?.Name[(sensor.Name.LastIndexOf(':') + 1)..].Trim().ToLowerInvariant();
        return (sensor?.Group, name) switch
        {
            ("CPU", "cpu package" or "cpu core" or "cpu (tctl/tdie)" or "core (tctl/tdie)") => "CPU Core",
            ("Motherboard", "cpu core") => "CPU Core",
            ("Motherboard", "system") => "System",
            ("Motherboard", "mos" or "vrm mos") => "MOS",
            ("Motherboard", "chipset" or "chipset a") => "Chipset A",
            _ => null
        };
    }
}
