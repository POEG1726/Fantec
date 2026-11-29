using Fantec.Contracts;

namespace Fantec.Bios;

internal sealed record FitResult(CurvePoint[] Points, double Overshoot, IReadOnlyList<FitShortfall> Shortfalls);
internal sealed record FitShortfall(double From, double Through, double Size);

internal static class FourPointFit
{
    private const int PointCount = 4;
    private const int LastPoint = PointCount - 1;
    private const double Tolerance = 1e-12;

    public static FitResult Fit(CurveShape shape, int highestTemperature, int highestDuty = 100)
    {
        var breaks = shape.Breaks.Select(t => new Sample(t, shape.At(t))).ToArray();
        if (breaks.All(p => p.Requested == breaks[0].Requested))
        {
            // At its first knot a legal curve can use at most cap − 3. For a flat
            // request, the smallest feasible first duty and three unit increases are optimal.
            var requestedDuty = (int)RoundUp(breaks[0].Requested);
            var firstDuty = Math.Min(requestedDuty, highestDuty - LastPoint);
            var endTemperature = firstDuty < requestedDuty ? LastPoint : highestTemperature;
            return Measure(shape, Enumerable.Range(0, PointCount).Select(i =>
                new CurvePoint(i * endTemperature / LastPoint, firstDuty + i)).ToArray());
        }

        var grid = new Grid(shape, breaks, highestTemperature, highestDuty);
        var highestCurve = Enumerable.Range(0, PointCount)
            .Select(i => new CurvePoint(i, highestDuty - LastPoint + i)).ToArray();
        var seed = Measure(shape, highestCurve);
        var shortfall = seed.Shortfalls.Select(range => range.Size).DefaultIfEmpty().Max();
        var lowerBound = breaks.Max(p => p.Rounded - Evaluate(highestCurve, p.Temperature));
        if (shortfall > Math.Max(0, lowerBound) + Tolerance)
        {
            // The highest legal curve bounds the deficit at every fixed source
            // breakpoint. If rounding at its own knots adds a deficit, search those
            // variable constraints too, using the same jointly optimized grid.
            shortfall = grid.Optimize(shortfall, highestDuty, minimizeShortfall: true).Cost;
        }
        var upper = seed.Shortfalls.All(range => range.Size <= shortfall + Tolerance)
            ? seed.Overshoot : highestDuty;
        upper = grid.TightenUpperBound(shortfall, upper);
        var fit = grid.Optimize(shortfall, upper, minimizeShortfall: false);
        return Measure(shape, fit.Points);
    }

    private sealed class Grid
    {
        private readonly int _highestTemperature;
        private readonly int _highestDuty;
        private readonly int _dutyCount;
        private readonly double[] _prefixNeed;
        private readonly double[] _suffixNeed;
        private readonly double[] _prefixMinimum;
        private readonly double[] _suffixMinimum;
        private readonly double[] _need;
        private readonly double[] _overshoot;

        public Grid(CurveShape shape, Sample[] breaks, int highestTemperature, int highestDuty)
        {
            _highestTemperature = highestTemperature;
            _highestDuty = highestDuty;
            _dutyCount = highestDuty + 1;
            var temperatureCount = highestTemperature + 1;
            _prefixNeed = new double[temperatureCount];
            _prefixMinimum = new double[temperatureCount];
            _suffixNeed = new double[temperatureCount];
            _suffixMinimum = new double[temperatureCount];
            _need = new double[PairOffset(0, temperatureCount)];
            _overshoot = new double[_need.Length];
            var knots = Enumerable.Range(0, temperatureCount).Select(t => new Sample(t, shape.At(t))).ToArray();
            var firstInterior = new int[temperatureCount];
            var pastInterior = new int[temperatureCount];
            var index = 0;
            for (var t = 0; t < temperatureCount; t++)
            {
                while (index < breaks.Length && breaks[index].Temperature < t)
                    index++;
                pastInterior[t] = index;
                if (index < breaks.Length && breaks[index].Temperature == t)
                    index++;
                firstInterior[t] = index;
            }

            var required = 0d;
            var minimum = double.PositiveInfinity;
            index = 0;
            for (var t = 0; t < temperatureCount; t++)
            {
                while (index < firstInterior[t])
                {
                    required = Math.Max(required, breaks[index].Rounded);
                    minimum = Math.Min(minimum, breaks[index++].Requested);
                }
                _prefixNeed[t] = Math.Max(required, knots[t].Rounded);
                _prefixMinimum[t] = Math.Min(minimum, knots[t].Requested);
            }

            required = 0;
            minimum = double.PositiveInfinity;
            index = breaks.Length - 1;
            for (var t = highestTemperature; t >= 0; t--)
            {
                while (index >= pastInterior[t])
                {
                    required = Math.Max(required, breaks[index].Rounded);
                    minimum = Math.Min(minimum, breaks[index--].Requested);
                }
                _suffixNeed[t] = Math.Max(required, knots[t].Rounded);
                _suffixMinimum[t] = Math.Min(minimum, knots[t].Requested);
            }

            // For fixed temperatures and rise, every possible segment differs only
            // in its starting duty. Store each error as an offset from that duty.
            var envelope = new Line[breaks.Length + 2];
            for (var right = 1; right < temperatureCount; right++)
                for (var left = 0; left < right; left++)
                {
                    var start = firstInterior[left];
                    var end = pastInterior[right];
                    var width = right - left;
                    var arc = PairOffset(left, right);
                    var leftSample = knots[left];
                    var rightSample = knots[right];
                    var size = 0;
                    AddLine(0, -leftSample.Requested, envelope, ref size);
                    for (var i = start; i < end; i++)
                        AddLine((breaks[i].Temperature - left) / width, -breaks[i].Requested, envelope, ref size);
                    AddLine(1, -rightSample.Requested, envelope, ref size);
                    EvaluateEnvelope(envelope, size, _overshoot.AsSpan(arc, highestDuty));

                    size = 0;
                    AddLine(-1, rightSample.Rounded, envelope, ref size);
                    for (var i = end - 1; i >= start; i--)
                        AddLine(-(breaks[i].Temperature - left) / width, breaks[i].Rounded, envelope, ref size);
                    AddLine(0, leftSample.Rounded, envelope, ref size);
                    EvaluateEnvelope(envelope, size, _need.AsSpan(arc, highestDuty));
                }
        }

        // Each sample contributes a line in (rise, error offset). Their slopes
        // arrive in increasing order, so the upper envelope takes one pass.
        private static void AddLine(double slope, double intercept, Line[] envelope, ref int size)
        {
            var from = double.NegativeInfinity;
            while (size > 0)
            {
                ref var previous = ref envelope[size - 1];
                if (previous.Slope == slope && previous.Intercept >= intercept)
                    return;
                from = (previous.Intercept - intercept) / (slope - previous.Slope);
                if (from > previous.From)
                    break;
                size--;
            }
            envelope[size] = new Line(slope, intercept, size == 0 ? double.NegativeInfinity : from);
            size++;
        }

        private static void EvaluateEnvelope(Line[] envelope, int size, Span<double> result)
        {
            var line = 0;
            for (var i = 0; i < result.Length; i++)
            {
                var rise = i + 1;
                while (line + 1 < size && envelope[line + 1].From <= rise)
                    line++;
                result[i] = envelope[line].Slope * rise + envelope[line].Intercept;
            }
        }

        public double TightenUpperBound(double shortfall, double upper)
        {
            var lower = 0d;
            for (var i = 0; i < 5 && upper - lower > 1; i++)
            {
                var middle = (lower + upper) / 2;
                if (Reachable(shortfall, middle))
                    upper = middle;
                else
                    lower = middle;
            }
            return upper;
        }

        private bool Reachable(double shortfall, double overshoot)
        {
            // A mask represents the reachable duties at one temperature. For a
            // fixed rise, the allowed starting duties occupy one interval.
            Span<UInt128> previous = stackalloc UInt128[_highestTemperature + 1];
            Span<UInt128> next = stackalloc UInt128[_highestTemperature + 1];
            previous.Clear();
            for (var t = 0; t <= _highestTemperature - LastPoint; t++)
                previous[t] = Mask(Math.Max(0, LowerDuty(_prefixNeed[t] - shortfall)),
                    Math.Min(_highestDuty - LastPoint, UpperDuty(overshoot + _prefixMinimum[t])));

            for (var layer = 1; layer <= LastPoint; layer++)
            {
                next.Clear();
                var maximum = _highestDuty - (LastPoint - layer);
                for (var right = layer; right <= _highestTemperature - (LastPoint - layer); right++)
                {
                    var limit = layer == LastPoint
                        ? Math.Min(maximum, UpperDuty(overshoot + _suffixMinimum[right])) : maximum;
                    var floorAtEnd = layer == LastPoint ? LowerDuty(_suffixNeed[right] - shortfall) : 0;
                    UInt128 ends = 0;
                    for (var left = layer - 1; left < right; left++)
                    {
                        var available = previous[left];
                        if (available == 0)
                            continue;
                        var arc = PairOffset(left, right);
                        for (var rise = 1; rise <= limit - (layer - 1); rise++, arc++)
                        {
                            var floor = Math.Max(layer - 1, Math.Max(floorAtEnd - rise, LowerDuty(_need[arc] - shortfall)));
                            var ceiling = Math.Min(limit - rise, UpperDuty(overshoot - _overshoot[arc]));
                            ends |= (available & Mask(floor, ceiling)) << rise;
                        }
                    }
                    if (layer == LastPoint && ends != 0)
                        return true;
                    next[right] = ends;
                }
                var swap = previous;
                previous = next;
                next = swap;
            }
            return false;
        }

        public (CurvePoint[] Points, double Cost) Optimize(double shortfall, double overshoot, bool minimizeShortfall)
        {
            var states = (_highestTemperature + 1) * _dutyCount;
            var previous = new double[states];
            var next = new double[states];
            var paths = new int[LastPoint * states];
            var activeMin = new int[_highestTemperature + 1];
            var activeMax = new int[_highestTemperature + 1];
            Array.Fill(previous, double.PositiveInfinity);
            for (var t = 0; t <= _highestTemperature - LastPoint; t++)
            {
                var lo = Math.Max(0, LowerDuty(_prefixNeed[t] - shortfall));
                var hi = Math.Min(_highestDuty - LastPoint, UpperDuty(overshoot + _prefixMinimum[t]));
                for (var duty = lo; duty <= hi; duty++)
                    previous[t * _dutyCount + duty] = minimizeShortfall
                        ? Math.Max(0, _prefixNeed[t] - duty) : Math.Max(0, duty - _prefixMinimum[t]);
            }

            // On a temperature/duty node, only the smallest prefix maximum for the
            // current objective matters. Every completion from that node is shared.
            for (var layer = 1; layer <= LastPoint; layer++)
            {
                Array.Fill(next, double.PositiveInfinity);
                var rowStart = (layer - 1) * states;
                var maximum = _highestDuty - (LastPoint - layer);
                for (var t = layer - 1; t < _highestTemperature; t++)
                {
                    var offset = t * _dutyCount;
                    var lo = layer - 1;
                    var hi = maximum - 1;
                    while (lo <= hi && double.IsPositiveInfinity(previous[offset + lo]))
                        lo++;
                    while (hi >= lo && double.IsPositiveInfinity(previous[offset + hi]))
                        hi--;
                    activeMin[t] = lo;
                    activeMax[t] = hi;
                }

                for (var right = layer; right <= _highestTemperature - (LastPoint - layer); right++)
                {
                    var limit = layer == LastPoint
                        ? Math.Min(maximum, UpperDuty(overshoot + _suffixMinimum[right])) : maximum;
                    var floorAtEnd = layer == LastPoint ? LowerDuty(_suffixNeed[right] - shortfall) : 0;
                    var nextOffset = right * _dutyCount;
                    for (var left = layer - 1; left < right; left++)
                    {
                        var min = activeMin[left];
                        var max = activeMax[left];
                        if (min > max)
                            continue;
                        var prevOffset = left * _dutyCount;
                        var startRise = Math.Max(1, floorAtEnd - max);
                        var arc = PairOffset(left, right) + startRise - 1;
                        for (var rise = startRise; rise <= limit - min; rise++, arc++)
                        {
                            var lo = Math.Max(min, Math.Max(floorAtEnd - rise, LowerDuty(_need[arc] - shortfall)));
                            var hi = Math.Min(max, Math.Min(limit - rise, UpperDuty(overshoot - _overshoot[arc])));
                            var edge = minimizeShortfall ? _need[arc] : _overshoot[arc];
                            for (var duty = lo; duty <= hi; duty++)
                            {
                                var from = prevOffset + duty;
                                var to = nextOffset + duty + rise;
                                var value = Math.Max(previous[from], minimizeShortfall ? edge - duty : edge + duty);
                                if (value >= next[to])
                                    continue;
                                next[to] = value;
                                paths[rowStart + to] = from;
                            }
                        }
                    }
                }
                (previous, next) = (next, previous);
            }

            var best = double.PositiveInfinity;
            var end = -1;
            for (var temperature = LastPoint; temperature <= _highestTemperature; temperature++)
                for (var duty = LastPoint; duty <= _highestDuty; duty++)
                {
                    var state = temperature * _dutyCount + duty;
                    var tail = minimizeShortfall ? _suffixNeed[temperature] - duty : duty - _suffixMinimum[temperature];
                    var score = Math.Max(previous[state], tail);
                    if (score >= best)
                        continue;
                    best = score;
                    end = state;
                }
            if (end < 0)
                throw new InvalidOperationException("The four-point fit has no feasible integer path.");

            var points = new CurvePoint[PointCount];
            for (var layer = LastPoint; layer >= 0; layer--)
            {
                points[layer] = new CurvePoint(end / _dutyCount, end % _dutyCount);
                if (layer > 0)
                    end = paths[(layer - 1) * states + end];
            }
            return (points, best);
        }

        private int PairOffset(int left, int right) => (right * (right - 1) / 2 + left) * _highestDuty;

        private readonly record struct Line(double Slope, double Intercept, double From);
    }

    private static FitResult Measure(CurveShape shape, CurvePoint[] points)
    {
        var temperatures = shape.Breaks.Concat(points.Select(p => p.Temperature)).Distinct().Order();
        var overshoot = 0d;
        var shortfalls = new List<FitShortfall>();
        var previousTemperature = 0d;
        var previousShortfall = 0d;
        var from = 0d;
        var peak = 0d;
        foreach (var temperature in temperatures)
        {
            var requested = shape.At(temperature);
            var fitted = Evaluate(points, temperature);
            overshoot = Math.Max(overshoot, fitted - requested);
            var shortfall = RoundUp(requested) - fitted;
            if (Math.Abs(shortfall) <= Tolerance)
                shortfall = 0;
            if (shortfall > 0)
            {
                if (previousShortfall <= 0)
                    from = Crossing();
                peak = Math.Max(peak, shortfall);
            }
            else if (previousShortfall > 0)
            {
                shortfalls.Add(new FitShortfall(from, Crossing(), peak));
                peak = 0;
            }
            previousTemperature = temperature;
            previousShortfall = shortfall;

            double Crossing() => previousTemperature + (temperature - previousTemperature) *
                (-previousShortfall / (shortfall - previousShortfall));
        }
        if (peak > 0)
            shortfalls.Add(new FitShortfall(from, previousTemperature, peak));
        return new FitResult(points, overshoot, shortfalls);
    }

    private static double Evaluate(CurvePoint[] points, double temperature)
    {
        if (temperature <= points[0].Temperature)
            return points[0].Value;
        for (var i = 1; i < points.Length; i++)
        {
            var right = points[i];
            if (temperature <= right.Temperature)
            {
                var left = points[i - 1];
                var fraction = (temperature - left.Temperature) / (right.Temperature - left.Temperature);
                return left.Value + (right.Value - left.Value) * fraction;
            }
        }
        return points[^1].Value;
    }

    private static UInt128 Mask(int floor, int ceiling) => floor > ceiling ? 0 :
        ((UInt128.One << (ceiling + 1)) - UInt128.One) & (UInt128.MaxValue << floor);

    private static double RoundUp(double value) => Math.Ceiling(value);
    private static int LowerDuty(double value) => (int)Math.Ceiling(value - Tolerance);
    private static int UpperDuty(double value) => (int)Math.Floor(value + Tolerance);

    private readonly record struct Sample(double Temperature, double Requested)
    {
        public double Rounded { get; } = RoundUp(Requested);
    }
}
