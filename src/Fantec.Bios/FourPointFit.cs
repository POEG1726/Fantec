using Fantec.Contracts;

namespace Fantec.Bios;

internal static class FourPointFit
{
    private const int Points = 4;

    // Optimize knot locations on the integer temperature grid, then fit increasing integer duties
    // for those knots. The error includes every breakpoint of the source and fitted curves.
    public static (CurvePoint[] Points, double Error) Fit(CurveShape shape, int highestTemperature)
    {
        var count = highestTemperature + 1;
        var duties = Enumerable.Range(0, count).Select(t => Math.Round(shape.At(t))).ToArray();
        var breaks = shape.Breaks.Select(t => new CurvePoint(t, shape.At(t))).ToArray();
        if (breaks.All(p => p.Value == breaks[0].Value))
            return FitDuties(Enumerable.Range(0, Points).Select(i => i * highestTemperature / (Points - 1)).ToArray());
        var costs = new double[Points, count];
        var violations = new int[Points, count];
        var predecessors = new int[Points, count];
        var segmentErrors = new double[count, count];
        var endErrors = new double[count];
        for (var first = 0; first < count; first++)
        {
            costs[0, first] = ConstantError(duties[first], 0, first);
            endErrors[first] = ConstantError(duties[first], first, 100);
            for (var last = first + 1; last < count; last++)
            {
                segmentErrors[first, last] = SegmentError(first, last, duties[first], duties[last]);
            }
        }

        for (var point = 1; point < Points; point++)
            for (var last = point; last < count; last++)
            {
                costs[point, last] = double.PositiveInfinity;
                for (var previous = point - 1; previous < last; previous++)
                {
                    var error = Math.Max(costs[point - 1, previous], segmentErrors[previous, last]);
                    var repeats = violations[point - 1, previous] + (duties[last] <= duties[previous] ? 1 : 0);
                    if (!Better(error, repeats, costs[point, last], violations[point, last]))
                        continue;
                    costs[point, last] = error;
                    violations[point, last] = repeats;
                    predecessors[point, last] = previous;
                }
            }

        var bestError = double.PositiveInfinity;
        var bestViolations = int.MaxValue;
        var end = Points - 1;
        for (var candidate = end; candidate < count; candidate++)
        {
            var error = Math.Max(costs[Points - 1, candidate], endErrors[candidate]);
            var repeats = violations[Points - 1, candidate];
            if (!Better(error, repeats, bestError, bestViolations))
                continue;
            bestError = error;
            bestViolations = repeats;
            end = candidate;
        }
        var temperatures = new int[Points];
        for (var i = Points - 1; i >= 0; i--)
        {
            temperatures[i] = end;
            end = predecessors[i, end];
        }
        return FitDuties(temperatures);

        (CurvePoint[], double) FitDuties(int[] knots)
        {
            const int dutyCount = 101;
            var errors = new double[Points, dutyCount];
            var path = new int[Points, dutyCount];
            for (var duty = 0; duty < dutyCount; duty++)
                errors[0, duty] = ConstantError(duty, 0, knots[0]);
            for (var i = 1; i < Points; i++)
                for (var duty = i; duty < dutyCount; duty++)
                {
                    errors[i, duty] = double.PositiveInfinity;
                    for (var previous = i - 1; previous < duty; previous++)
                    {
                        var error = Math.Max(errors[i - 1, previous], SegmentError(knots[i - 1], knots[i], previous, duty));
                        if (error >= errors[i, duty])
                            continue;
                        errors[i, duty] = error;
                        path[i, duty] = previous;
                    }
                }
            var best = double.PositiveInfinity;
            var finalDuty = Points - 1;
            for (var duty = finalDuty; duty < dutyCount; duty++)
            {
                var error = Math.Max(errors[Points - 1, duty], ConstantError(duty, knots[^1], 100));
                if (error >= best)
                    continue;
                best = error;
                finalDuty = duty;
            }
            var result = new CurvePoint[Points];
            for (var i = Points - 1; i >= 0; i--)
            {
                result[i] = new CurvePoint(knots[i], finalDuty);
                finalDuty = path[i, finalDuty];
            }
            return (result, best);
        }

        double SegmentError(int first, int last, double firstDuty, double lastDuty)
        {
            var error = Math.Max(Math.Abs(firstDuty - shape.At(first)), Math.Abs(lastDuty - shape.At(last)));
            foreach (var point in breaks)
            {
                if (point.Temperature <= first || point.Temperature >= last)
                    continue;
                var fitted = double.Lerp(firstDuty, lastDuty, (point.Temperature - first) / (last - first));
                error = Math.Max(error, Math.Abs(fitted - point.Value));
            }
            return error;
        }

        double ConstantError(double duty, int first, int last)
        {
            var error = Math.Max(Math.Abs(shape.At(first) - duty), Math.Abs(shape.At(last) - duty));
            foreach (var point in breaks)
                if (point.Temperature > first && point.Temperature < last)
                    error = Math.Max(error, Math.Abs(point.Value - duty));
            return error;
        }
    }

    private static bool Better(double error, int violations, double currentError, int currentViolations) =>
        error < currentError - 1e-9 || Math.Abs(error - currentError) <= 1e-9 && violations < currentViolations;
}
