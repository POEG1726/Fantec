namespace Fantec.Core;

internal sealed class AssistedOutput
{
    // Eight-bit PWM readback advances in increments of approximately 0.39 percentage points.
    private const double DutyTolerance = .5;
    public const double HighDuty = 90;

    private readonly IControlBackend _backend;
    private readonly string _id;
    private readonly double _delay;
    private readonly double? _rate;
    private double? _actual;
    private bool _hasFeedback;
    private double _secondsSinceCommand;
    private double _latestArrival = double.PositiveInfinity;
    private double _highHold;

    public AssistedOutput(IControlBackend backend, BackendFan descriptor)
    {
        _backend = backend;
        _id = descriptor.Id;
        _delay = descriptor.OutputDelaySeconds is double delay && double.IsFinite(delay) && delay > 0 ? delay : 0;
        _rate = descriptor.OutputRampPercentPerSecond is double slew && double.IsFinite(slew) && slew > 0 ? slew : null;
        Original = backend.GetDuty(_id);
        Readback();
        Command = _actual ?? backend.GetEffectiveDuty(_id);
        _highHold = Original >= HighDuty ? _delay : 0;
    }

    public double? Original { get; }
    public double Command { get; private set; }
    public double Duty => _actual ?? Command;
    public bool HasCommand { get; private set; }
    public bool HasFeedback => _hasFeedback;
    public bool TracksPhysicalRamp => _hasFeedback && _rate is <= 20;
    public bool ReservesHighDuty => Command >= HighDuty || _actual >= HighDuty || _highHold > 0;
    public bool OutputIsHigh => _actual >= HighDuty || Original >= HighDuty;
    public bool TimedOut => _hasFeedback && _secondsSinceCommand >= _latestArrival;
    public double StepEstimate => 3.5 + (TracksPhysicalRamp && _rate is double rate ? _delay + 10 / rate : 0);

    public void Refresh(double seconds)
    {
        _secondsSinceCommand += seconds;
        _highHold = Math.Max(0, _highHold - seconds);
        Readback();
    }

    public double NextCommand(double target, double maxStep) => TracksPhysicalRamp || Math.Abs(target - Command) <= maxStep
        ? target : Command + Math.CopySign(maxStep, target - Command);

    public void Set(double command)
    {
        if (_hasFeedback && _backend.GetDuty(_id) is >= HighDuty && command < HighDuty)
            _highHold = _delay;

        // The actuator supplies its own ramp. Allow extra time for unknown firmware behavior.
        _latestArrival = _delay + (_rate is double rate ? Math.Abs(command - Duty) / rate + 3 : 35);
        _secondsSinceCommand = 0;
        _backend.SetDuty(_id, command);
        Command = command;
        HasCommand = true;
        Readback();
    }

    public bool ReachedCommand => !_hasFeedback || (_actual is double duty &&
        Math.Abs(duty - Command) <= DutyTolerance && _secondsSinceCommand >= _delay);

    private void Readback()
    {
        _actual = _backend.GetActualDuty(_id) is double value && double.IsFinite(value) && value is >= 0 and <= 100 ? value : null;
        _hasFeedback |= _actual is not null;
    }
}
