using Fantec.Contracts;

namespace Fantec.Core;

public sealed record BackendFan(string Id, string Name, FanRole Role, double? EstimatedMaxRpm = null, string? SpeedSensorId = null,
    double? OutputDelaySeconds = null, double? OutputRampPercentPerSecond = null);

public sealed class FanControlException(string message) : InvalidOperationException(message);

public interface IControlBackend
{
    bool Simulated { get; }
    long? TachometerSequence => null;
    bool PairOnDiscovery => false;
    IReadOnlyList<BackendFan> Fans { get; }
    IReadOnlyList<SensorReading> ReadSensors();
    double? GetDuty(string fanId);
    double? GetActualDuty(string fanId) => null;
    double GetEffectiveDuty(string fanId) => GetActualDuty(fanId) ?? GetDuty(fanId) ?? 40;
    bool ControlFailed(string fanId) => false;
    IReadOnlyList<string> DrainWarnings() => [];
    IReadOnlyList<SensorReading> RefreshSensors() => ReadSensors();
    bool SnapshotReadNeeded => false;
    IReadOnlyList<SensorReading> ReadSnapshotSensors() => ReadSensors();
    IReadOnlyList<SensorReading> ReadWithTelemetry(bool forSnapshot, out IReadOnlyList<TelemetryReading> telemetry)
    {
        telemetry = [];
        return forSnapshot ? ReadSnapshotSensors() : ReadSensors();
    }
    void SetDuty(string fanId, double? duty);
    void Advance(TimeSpan elapsed);
    void Restore();
}
