using Fantec.Contracts;

namespace Fantec.App.ViewModels;

/// <summary>Geometry of a curve for drawing and dragging. Values are in the unit of the curve.</summary>
public sealed record CurveShape(
    IReadOnlyList<CurvePoint> Line, IReadOnlyList<CurvePoint> Handles, bool FreePoints, double RangeMin, double RangeMax)
{
    public static CurveShape Empty { get; } = new([], [], false, 20, 100);

    public static CurveShape Of(Curve? curve) => curve switch
    {
        GraphCurve g => new(Extend(g.Points, g.RangeMin, g.RangeMax), g.Points, true, g.RangeMin, g.RangeMax),
        LinearCurve l => Two(new(l.MinTemperature, l.MinValue), new(l.MaxTemperature, l.MaxValue)),
        AutoCurve a => Two(new(a.IdleTemperature, a.MinValue), new(a.LoadTemperature, a.MaxValue)),
        FlatCurve f => new([new(20, f.Value), new(100, f.Value)], [new(60, f.Value)], false, 20, 100),
        TriggerCurve t => new(
            [new(20, t.IdleValue), new(t.LoadTemperature, t.IdleValue), new(t.LoadTemperature, t.LoadValue), new(100, t.LoadValue)],
            [new(t.IdleTemperature, t.IdleValue), new(t.LoadTemperature, t.LoadValue)], false, 20, 100),
        _ => Empty,
    };

    private static CurveShape Two(CurvePoint a, CurvePoint b)
    {
        CurvePoint[] points = [a, b];
        return new(Extend(points, 20, 100), points, false, 20, 100);
    }

    private static IReadOnlyList<CurvePoint> Extend(IReadOnlyList<CurvePoint> points, double min, double max)
    {
        if (points.Count == 0) return [];
        var line = new List<CurvePoint>(points.Count + 2);
        if (points[0].Temperature > min) line.Add(new(min, points[0].Value));
        line.AddRange(points);
        if (points[^1].Temperature < max) line.Add(new(max, points[^1].Value));
        return line;
    }

    public static Curve Move(Curve curve, int index, double temperature, double value, double maxValue)
    {
        var t = Math.Round(temperature);
        var v = Math.Round(Math.Clamp(value, 0, maxValue));
        switch (curve)
        {
            case GraphCurve g:
                var points = g.Points.ToList();
                var (low, high) = Limits(g, index);
                points[index] = new(low <= high ? Math.Clamp(t, low, high) : points[index].Temperature, v);
                return g with { Points = points };
            case LinearCurve l:
                return index == 0
                    ? l with { MinTemperature = Math.Clamp(t, 0, l.MaxTemperature - 1), MinValue = v }
                    : l with { MaxTemperature = Math.Clamp(t, l.MinTemperature + 1, 120), MaxValue = v };
            case AutoCurve a:
                return index == 0
                    ? a with { IdleTemperature = Math.Clamp(t, 0, a.LoadTemperature - 1), MinValue = v }
                    : a with { LoadTemperature = Math.Clamp(t, a.IdleTemperature + 1, 120), MaxValue = v };
            case TriggerCurve r:
                return index == 0
                    ? r with { IdleTemperature = Math.Clamp(t, 0, r.LoadTemperature - 1), IdleValue = v }
                    : r with { LoadTemperature = Math.Clamp(t, r.IdleTemperature + 1, 120), LoadValue = v };
            case FlatCurve f:
                return f with { Value = v };
            default:
                return curve;
        }
    }

    /// <summary>
    /// The temperatures a graph point may take: inside the range and at least a degree from its neighbours, so two
    /// points never share a temperature.
    /// </summary>
    public static (double Low, double High) Limits(GraphCurve g, int index) => (
        index == 0 ? g.RangeMin : Math.Ceiling(g.Points[index - 1].Temperature) + 1,
        index == g.Points.Count - 1 ? g.RangeMax : Math.Floor(g.Points[index + 1].Temperature) - 1);

    public static string TypeName(Curve? curve) => curve switch
    {
        GraphCurve => "Graph", LinearCurve => "Linear", MixCurve => "Mix", TriggerCurve => "Trigger",
        FlatCurve => "Flat", SyncCurve => "Sync", AutoCurve => "Auto", _ => "",
    };

    public static string? SourceOf(Curve? curve) => curve switch
    {
        GraphCurve g => g.SourceId, LinearCurve l => l.SourceId,
        TriggerCurve t => t.SourceId, AutoCurve a => a.SourceId, _ => null,
    };

    public static bool HasSource(Curve? curve) => curve is GraphCurve or LinearCurve or TriggerCurve or AutoCurve;

    public static Curve WithSource(Curve curve, string? id) => curve switch
    {
        GraphCurve g => g with { SourceId = id }, LinearCurve l => l with { SourceId = id },
        TriggerCurve t => t with { SourceId = id }, AutoCurve a => a with { SourceId = id }, _ => curve,
    };
}
