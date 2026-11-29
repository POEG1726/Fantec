using Fantec.Core;

namespace Fantec.Hardware;

internal interface INctFanDevice
{
    string Identity { get; }
    bool IsMapped(int index);
    NctFanOriginal CaptureOriginal(int index);
    void SetDuty(int index, NctFanOriginal original, byte command);
    bool TryRestore(int index, NctFanOriginal original);
}

internal sealed class NctFanSession(INctFanDevice device, int index, string id, string label,
    NctFanJournal journal, TimeProvider clock)
{
    private const int MaximumResends = 2;
    private const double DutyTolerance = 1.5; // LHM rounds NCT output to whole percentages.
    private static readonly TimeSpan ObserveInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RecoveryRetryInterval = TimeSpan.FromSeconds(5);
    private byte? _command;
    private double? _previousObservation;
    private long _lastObservation;
    private int _resends;
    private bool _restorePending;

    public string Id => id;
    public INctFanDevice Device => device;
    public bool Restoring => _restorePending;
    public double? AppliedDuty { get; private set; }
    public bool Failed { get; private set; }

    public void Set(double duty, double? observed)
    {
        if (!device.IsMapped(index))
            throw new FanControlException($"'{label}' has no LibreHardwareMonitor fan control mapping.");
        if (!double.IsFinite(duty) || duty is < 0 or > 100)
            throw new FanControlException("Fan duty must be between 0 and 100 percent.");
        var command = (byte)Math.Ceiling(duty * 255 / 100);
        if (_command == command && !_restorePending)
        {
            AppliedDuty = duty;
            return;
        }

        var entry = journal.Find(device.Identity, index);
        if (entry is null)
        {
            entry = new NctFanEntry(device.Identity, index, id, device.CaptureOriginal(index));
            Persist(() => journal.Save(entry));
        }

        device.SetDuty(index, entry.Original, command);
        if (_command is null || _restorePending)
        {
            _previousObservation = observed;
            _lastObservation = clock.GetTimestamp();
            _resends = 0;
        }
        _restorePending = false;
        _command = command;
        AppliedDuty = duty;
    }

    public string? Observe(double? observed)
    {
        var now = clock.GetTimestamp();
        if (_restorePending)
        {
            if (clock.GetElapsedTime(_lastObservation, now) >= RecoveryRetryInterval)
                try { Restore(); }
                catch (FanControlException) { }
            return null;
        }
        if (_command is not { } command || clock.GetElapsedTime(_lastObservation, now) < ObserveInterval)
            return null;

        var error = Distance(command, observed);
        var movingTowardTarget = error is { } current && (current <= DutyTolerance ||
            Distance(command, _previousObservation) is { } previous && previous - current >= 0.75);
        _previousObservation = observed;
        _lastObservation = now;
        if (movingTowardTarget)
        {
            _resends = 0;
            Failed = false;
            return null;
        }
        if (_resends < MaximumResends && journal.Find(device.Identity, index) is { } entry)
        {
            _resends++;
            try { device.SetDuty(index, entry.Original, command); }
            catch (FanControlException) { }
            return null;
        }
        if (Failed)
            return null;
        Failed = true;
        return $"'{label}' is not following its commanded fan duty after repeated attempts.";
    }

    public void Restore()
    {
        if (journal.Find(device.Identity, index) is { } entry)
        {
            if (!device.IsMapped(index))
                throw new FanControlException($"'{label}' has no LibreHardwareMonitor fan control mapping.");
            _restorePending = true;
            _lastObservation = clock.GetTimestamp();
            // LHM can clear its private restore flag even if its handshake
            // fails. TryRestore re-primes the saved state before each attempt.
            try
            {
                if (!device.TryRestore(index, entry.Original) && !device.TryRestore(index, entry.Original))
                    throw new FanControlException($"Could not verify the original Nuvoton fan settings for '{label}'.");
                Persist(() => journal.Forget(device.Identity, index));
            }
            catch (FanControlException)
            {
                Failed = true;
                throw;
            }
        }
        _restorePending = false;
        _command = null;
        AppliedDuty = null;
        Failed = false;
    }

    private static double? Distance(byte command, double? observed) =>
        observed is { } value && double.IsFinite(value) ? Math.Abs(command * 100d / 255 - value) : null;

    private void Persist(Action action)
    {
        try { action(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FanControlException($"Could not save the Nuvoton restore journal for '{label}'. {exception.Message}");
        }
    }
}
