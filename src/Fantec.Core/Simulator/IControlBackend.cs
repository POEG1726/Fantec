using Fantec.Contracts;

namespace Fantec.Core;

public sealed record BackendFan(string Id, string Name, FanRole Role, double? EstimatedMaxRpm = null, string? SpeedSensorId = null);

public interface IControlBackend
{
    bool Simulated { get; }
    long? TachometerSequence => null;
    IReadOnlyList<BackendFan> Fans { get; }
    IReadOnlyList<SensorReading> ReadSensors();
    double? GetDuty(string fanId);
    double GetEffectiveDuty(string fanId) => GetDuty(fanId) ?? 40;
    void SetDuty(string fanId, double? duty);
    void Advance(TimeSpan elapsed);
    void Restore();
}
