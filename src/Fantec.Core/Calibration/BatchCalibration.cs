using Fantec.Contracts;

namespace Fantec.Core;

// Sweeps each fan 0-100% and back in 10% steps, then refines the start and stop duties in 2% steps.
// Every point ramps to its duty, waits a fixed settle time and records the median RPM of the samples
// that follow. Half of the fans start high and half start low, and the coarse steps move together.
public sealed class BatchCalibration
{
    private const double RampRate = 20;
    // A fan that just started overshoots and a slowing fan coasts, so each point waits long enough for both to finish.
    internal const double SettleSeconds = 6;
    internal const double SampleSeconds = 4;
    // A fan that starts from standstill overshoots for longer, so a start waits more before sampling.
    private const double StartSettleSeconds = 20;
    private readonly IControlBackend _backend;
    private readonly TimeProvider _clock;
    private readonly Track[] _tracks;
    private CalibrationPhase? _terminalPhase;
    private string? _error;

    public BatchCalibration(IControlBackend backend, IReadOnlyList<Fan> fans, Settings settings, TimeProvider clock)
    {
        _backend = backend;
        _clock = clock;
        if (fans.Count == 0 || fans.Select(fan => fan.Id).Distinct(StringComparer.Ordinal).Count() != fans.Count)
            throw new FantecException(ErrorCode.Invalid, "Select one or more distinct fans.");
        if (fans.Any(fan => string.IsNullOrEmpty(fan.SpeedSensorId)) ||
            fans.Select(fan => fan.SpeedSensorId).Distinct(StringComparer.Ordinal).Count() != fans.Count)
            throw new FantecException(ErrorCode.Invalid, "Each selected fan needs a distinct paired RPM sensor.");

        _tracks = fans.Select((fan, index) =>
        {
            var minimum = fan.Role == FanRole.Pump ? settings.PumpMinimumDuty : 0;
            var duty = Math.Clamp(backend.GetEffectiveDuty(fan.Id), minimum, 100);
            return new Track(fan, index % 2 == 0, minimum, backend.GetDuty(fan.Id), duty);
        }).ToArray();
    }

    public bool IsRunning => _terminalPhase is null;
    public bool Succeeded => _terminalPhase == CalibrationPhase.Done;
    public string? Error => _error;
    public IReadOnlyDictionary<string, Calibration> Results { get; private set; } = new Dictionary<string, Calibration>();

    public CalibrationProgress Progress
    {
        get
        {
            var step = CoarseStep();
            return new CalibrationProgress
            {
                Running = IsRunning,
                Percent = 100 * _tracks.Average(track => track.FractionComplete),
                SecondsRemaining = IsRunning ? _tracks.Max(track => track.SecondsRemaining) : 0,
                Fans = _tracks.Select(track => new CalibrationFanProgress
                {
                    FanId = track.Fan.Id,
                    Phase = _terminalPhase is CalibrationPhase.Failed or CalibrationPhase.Cancelled
                        ? _terminalPhase.Value : track.Phase(step),
                    Duty = track.Duty,
                    Rpm = track.Rpm,
                    Percent = 100 * track.FractionComplete,
                    Error = _error ?? track.Error
                }).ToArray()
            };
        }
    }

    public void Tick(TimeSpan elapsed)
    {
        if (!IsRunning || elapsed <= TimeSpan.Zero)
            return;

        try
        {
            var readings = _backend.ReadSensors();
            var step = CoarseStep();
            foreach (var track in _tracks)
            {
                var rpm = readings.FirstOrDefault(reading => reading.Id == track.Fan.SpeedSensorId)?.Value ?? 0;
                if (track.Advance(_backend, rpm, elapsed.TotalSeconds, step, RampRate * elapsed.TotalSeconds))
                    _backend.SetDuty(track.Fan.Id, track.Original);
            }

            if (_tracks.All(track => track.Complete))
                Finish(_tracks.All(track => track.Error is not null) ? CalibrationPhase.Failed : CalibrationPhase.Done);
        }
        catch (Exception error)
        {
            Finish(CalibrationPhase.Failed, $"Calibration failed: {error.Message}");
        }
    }

    public void Cancel() => Finish(CalibrationPhase.Cancelled);

    // The lowest coarse step any fan still has to measure. Fans ahead of it hold their duty.
    private int? CoarseStep() => _tracks.Select(track => track.CoarseStep).Min();

    private void Finish(CalibrationPhase phase, string? error = null)
    {
        if (_terminalPhase is not null)
            return;

        _error = error;
        _terminalPhase = phase;
        foreach (var track in _tracks)
            _backend.SetDuty(track.Fan.Id, track.Original);
        if (phase == CalibrationPhase.Done)
        {
            var when = _clock.GetUtcNow();
            Results = _tracks.Where(track => track.Error is null)
                .ToDictionary(track => track.Fan.Id, track => track.Result(when), StringComparer.Ordinal);
        }
    }

    private sealed record PointRequest(double Duty, bool Rising, CalibrationPhase Phase, int? CoarseStep = null, bool Capture = true);

    private sealed class Track
    {
        private const double PointSeconds = SettleSeconds + SampleSeconds;
        private readonly List<PointRequest> _requests;
        private readonly int _coarseCount;
        private readonly bool _fallsFirst;
        private readonly SortedDictionary<double, double> _rising = new();
        private readonly SortedDictionary<double, double> _falling = new();
        private readonly List<double> _samples = [];
        private double _dwell;
        private int _index;
        private bool _stopped, _starting;

        public Track(Fan fan, bool fallsFirst, double minimum, double? original, double duty)
        {
            Fan = fan;
            _fallsFirst = fallsFirst;
            Minimum = minimum;
            Original = original;
            Duty = duty;
            var coarse = Enumerable.Range(0, 11).Select(i => Math.Max(i * 10d, minimum)).ToArray();
            var first = fallsFirst ? coarse.Reverse() : coarse;
            var reverse = fallsFirst ? coarse : coarse.Reverse();
            var firstPhase = fallsFirst ? CalibrationPhase.Falling : CalibrationPhase.Rising;
            var reversePhase = fallsFirst ? CalibrationPhase.Rising : CalibrationPhase.Falling;
            var points = first.Select((value, index) => new PointRequest(value, !fallsFirst, index == 0 ? CalibrationPhase.Preparing : firstPhase, index))
                .Concat(reverse.Skip(1).Select((value, index) => new PointRequest(value, fallsFirst, reversePhase, index + coarse.Length))).ToArray();
            // A pump's minimum repeats the same duty, so it is measured once and the fan waits for the others.
            _requests = points.Where((point, index) => index == 0 || point.Duty != points[index - 1].Duty).ToList();
            _coarseCount = _requests.Count;
        }

        public Fan Fan { get; }
        public double Minimum { get; }
        public double? Original { get; }
        public double Duty { get; private set; }
        public double? Rpm { get; private set; }
        public string? Error { get; private set; }
        public bool Complete => _index == _requests.Count;
        public int? CoarseStep => _index < _coarseCount ? _requests[_index].CoarseStep : null;
        public double FractionComplete => Complete ? 1 : _index < _coarseCount
            ? .75 * _index / _coarseCount
            : .75 + .25 * (_index - _coarseCount) / (_requests.Count - _coarseCount);
        public double SecondsRemaining => Complete ? 0 :
            (_requests.Count - _index + (_index < _coarseCount ? 10 : 0)) * (PointSeconds + .5);

        public CalibrationPhase Phase(int? coarseStep)
        {
            if (Error is not null)
                return CalibrationPhase.Failed;
            if (Complete)
                return CalibrationPhase.Done;
            if (CoarseStep is null || coarseStep is not int step)
                return _requests[_index].Phase;
            if (step == 0)
                return CalibrationPhase.Preparing;
            return (step <= 10 ? !_fallsFirst : _fallsFirst) ? CalibrationPhase.Rising : CalibrationPhase.Falling;
        }

        // Returns true once the last point is recorded, so the caller can hand the fan back.
        public bool Advance(IControlBackend backend, double rpm, double seconds, int? coarseStep, double maxChange)
        {
            Rpm = rpm;
            if (Complete)
                return false;

            var point = _requests[_index];
            if (point.CoarseStep > coarseStep)
                return false;

            if (Duty != point.Duty)
            {
                Duty = Math.Abs(point.Duty - Duty) <= maxChange ? point.Duty : Duty + Math.CopySign(maxChange, point.Duty - Duty);
                backend.SetDuty(Fan.Id, Duty);
                _dwell = 0;
                _samples.Clear();
                return false;
            }

            _dwell += seconds;
            if (_stopped && !_starting && Spinning(rpm))
            {
                _starting = true;
                _samples.Clear();
            }
            var settle = _starting ? StartSettleSeconds : SettleSeconds;
            if (_dwell > settle)
                _samples.Add(rpm);
            if (_dwell < settle + SampleSeconds)
                return false;

            if (point.Capture)
            {
                var ordered = _samples.Order().ToArray();
                var median = ordered.Length % 2 == 1 ? ordered[ordered.Length / 2]
                    : (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2;
                // A fan that keeps stopping and starting near its threshold dips far below its median.
                (point.Rising ? _rising : _falling)[point.Duty] = Spinning(ordered[0]) && ordered[0] >= median / 2 ? median : 0;
            }

            _stopped = !Spinning(rpm);
            _starting = false;
            _dwell = 0;
            _samples.Clear();
            _index++;
            if (_index == _coarseCount)
                AddRefinement();
            if (!Complete)
                return false;
            if (!_rising.Values.Concat(_falling.Values).Any(Spinning))
                Error = $"{Fan.DisplayName} did not spin.";
            return true;
        }

        public Calibration Result(DateTimeOffset when)
        {
            var rising = _rising.Select(point => new CalibrationPoint(point.Key, point.Value)).ToArray();
            var falling = _falling.Reverse().Select(point => new CalibrationPoint(point.Key, point.Value)).ToArray();
            // The lowest duty from which every higher point spins, so a brief start attempt below it does not count.
            static double Lowest(IEnumerable<CalibrationPoint> points)
            {
                var ordered = points.OrderBy(point => point.Duty).ToArray();
                var lastStopped = Array.FindLastIndex(ordered, point => point.Rpm <= 0);
                return lastStopped + 1 < ordered.Length ? ordered[lastStopped + 1].Duty : 100;
            }
            var start = Lowest(rising);
            var stop = Math.Min(Lowest(falling), start);
            // Spinning points below the stop duty are start attempts, not the fan's real minimum speed.
            var running = rising.Concat(falling).Where(point => point.Rpm > 0 && point.Duty >= stop).ToArray();
            return new Calibration
            {
                StartDuty = start,
                // A fan near its threshold can measure a stop above its start; it then counts as stopping where it starts.
                StopDuty = stop,
                MinRpm = running.Min(point => point.Rpm),
                MaxRpm = running.Max(point => point.Rpm),
                Rising = rising,
                Falling = falling,
                When = when
            };
        }

        private void AddRefinement()
        {
            // The turnaround endpoint belongs to both sweeps.
            if (_fallsFirst)
                _rising[_falling.First().Key] = _falling.First().Value;
            else
                _falling[_rising.Last().Key] = _rising.Last().Value;

            AddThreshold(rising: !_fallsFirst);
            AddThreshold(rising: _fallsFirst);
        }

        // Adds 2% points between the last stopped and the first spinning coarse duty. The fan first
        // moves to a duty where it is in the right state: stopped before a rising pass, spinning before a falling one.
        private void AddThreshold(bool rising)
        {
            var table = (rising ? _rising : _falling).ToArray();
            var edge = Array.FindIndex(table, point => Spinning(point.Value));
            if (edge < 1 || Spinning(table[edge - 1].Value))
                return;

            var duties = new List<double>();
            for (var duty = table[edge - 1].Key + 2; duty < table[edge].Key; duty += 2)
                duties.Add(duty);
            if (duties.Count == 0)
                return;

            var prior = _requests[^1].Duty;
            if (rising)
            {
                var stopped = _falling.Where(point => !Spinning(point.Value)).Select(point => point.Key).DefaultIfEmpty(Minimum).Max();
                var approach = Math.Min(duties[0], stopped);
                if (prior > approach)
                    _requests.Add(new PointRequest(approach, true, CalibrationPhase.Refining, Capture: false));
                _requests.AddRange(duties.Select(duty => new PointRequest(duty, true, CalibrationPhase.Refining)));
            }
            else
            {
                var spinning = _rising.Where(point => Spinning(point.Value)).Select(point => point.Key).DefaultIfEmpty(100).Min();
                var approach = Math.Max(duties[^1], spinning);
                if (prior < approach)
                    _requests.Add(new PointRequest(approach, false, CalibrationPhase.Refining, Capture: false));
                _requests.AddRange(duties.AsEnumerable().Reverse().Select(duty => new PointRequest(duty, false, CalibrationPhase.Refining)));
            }
        }

        private static bool Spinning(double rpm) => rpm > 15;
    }
}
