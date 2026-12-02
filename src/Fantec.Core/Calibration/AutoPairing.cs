using Fantec.Contracts;

namespace Fantec.Core;

// Raises one fan at a time from a low duty to 95% and back, and pairs it with the RPM sensor that followed.
// Each phase waits a fixed settle time and then takes the median of every RPM sensor.
public sealed class AutoPairing
{
    private enum Phase { Baseline, Probe, Return }

    private readonly IControlBackend _backend;
    private readonly Fan[] _fans;
    private readonly double?[] _original;
    private readonly double _pumpMinimum;
    private readonly List<PairingResult> _results = [];
    private readonly HashSet<string> _usedTachometers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<double>> _samples = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, double> _baseline = new Dictionary<string, double>();
    private IReadOnlyDictionary<string, double> _probe = new Dictionary<string, double>();
    private int _index;
    private Phase _phase;
    private double _duty;
    private double _dwell;
    private bool _running = true;

    public AutoPairing(IControlBackend backend, IReadOnlyList<Fan> fans, Settings settings)
    {
        _backend = backend;
        _fans = fans.ToArray();
        _pumpMinimum = settings.PumpMinimumDuty;
        if (_fans.Length == 0 || _fans.Select(fan => fan.Id).Distinct(StringComparer.Ordinal).Count() != _fans.Length)
            throw new FantecException(ErrorCode.Invalid, "Select one or more distinct fans.");

        _original = _fans.Select(fan => backend.GetDuty(fan.Id)).ToArray();
        _duty = backend.GetEffectiveDuty(_fans[0].Id);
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
            var fan = _fans[_index];
            var low = fan.Role switch { FanRole.Pump => Math.Max(42, _pumpMinimum), FanRole.CpuCooler => 60, _ => 42 };
            var target = _phase == Phase.Probe ? Math.Max(95, low) : low;
            if (_duty != target)
            {
                var step = 20 * elapsed.TotalSeconds;
                _duty = Math.Abs(target - _duty) <= step ? target : _duty + Math.CopySign(step, target - _duty);
                _backend.SetDuty(fan.Id, _duty);
                _dwell = 0;
                _samples.Clear();
                return;
            }

            _dwell += elapsed.TotalSeconds;
            if (_dwell > BatchCalibration.SettleSeconds)
                foreach (var reading in readings)
                    if (reading is { Kind: SensorKind.FanSpeed, Value: { } rpm })
                        (_samples.TryGetValue(reading.Id, out var list) ? list : _samples[reading.Id] = []).Add(rpm);
            if (_dwell < BatchCalibration.SettleSeconds + BatchCalibration.SampleSeconds)
                return;

            var medians = _samples.ToDictionary(sample => sample.Key, sample => Median(sample.Value), StringComparer.Ordinal);
            _samples.Clear();
            _dwell = 0;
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
                    _phase = Phase.Baseline;
                    if (_index == _fans.Length)
                        Finish(null);
                    else
                        _duty = _backend.GetEffectiveDuty(_fans[_index].Id);
                    break;
            }
        }
        catch (Exception error)
        {
            Finish($"Pairing failed: {error.Message}");
        }
    }

    public void Cancel() => Finish("Pairing cancelled.");

    private static double Median(List<double> values)
    {
        var ordered = values.Order().ToArray();
        return (ordered[ordered.Length / 2] + ordered[(ordered.Length - 1) / 2]) / 2;
    }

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

        _running = false;
        Error = error;
        Succeeded = error is null;
        for (var index = 0; index < _fans.Length; index++)
            _backend.SetDuty(_fans[index].Id, _original[index]);
    }
}
