using Fantec.Contracts;

namespace Fantec.Core;

public sealed class BatchCalibration
{
    private const double RampRate = 20;
    private const double HighDuty = AssistedOutput.HighDuty;
    private const double ParkDuty = 85;
    private readonly IControlBackend _backend;
    private readonly TimeProvider _clock;
    private readonly AssistedTemperatureGuard _temperature;
    private readonly AssistedTachometerGuard _tachometers;
    private readonly AssistedCoolingGuard _cooling;
    private readonly AssistedSampleClock _sampleClock;
    private readonly Track[] _tracks;
    private readonly int _highDutyLimit;
    private readonly bool _synchronizeCoarseSweep;
    private CalibrationPhase? _terminalPhase;
    private string? _error;
    private double _seconds;
    private bool _ownsSweep;
    private Track? _cpuLowTrack;

    public BatchCalibration(IControlBackend backend, IReadOnlyList<Fan> fans, Settings settings, TimeProvider clock,
        Action<SensorReading>? onIgnoredTemperature = null, IReadOnlyList<Fan>? configuredFans = null)
    {
        _backend = backend;
        _clock = clock;
        _highDutyLimit = (fans.Count + 1) / 2;
        if (fans.Count == 0 || fans.Select(fan => fan.Id).Distinct(StringComparer.Ordinal).Count() != fans.Count)
            throw new FantecException(ErrorCode.Invalid, "Select one or more distinct fans.");
        if (!double.IsFinite(settings.PumpMinimumDuty) || settings.PumpMinimumDuty is < 0 or > 100 ||
            !double.IsFinite(settings.CalibrationTemperatureLimit))
            throw new FantecException(ErrorCode.Invalid, "Invalid pump minimum or calibration temperature limit.");
        if (fans.Any(fan => string.IsNullOrEmpty(fan.SpeedSensorId)) ||
            fans.Select(fan => fan.SpeedSensorId).Distinct(StringComparer.Ordinal).Count() != fans.Count)
            throw new FantecException(ErrorCode.Invalid, "Each selected fan needs a distinct paired RPM sensor.");

        var groups = BalanceGroups(backend, fans, _highDutyLimit);
        _tracks = fans.Select(fan => new Track(
            fan, groups[fan.Id].FallsFirst, groups[fan.Id].EstimatedRpm,
            fan.Role == FanRole.Pump ? settings.PumpMinimumDuty : 0,
            new AssistedOutput(backend, backend.Fans.First(detected => detected.Id == fan.Id)))).ToArray();
        if (_tracks.FirstOrDefault(track => !double.IsFinite(track.Duty) || track.Duty < track.Minimum || track.Duty > 100) is { } unsafeTrack)
            throw new FantecException(ErrorCode.Invalid, $"'{unsafeTrack.Fan.DisplayName}' is outside its safe starting duty range.");
        if (_tracks.Count(track => track.Output.ReservesHighDuty) > _highDutyLimit)
            throw new FantecException(ErrorCode.Invalid, "Too many selected fans are already at or above 90% duty.");
        var protectedHigh = _tracks.Count(track => track.Minimum >= HighDuty);
        if (protectedHigh > _highDutyLimit || (protectedHigh == _highDutyLimit && protectedHigh < _tracks.Length))
            throw new FantecException(ErrorCode.Invalid, "The pump minimum leaves no safe high-duty sweep for this selection.");

        // If safety roles overfill Falling, the high-duty allocator staggers its members.
        // Otherwise both groups advance together so their opposed steps cancel duty changes.
        _synchronizeCoarseSweep = protectedHigh == 0 && groups.Values.Count(group => group.FallsFirst) <= _highDutyLimit &&
            _tracks.Count(track => track.IsCpuCooler) <= 1 &&
            (_tracks.All(track => track.Output.TracksPhysicalRamp) || _tracks.All(track => !track.Output.TracksPhysicalRamp));
        _temperature = new AssistedTemperatureGuard(backend.ReadSensors(), settings, "calibration", onIgnoredTemperature);
        _cooling = new AssistedCoolingGuard(backend, configuredFans ?? fans, settings.PumpMinimumDuty);
        _tachometers = new AssistedTachometerGuard(fans.Select(fan => fan.SpeedSensorId!).Concat(_cooling.Tachometers));
        _sampleClock = new AssistedSampleClock(backend);
    }

    public bool IsRunning => _terminalPhase is null;
    public bool Succeeded => _terminalPhase == CalibrationPhase.Done;
    public string? Error => _error;
    public IReadOnlyDictionary<string, Calibration> Results { get; private set; } = new Dictionary<string, Calibration>();

    public CalibrationProgress Progress
    {
        get
        {
            var running = IsRunning;
            var coarseStep = CurrentCoarseStep();
            return new CalibrationProgress
            {
                Running = running,
                Percent = 100 * _tracks.Average(track => track.FractionComplete),
                SecondsRemaining = running ? _tracks.Max(track => track.EstimateRemaining(_seconds)) : 0,
                Fans = _tracks.Select(track => new CalibrationFanProgress
                {
                    FanId = track.Fan.Id,
                    Phase = _terminalPhase is CalibrationPhase.Failed or CalibrationPhase.Cancelled
                        ? _terminalPhase.Value : track.Phase(coarseStep),
                    Duty = track.Output.Duty,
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
            var seconds = elapsed.TotalSeconds;
            var readings = _backend.ReadSensors();
            foreach (var track in _tracks)
                track.Output.Refresh(seconds);
            var tachometers = AssistedTachometerGuard.ReadValues(readings);
            var stoppedPumps = _cooling.StoppedPumps(tachometers);
            if (stoppedPumps.Length != 0)
            {
                Finish(CalibrationPhase.Failed, AssistedCoolingGuard.PumpStopMessage(stoppedPumps, "calibration"), stoppedPumps);
                return;
            }

            if (_temperature.Read(readings) is { } hot)
            {
                Finish(CalibrationPhase.Failed, $"Calibration temperature limit reached at {hot.Name}.");
                return;
            }

            var stoppedCpuCoolers = _cooling.StoppedCpuCoolers(tachometers).ToArray();
            if (stoppedCpuCoolers.Length > 1 || (stoppedCpuCoolers.Length == 1 && _cpuLowTrack is not null &&
                _cpuLowTrack.Fan.Id != stoppedCpuCoolers[0].Id))
            {
                Finish(CalibrationPhase.Failed, $"CPU cooler '{stoppedCpuCoolers[0].DisplayName}' stopped while another could stop during calibration.");
                return;
            }

            if (_tachometers.Check(tachometers, elapsed) is { } gap)
            {
                _sampleClock.Reset();
                if (gap.Expired)
                {
                    var fan = _tracks.FirstOrDefault(track => track.Fan.SpeedSensorId == gap.SensorId)?.Fan ?? _cooling.FanForTachometer(gap.SensorId);
                    Finish(CalibrationPhase.Failed, $"Tachometer signal lost for '{fan?.DisplayName ?? gap.SensorId}' after 3 seconds.");
                }
                else
                {
                    foreach (var track in _tracks)
                        track.InterruptSampling(tachometers.TryGetValue(track.Fan.SpeedSensorId!, out var rpm) ? rpm : null);
                }

                return;
            }

            _seconds += seconds;
            var sampleSeconds = _sampleClock.Read(elapsed);
            var coarseStep = CurrentCoarseStep();
            if (!_ownsSweep)
            {
                foreach (var track in _tracks)
                    SetDuty(track, track.Duty);
                _ownsSweep = true;
            }

            foreach (var track in _tracks)
            {
                var failure = track.Observe(tachometers[track.Fan.SpeedSensorId!], sampleSeconds, coarseStep);
                if (failure is not null)
                {
                    if (track.IsCpuCooler && track.FailedToSpin)
                    {
                        Finish(CalibrationPhase.Failed, failure);
                        return;
                    }
                    FailTrack(track, failure);
                }
            }

            if (stoppedCpuCoolers.Length != 0 && !_tracks.Any(track => track.Fan.Id == stoppedCpuCoolers[0].Id) &&
                _tracks.Any(track => track.IsCpuCooler && track.RequestedDuty(CurrentCoarseStep()) < track.CpuSafeDuty))
                Finish(CalibrationPhase.Failed, $"CPU cooler '{stoppedCpuCoolers[0].DisplayName}' outside this calibration is stopped.");
            else if (_tracks.All(track => track.Complete))
                Finish(_tracks.All(track => track.Error is not null) ? CalibrationPhase.Failed : CalibrationPhase.Done);
            else
                UpdateDuties(seconds * RampRate, CurrentCoarseStep(), stoppedCpuCoolers);
        }
        catch (Exception error)
        {
            Finish(CalibrationPhase.Failed, $"Calibration failed: {error.Message}");
        }
    }

    public void Cancel() => Finish(CalibrationPhase.Cancelled);

    private int? CurrentCoarseStep() => _synchronizeCoarseSweep ? _tracks.Min(track => track.CoarseStep) : null;

    private void FailTrack(Track track, string error)
    {
        track.Error = error;
        if (AssistedSafety.Restore(_backend, [(track.Fan, track.Original)]) is { } restoreError)
            throw new FanControlException($"{error} {restoreError}");
    }

    private void SetDuty(Track track, double duty)
    {
        try { track.Output.Set(duty); }
        catch (FanControlException error) { FailTrack(track, $"Could not set calibration duty for '{track.Fan.DisplayName}'. {error.Message}"); }
    }

    private void UpdateDuties(double maxChange, int? coarseStep, Fan[] stoppedCpuCoolers)
    {
        if (_cpuLowTrack is { } prior && prior.Rpm > 0 && (prior.Error is not null ||
            prior.Output.ReachedCommand && prior.Output.Duty >= prior.CpuSafeDuty && prior.RequestedDuty(coarseStep) >= prior.CpuSafeDuty))
            _cpuLowTrack = null;
        _cpuLowTrack ??= _tracks.LastOrDefault(track => track.Error is null && track.IsCpuCooler && track.RequestedDuty(coarseStep) < track.CpuSafeDuty &&
            (stoppedCpuCoolers.Length == 0 || stoppedCpuCoolers[0].Id == track.Fan.Id));

        double Target(Track track)
        {
            var requested = track.RequestedDuty(coarseStep);
            return track.IsCpuCooler && track != _cpuLowTrack ? Math.Max(requested, track.CpuSafeDuty) : requested;
        }

        foreach (var track in _tracks.Where(track => track.Error is null).OrderBy(track => track.IsCpuCooler))
        {
            var target = Target(track);
            if (target < track.Duty)
                SetDuty(track, track.Output.NextCommand(target, maxChange));
        }

        var high = _tracks.Count(track => track.Error is null ? track.Output.ReservesHighDuty : track.Output.OutputIsHigh);
        foreach (var track in _tracks)
        {
            if (track.Error is not null)
                continue;
            var next = track.Output.NextCommand(Target(track), maxChange);
            if (next <= track.Duty)
                continue;

            if (!track.Output.ReservesHighDuty && next >= HighDuty)
            {
                if (high >= _highDutyLimit)
                    next = track.Output.TracksPhysicalRamp ? track.Duty : Math.Max(track.Duty, HighDuty - .5);
                else
                    high++;
            }

            if (next > track.Duty)
                SetDuty(track, next);
        }
    }

    private void Finish(CalibrationPhase phase, string? error = null, IReadOnlyList<ProtectedCoolingFan>? stoppedPumps = null)
    {
        if (_terminalPhase is not null)
            return;

        var emergency = stoppedPumps ?? [];
        var prior = emergency.Select(pump => (pump.Fan, pump.RecoveryDuty)).Concat(
            _tracks.Where(track => (error is not null || track.Error is null) && !emergency.Any(pump => pump.Fan.Id == track.Fan.Id))
                .Select(track => (track.Fan, track.Original)));
        var restoreError = AssistedSafety.Restore(_backend, prior);
        if (restoreError is not null)
        {
            phase = CalibrationPhase.Failed;
            error = error is null ? restoreError : $"{error} {restoreError}";
        }

        if (phase == CalibrationPhase.Done)
        {
            var when = _clock.GetUtcNow();
            Results = _tracks.Where(track => track.Error is null)
                .ToDictionary(track => track.Fan.Id, track => track.Result(when), StringComparer.Ordinal);
        }

        _error = error;
        _terminalPhase = phase;
    }

    private sealed record GroupAssignment(bool FallsFirst, double EstimatedRpm);

    private static Dictionary<string, GroupAssignment> BalanceGroups(IControlBackend backend, IReadOnlyList<Fan> fans, int maxCount)
    {
        var descriptors = backend.Fans.ToDictionary(fan => fan.Id, StringComparer.Ordinal);
        var estimated = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var fan in fans)
        {
            if (!descriptors.TryGetValue(fan.Id, out var descriptor))
                throw new FantecException(ErrorCode.NotFound, $"Unknown fan '{fan.DisplayName}'.");
            var maximum = fan.Calibration?.MaxRpm ?? descriptor.EstimatedMaxRpm ?? 0;
            estimated.Add(fan.Id, double.IsFinite(maximum) && maximum > 0 ? maximum : 0);
        }

        var protectedFans = fans.Where(fan => fan.Role is FanRole.CpuCooler or FanRole.Pump).ToArray();
        var groups = protectedFans.ToDictionary(fan => fan.Id, fan => new GroupAssignment(true, estimated[fan.Id]), StringComparer.Ordinal);
        var fallingCount = protectedFans.Length;
        var fallingRpm = protectedFans.Sum(fan => Weight(estimated[fan.Id]));
        var risingCount = 0;
        var risingRpm = 0d;
        foreach (var fan in fans.Where(fan => !groups.ContainsKey(fan.Id)).OrderByDescending(fan => estimated[fan.Id]))
        {
            var falls = risingCount == maxCount || (fallingCount < maxCount && fallingRpm < risingRpm);
            groups.Add(fan.Id, new GroupAssignment(falls, estimated[fan.Id]));
            if (falls)
            {
                fallingCount++;
                fallingRpm += Weight(estimated[fan.Id]);
            }
            else
            {
                risingCount++;
                risingRpm += Weight(estimated[fan.Id]);
            }
        }

        return groups;
    }

    private static double Weight(double estimatedRpm) => estimatedRpm > 0 ? estimatedRpm : 1500;

    private sealed record PointRequest(double Duty, bool Rising, CalibrationPhase Phase, int? CoarseStep = null,
        bool Capture = true, bool Threshold = false);

    private sealed class Track
    {
        private const double NormalThresholdSampleSeconds = 3;
        private readonly List<PointRequest> _requests;
        private readonly int _coarseCount;
        private readonly bool _fallsFirst;
        private readonly SortedDictionary<double, double> _rising = new();
        private readonly SortedDictionary<double, double> _falling = new();
        private readonly AdaptiveSettling _settling = new();
        private readonly List<PointRequest> _unstableCoarse = [];
        private int _index;
        private double _estimatedRpm;
        private bool _retry;
        private double _extraThresholdSampleSeconds = 30;

        public Track(Fan fan, bool fallsFirst, double estimatedRpm, double minimum, AssistedOutput output)
        {
            Fan = fan;
            _fallsFirst = fallsFirst;
            _estimatedRpm = estimatedRpm;
            Minimum = minimum;
            Output = output;
            var coarse = Enumerable.Range(0, 11).Select(i => Math.Max(i * 10d, minimum)).ToArray();
            var first = fallsFirst ? coarse.Reverse() : coarse;
            var reverse = fallsFirst ? coarse : coarse.Reverse();
            var firstPhase = fallsFirst ? CalibrationPhase.Falling : CalibrationPhase.Rising;
            var reversePhase = fallsFirst ? CalibrationPhase.Rising : CalibrationPhase.Falling;
            var points = first.Select((value, index) => new PointRequest(value, !fallsFirst, index == 0 ? CalibrationPhase.Preparing : firstPhase, index))
                .Concat(reverse.Skip(1).Select((value, index) => new PointRequest(value, fallsFirst, reversePhase, index + coarse.Length))).ToArray();
            _requests = points.Where((point, index) => index == 0 || point.Duty != points[index - 1].Duty).ToList();
            _coarseCount = _requests.Count;
        }

        public Fan Fan { get; }
        public double Minimum { get; }
        public AssistedOutput Output { get; }
        public double? Original => Output.Original;
        public double Duty => Output.Command;
        public double? Rpm { get; private set; }
        public string? Error { get; set; }
        public bool FailedToSpin { get; private set; }
        public bool Complete => Error is not null || _index == _requests.Count;
        public bool IsCpuCooler => Fan.Role == FanRole.CpuCooler;
        public double CpuSafeDuty => Math.Clamp((Fan.Calibration?.StartDuty ?? 65) + 5, 55, 85);
        public int? CoarseStep => Complete ? null : _requests[_index].CoarseStep;
        public double FractionComplete => Complete ? 1 : _index < _coarseCount
            ? .75 * _index / _coarseCount
            : .75 + .25 * (_index - _coarseCount) / (_requests.Count - _coarseCount);

        public CalibrationPhase Phase(int? coarseStep)
        {
            if (Error is not null)
                return CalibrationPhase.Failed;
            if (coarseStep is not int step)
                return Complete ? CalibrationPhase.Done : _requests[_index].Phase;
            if (step == 0)
                return CalibrationPhase.Preparing;
            var rising = step <= 10 ? !_fallsFirst : _fallsFirst;
            return rising ? CalibrationPhase.Rising : CalibrationPhase.Falling;
        }

        public double EstimateRemaining(double seconds)
        {
            if (Complete)
                return 0;

            var remaining = _requests.Count - _index + (_index < _coarseCount ? 6 : 0);
            var secondsPerPoint = _index > 1 ? Math.Clamp(seconds / _index, 1, Output.StepEstimate + 4.5) : Output.StepEstimate;
            return remaining * secondsPerPoint;
        }

        public double RequestedDuty(int? coarseStep) => Waiting(coarseStep) ? Duty : Complete ? Math.Max(Minimum, ParkDuty) : _requests[_index].Duty;

        private bool Waiting(int? coarseStep) => coarseStep is not null && CoarseStep != coarseStep;

        public void InterruptSampling(double? rpm)
        {
            Rpm = rpm;
            _settling.Reset();
        }

        public string? Observe(double rpm, double seconds, int? coarseStep)
        {
            Rpm = rpm;
            if (Complete || Waiting(coarseStep) || Math.Abs(Duty - _requests[_index].Duty) > 1e-8)
                return null;

            if (!Output.ReachedCommand)
            {
                _settling.Reset();
                return Output.TimedOut ? $"'{Fan.DisplayName}' did not reach its requested calibration duty of {Duty:0.##}%." : null;
            }

            if (seconds <= 0)
                return null;

            var point = _requests[_index];
            var possibleThreshold = point.CoarseStep is not null && Fan.Role != FanRole.Pump && point.Duty < HighDuty &&
                !HasLowerSteadySpeed(point);
            double? thresholdTimeout = point.Threshold
                ? Math.Min(8, NormalThresholdSampleSeconds + _extraThresholdSampleSeconds)
                : possibleThreshold ? 8 : null;
            var referenceRpm = _estimatedRpm > 0 ? _estimatedRpm : Math.Max(rpm, 600);
            if (!_settling.Sample(rpm, seconds, referenceRpm, out var median, out var noisy, out var flat, thresholdTimeout))
                return null;
            if (point.Threshold)
                _extraThresholdSampleSeconds = Math.Max(0, _extraThresholdSampleSeconds -
                    Math.Max(0, _settling.Seconds - NormalThresholdSampleSeconds));
            _settling.Reset();
            var unsteady = noisy || (Output.HasFeedback && !flat);
            if (unsteady && !point.Threshold && !possibleThreshold && !_retry)
            {
                _retry = true;
                return null;
            }

            _retry = false;
            if (unsteady && !point.Threshold && Output.HasFeedback)
            {
                if (!possibleThreshold)
                    return UnsteadyMessage(point.Duty);
                _unstableCoarse.Add(point);
            }
            var spinning = (!unsteady || !Output.HasFeedback && !point.Threshold) && Spinning(median);
            if (!spinning && !unsteady && !point.Threshold && ExpectsRotation(point))
            {
                FailedToSpin = true;
                return $"{Fan.DisplayName} did not spin at {point.Duty:0.##}% duty.";
            }
            if (point.Capture)
            {
                var table = point.Rising ? _rising : _falling;
                table[Output.Duty] = spinning ? median : 0;
                if (point.Duty == 100 && _estimatedRpm == 0)
                    _estimatedRpm = median;
            }

            _index++;
            if (_index == _coarseCount)
            {
                foreach (var unstable in _unstableCoarse)
                    if (HasLowerSteadySpeed(unstable))
                        return UnsteadyMessage(unstable.Duty);
                AddRefinement();
            }
            return null;
        }

        private string UnsteadyMessage(double duty) => $"'{Fan.DisplayName}' did not reach stable RPM at {duty:0.##}% duty.";

        private bool HasLowerSteadySpeed(PointRequest point) =>
            _rising.Any(sample => sample.Key <= point.Duty - 9.5 && Spinning(sample.Value)) ||
            !point.Rising && _falling.Any(sample => sample.Key <= point.Duty - 9.5 && Spinning(sample.Value));

        private bool ExpectsRotation(PointRequest request) => request.Duty >= HighDuty ||
            _rising.Any(point => point.Key <= request.Duty && Spinning(point.Value)) ||
            (!request.Rising && _falling.Any(point => point.Key <= request.Duty && Spinning(point.Value)));

        public Calibration Result(DateTimeOffset when)
        {
            var rising = _rising.Select(point => new CalibrationPoint(point.Key, point.Value)).ToArray();
            var falling = _falling.Reverse().Select(point => new CalibrationPoint(point.Key, point.Value)).ToArray();
            var running = rising.Concat(falling).Where(point => point.Rpm > 0).ToArray();
            return new Calibration
            {
                StartDuty = rising.FirstOrDefault(point => point.Rpm > 0)?.Duty ?? 100,
                StopDuty = falling.LastOrDefault(point => point.Rpm > 0)?.Duty ?? 100,
                MinRpm = running.Min(point => point.Rpm),
                MaxRpm = running.Max(point => point.Rpm),
                Rising = rising,
                Falling = falling,
                When = when
            };
        }

        private void AddRefinement()
        {
            // The turnaround endpoint belongs to both sweeps. It has already settled in the first one.
            if (_fallsFirst)
            {
                var endpoint = _falling.First();
                _rising[endpoint.Key] = endpoint.Value;
            }
            else
            {
                var endpoint = _rising.Last();
                _falling[endpoint.Key] = endpoint.Value;
            }

            if (_fallsFirst)
            {
                AddSweepRefinement(rising: false);
                AddSweepRefinement(rising: true);
            }
            else
            {
                AddSweepRefinement(rising: true);
                AddSweepRefinement(rising: false);
            }
        }

        private void AddSweepRefinement(bool rising)
        {
            var table = rising ? _rising : _falling;
            var candidates = NewTargets(table).ToArray();
            if (candidates.Length == 0)
                return;

            var priorDuty = _requests[^1].Duty;
            if (rising)
            {
                var belowStop = _falling.Where(point => !Spinning(point.Value)).Select(point => point.Key).DefaultIfEmpty(Minimum).Max();
                var initial = Math.Min(candidates[0].Duty, belowStop);
                if (priorDuty > initial)
                    _requests.Add(new PointRequest(initial, true, CalibrationPhase.Refining, Capture: false));
                _requests.AddRange(candidates.Select(point => new PointRequest(point.Duty, true, CalibrationPhase.Refining, Threshold: point.Threshold)));
            }
            else
            {
                var aboveStart = _rising.Where(point => Spinning(point.Value)).Select(point => point.Key).DefaultIfEmpty(100).Min();
                var initial = Math.Max(aboveStart, candidates[^1].Duty);
                if (priorDuty < initial)
                    _requests.Add(new PointRequest(initial, false, CalibrationPhase.Refining, Capture: false));
                _requests.AddRange(candidates.Reverse().Select(point => new PointRequest(point.Duty, false, CalibrationPhase.Refining, Threshold: point.Threshold)));
            }
        }

        private static IEnumerable<(double Duty, bool Threshold)> NewTargets(SortedDictionary<double, double> table)
        {
            var samples = table.ToArray();
            var peak = samples.Max(point => point.Value);
            for (var index = 1; index < samples.Length; index++)
            {
                var left = samples[index - 1];
                var right = samples[index];
                var width = right.Key - left.Key;
                var threshold = !Spinning(left.Value) && Spinning(right.Value);
                var nonlinear = false;
                if (Spinning(left.Value) && Spinning(right.Value) && width >= 4 && index + 1 < samples.Length)
                {
                    var next = samples[index + 1];
                    var slope = (right.Value - left.Value) / width;
                    var nextSlope = (next.Value - right.Value) / (next.Key - right.Key);
                    nonlinear = Math.Abs(slope - nextSlope) * width / 8 > peak * .005;
                }

                if (threshold || nonlinear)
                    for (var duty = left.Key + 2; duty < right.Key; duty += 2)
                        yield return (duty, threshold);
            }
        }

        private static bool Spinning(double rpm) => rpm > 15;
    }
}

internal sealed class AdaptiveSettling
{
    private readonly List<(double Time, double Rpm)> _samples = [];
    private double _seconds;
    private double _stable;
    private bool _rose;
    private bool _fell;

    public double Seconds => _seconds;

    public bool Sample(double rpm, double seconds, double referenceRpm, out double median, out bool noisy, out bool flat,
        double? thresholdTimeout = null)
    {
        _seconds += seconds;
        if (thresholdTimeout is not null && _samples.Count != 0)
        {
            var change = rpm - _samples[^1].Rpm;
            var excursion = Math.Max(5, referenceRpm * .015);
            _rose |= change > excursion;
            _fell |= change < -excursion;
        }
        _samples.Add((_seconds, rpm));
        while (_samples.Count > 3 && _seconds - _samples[1].Time >= 1)
            _samples.RemoveAt(0);

        if (_samples.Count >= 3 && _seconds - _samples[0].Time >= 1)
            _stable = Math.Abs(Slope()) < referenceRpm * .01 ? _stable + seconds : 0;

        median = 0;
        noisy = false;
        flat = _stable >= 1;
        // Pulse detection gets a short window. A slow, one-way spin-up still has time to settle.
        var timeout = thresholdTimeout ?? 8;
        if (_rose && _fell)
            timeout = Math.Min(4, timeout);
        if (_samples.Count < 3 || (!flat && _seconds < timeout))
            return false;

        var samples = _samples.Select(sample => sample.Rpm).Order().ToArray();
        var middle = samples.Length / 2;
        median = samples.Length % 2 == 0 ? (samples[middle - 1] + samples[middle]) / 2 : samples[middle];
        noisy = samples[^1] - samples[0] > Math.Max(5, median * .03);
        return thresholdTimeout is null || !noisy || _seconds >= timeout;
    }

    public void Reset()
    {
        _samples.Clear();
        _seconds = 0;
        _stable = 0;
        _rose = false;
        _fell = false;
    }

    private double Slope()
    {
        var meanTime = _samples.Average(sample => sample.Time);
        var meanRpm = _samples.Average(sample => sample.Rpm);
        var covariance = 0d;
        var variance = 0d;
        foreach (var (time, rpm) in _samples)
        {
            covariance += (time - meanTime) * (rpm - meanRpm);
            variance += (time - meanTime) * (time - meanTime);
        }

        return covariance / variance;
    }
}
