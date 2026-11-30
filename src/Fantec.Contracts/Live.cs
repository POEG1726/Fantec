using System.Text.Json.Serialization;

namespace Fantec.Contracts;

// Live values pushed once per second.

public sealed record SensorReading
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Group { get; init; }       // CPU, GPU, Motherboard, Memory, Storage, Liquid cooling, Custom
    public SensorKind Kind { get; init; }
    public double? Value { get; init; }               // null = missing
    public double? Min { get; init; }
    public double? Max { get; init; }
}

public enum TelemetryKind { Power, Clock, Load }
public sealed record TelemetryReading(string Id, string Name, string Group, TelemetryKind Kind, double? Value);
public sealed record TelemetryFrame(long Sequence, DateTimeOffset When, IReadOnlyList<TelemetryReading> Readings);

public enum FanStatus { Firmware, Following, Manual, Override, Boost, Critical, Calibrating, SensorMissing, Stalled, ControlFailed }

public sealed record FanReading
{
    public required string Id { get; init; }
    public double? Rpm { get; init; }
    public double? Duty { get; init; }                // commanded duty
    public double? Actual { get; init; }              // observed output, including firmware control
    public double? Target { get; init; }              // before step limiting
    public FanStatus Status { get; init; }
    public bool InHiddenGroup { get; init; }
}

public sealed record CurveReading
{
    public required string Id { get; init; }
    public double? Input { get; init; }
    public double? Output { get; init; }
}

public enum CalibrationPhase { Queued, Preparing, Rising, Falling, Refining, Done, Failed, Cancelled }

public sealed record CalibrationFanProgress
{
    public required string FanId { get; init; }
    public CalibrationPhase Phase { get; init; }
    public double Duty { get; init; }
    public double? Rpm { get; init; }
    public double Percent { get; init; }
    public string? Error { get; init; }
}

public sealed record CalibrationProgress
{
    public bool Running { get; init; }
    public double Percent { get; init; }
    public double? SecondsRemaining { get; init; }
    public IReadOnlyList<CalibrationFanProgress> Fans { get; init; } = [];
}

public sealed record PairingResult(string FanId, string? SpeedSensorId, double Confidence);

public sealed record PairingProgress
{
    public bool Running { get; init; }
    public double Percent { get; init; }
    public string? CurrentFanId { get; init; }
    public IReadOnlyList<PairingResult> Results { get; init; } = [];
}

public enum EventLevel { Info, Warning, Error }
public sealed record EventEntry(DateTimeOffset When, EventLevel Level, string Message, string? TargetId);

public sealed record Snapshot
{
    public long Sequence { get; init; }
    public DateTimeOffset When { get; init; }
    public bool Simulated { get; init; }
    public bool Paused { get; init; }
    public double? BoostSecondsRemaining { get; init; }
    public IReadOnlyList<SensorReading> Sensors { get; init; } = [];
    public IReadOnlyList<FanReading> Fans { get; init; } = [];
    public IReadOnlyList<CurveReading> Curves { get; init; } = [];
    public CalibrationProgress Calibration { get; init; } = new();
    public PairingProgress Pairing { get; init; } = new();
}

public sealed record HistorySeries(string Id, IReadOnlyList<double?> Values);
public sealed record History(DateTimeOffset Start, double IntervalSeconds, IReadOnlyList<HistorySeries> Series);

// BIOS export

public sealed record BiosHeader(string Id, string Name, IReadOnlyList<string> Sources);
public sealed record BiosTarget(string Id, string Board, string BiosVersion, IReadOnlyList<BiosHeader> Headers, bool WriteAvailable, string? WriteUnavailableReason)
{
    public string? BoardVersion { get; init; }

    [JsonIgnore]
    public string DisplayName => $"{Board}, BIOS {BiosVersion}" +
        (BoardVersion is { Length: > 0 } version ? $" (board version {version})" : "");
}
public sealed record BiosAssignment(string HeaderId, string FanId, string Source);
public sealed record BiosFieldChange(int Offset, int Size, string Name, long? OldValue, long NewValue);

public sealed record BiosHeaderPlan
{
    public required string HeaderId { get; init; }
    public string? Refusal { get; init; }
    public IReadOnlyList<CurvePoint> Points { get; init; } = [];
    public double MaxError { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<BiosFieldChange> Changes { get; init; } = [];
}

public sealed record BiosPlan(string TargetId, IReadOnlyList<BiosHeaderPlan> Headers, string? PatchedBase64);
public sealed record ImportReport(IReadOnlyList<string> Imported, IReadOnlyList<string> Skipped);
