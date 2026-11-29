using Fantec.Contracts;

namespace Fantec.Core;

public sealed class AutoPairing
{
    private enum Phase { Baseline, Probe, Return }

    private readonly IControlBackend _backend;
    private readonly Fan[] _fans;
    private readonly double?[] _original;
    private readonly AssistedTemperatureGuard _temperature;
    private readonly AssistedTachometerGuard _tachometers;
    private readonly double _pumpMinimum;
    private readonly List<PairingResult> _results = [];
    private readonly HashSet<string> _usedTachometers = new(StringComparer.Ordinal);
    private readonly PairingSamples _samples = new();
    private IReadOnlyDictionary<string, double> _baseline = new Dictionary<string, double>();
    private IReadOnlyDictionary<string, double> _probe = new Dictionary<string, double>();
    private int _index;
    private Phase _phase;
    private double _duty;
    private bool _running = true;

    public AutoPairing(IControlBackend backend, IReadOnlyList<Fan> fans, Settings settings,
        Action<SensorReading>? onIgnoredTemperature = null)
    {
        _backend = backend;
        _fans = fans.ToArray();
        _pumpMinimum = settings.PumpMinimumDuty;
        if (_fans.Length == 0 || _fans.Select(fan => fan.Id).Distinct(StringComparer.Ordinal).Count() != _fans.Length)
            throw new FantecException(ErrorCode.Invalid, "Select one or more distinct fans.");
        if (!double.IsFinite(_pumpMinimum) || _pumpMinimum is < 0 or > 100 || !double.IsFinite(settings.CalibrationTemperatureLimit))
            throw new FantecException(ErrorCode.Invalid, "Invalid pump minimum or pairing temperature limit.");

        var available = backend.Fans.Select(fan => fan.Id).ToHashSet(StringComparer.Ordinal);
        if (_fans.Any(fan => !available.Contains(fan.Id)))
            throw new FantecException(ErrorCode.NotFound, "A selected fan is no longer available.");
        if (_fans.Any(fan => fan.Role == FanRole.Pump && backend.GetEffectiveDuty(fan.Id) < _pumpMinimum))
            throw new FantecException(ErrorCode.Invalid, "A pump is below its safe starting duty.");

        _original = _fans.Select(fan => backend.GetDuty(fan.Id)).ToArray();
        _duty = backend.GetEffectiveDuty(_fans[0].Id);
        var initial = backend.ReadSensors();
        _temperature = new AssistedTemperatureGuard(initial, settings, "pairing", onIgnoredTemperature);
        _tachometers = new AssistedTachometerGuard(_fans.Select(fan => fan.SpeedSensorId).OfType<string>());
        _tachometers.ExpectAvailable(AssistedTachometerGuard.ReadValues(initial));
    }

    public bool IsRunning => _running;
    public bool Succeeded { get; private set; }
    public string? Error { get; private set; }
    public PairingProgress Progress => new()
    {
        Running = _running,
        Percent = Math.Min(100, 100d * (_index + (_running ? (int)_phase / 3d : 0)) / _fans.Length),
        CurrentFanId = _running ? _fans[_index].Id : null,
        Results = _results.ToArray()
    };

    public void Tick(TimeSpan elapsed)
    {
        if (!_running || elapsed <= TimeSpan.Zero)
            return;

        try
        {
            var readings = _backend.ReadSensors();
            if (_temperature.Read(readings) is { } hot)
            {
                Finish($"Pairing temperature limit reached at {hot.Name}.");
                return;
            }

            var tachometers = AssistedTachometerGuard.ReadValues(readings);
            if (_phase == Phase.Baseline)
                _tachometers.ExpectAvailable(tachometers);
            if (_tachometers.Check(tachometers, elapsed) is { } gap)
            {
                if (gap.Expired)
                    Finish($"Tachometer signal '{gap.SensorId}' lost during pairing after 3 seconds.");
                else
                    _samples.Reset();
                return;
            }

            var fan = _fans[_index];
            var low = fan.Role == FanRole.Pump ? Math.Max(42, _pumpMinimum) : 42;
            var target = _phase == Phase.Probe ? Math.Max(95, low) : low;
            var seconds = elapsed.TotalSeconds;
            if (Math.Abs(target - _duty) > 1e-8)
            {
                _duty += Math.Clamp(target - _duty, -20 * seconds, 20 * seconds);
                _backend.SetDuty(fan.Id, _duty);
                return;
            }

            if (_backend.GetDuty(fan.Id) != target)
                _backend.SetDuty(fan.Id, target);

            if (!_samples.Add(tachometers, seconds, out var medians))
                return;
            _samples.Reset();

            switch (_phase)
            {
                case Phase.Baseline:
                    _baseline = medians;
                    _phase = Phase.Probe;
                    break;
                case Phase.Probe:
                    _probe = medians;
                    _phase = Phase.Return;
                    break;
                case Phase.Return:
                    _results.Add(Match(fan.Id, medians));
                    _backend.SetDuty(fan.Id, _original[_index]);
                    _index++;
                    if (_index == _fans.Length)
                        Finish(null);
                    else
                    {
                        _phase = Phase.Baseline;
                        _duty = _backend.GetEffectiveDuty(_fans[_index].Id);
                    }
                    break;
            }
        }
        catch (Exception error)
        {
            Finish($"Pairing failed: {error.Message}");
        }
    }

    public void Cancel() => Finish("Pairing cancelled.");

    private PairingResult Match(string fanId, IReadOnlyDictionary<string, double> returned)
    {
        var matches = new List<(string Id, double Strength)>();
        foreach (var (sensor, peak) in _probe)
        {
            if (_usedTachometers.Contains(sensor) || !_baseline.TryGetValue(sensor, out var before) ||
                !returned.TryGetValue(sensor, out var after))
                continue;

            var change = peak - Math.Max(before, after);
            if (change < 75 || change < peak * .10)
                continue;

            var balance = change / (peak - Math.Min(before, after));
            matches.Add((sensor, balance * change));
        }

        var ordered = matches.OrderByDescending(match => match.Strength).ToArray();
        if (ordered.Length == 0 || (ordered.Length > 1 && ordered[1].Strength >= ordered[0].Strength * .75))
            return new PairingResult(fanId, null, 0);

        var best = ordered[0];
        var separation = ordered.Length == 1 ? 1 : 1 - ordered[1].Strength / best.Strength;
        _usedTachometers.Add(best.Id);
        return new PairingResult(fanId, best.Id, Math.Min(1, best.Strength / 400) * separation);
    }

    private void Finish(string? error)
    {
        if (!_running)
            return;

        var restoreError = AssistedSafety.Restore(_backend, _fans.Select((fan, index) => (fan.Id, _original[index])));
        Error = restoreError is null ? error : error is null ? restoreError : $"{error} {restoreError}";
        Succeeded = Error is null;
        _running = false;
    }

    private sealed class PairingSamples
    {
        private readonly Queue<(double At, IReadOnlyDictionary<string, double> Values)> _samples = new();
        private double _seconds;

        public bool Add(IReadOnlyDictionary<string, double> values, double seconds, out IReadOnlyDictionary<string, double> medians)
        {
            _seconds += seconds;
            _samples.Enqueue((_seconds, values));
            while (_samples.Count > 3 && _seconds - _samples.Peek().At > 1)
                _samples.Dequeue();

            var result = new Dictionary<string, double>(StringComparer.Ordinal);
            medians = result;
            if (_seconds < 1.5 || _samples.Count < 3)
                return false;

            foreach (var (id, rpm) in values)
            {
                var observed = _samples.Where(sample => sample.Values.ContainsKey(id)).Select(sample => sample.Values[id]).Order().ToArray();
                if (observed.Length < 3)
                    continue;
                if (_seconds < 5 && observed[^1] - observed[0] > Math.Max(30, rpm * .025))
                    return false;

                var middle = observed.Length / 2;
                result[id] = (observed[middle] + observed[(observed.Length - 1) / 2]) / 2;
            }

            return true;
        }

        public void Reset()
        {
            _samples.Clear();
            _seconds = 0;
        }
    }
}
