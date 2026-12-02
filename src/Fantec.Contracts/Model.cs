using System.Text.Json.Serialization;

namespace Fantec.Contracts;

// Editable document. One instance is "live"; profile slots store ProfileData copies.
// Ids are stable opaque strings. Percentages are 0-100, temperatures are always °C, times are seconds.

public enum SensorKind { Temperature, FanSpeed }
public enum MixFunction { Max, Min, Average, Sum, Subtract }
public enum CurveUnit { Percent, Rpm }
public enum OffsetMode { Absolute, Proportional }
public enum FanRole { Case, CpuCooler, Pump, Gpu }
public enum ThemeMode { System, Light, Dark }
public enum TemperatureUnit { Celsius, Fahrenheit }

public sealed record CurvePoint(double Temperature, double Value);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(LinearCurve), "linear")]
[JsonDerivedType(typeof(GraphCurve), "graph")]
[JsonDerivedType(typeof(MixCurve), "mix")]
[JsonDerivedType(typeof(TriggerCurve), "trigger")]
[JsonDerivedType(typeof(FlatCurve), "flat")]
[JsonDerivedType(typeof(SyncCurve), "sync")]
[JsonDerivedType(typeof(AutoCurve), "auto")]
public abstract record Curve
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public CurveUnit Unit { get; init; } = CurveUnit.Percent;
}

public sealed record Damping
{
    public double HysteresisUp { get; init; } = 2;
    public double HysteresisDown { get; init; } = 4;
    public double ResponseUp { get; init; } = 1;
    public double ResponseDown { get; init; } = 5;
    public bool IgnoreAtLimits { get; init; } = true;
}

public sealed record LinearCurve : Curve
{
    public string? SourceId { get; init; }
    public double MinTemperature { get; init; } = 30;
    public double MaxTemperature { get; init; } = 80;
    public double MinValue { get; init; } = 25;
    public double MaxValue { get; init; } = 100;
    public Damping Damping { get; init; } = new();
}

public sealed record GraphCurve : Curve
{
    public string? SourceId { get; init; }
    public IReadOnlyList<CurvePoint> Points { get; init; } = [];
    public double RangeMin { get; init; } = 20;
    public double RangeMax { get; init; } = 100;
    public Damping Damping { get; init; } = new();
}

public sealed record MixCurve : Curve
{
    public MixFunction Function { get; init; } = MixFunction.Max;
    public IReadOnlyList<string> CurveIds { get; init; } = [];
}

public sealed record TriggerCurve : Curve
{
    public string? SourceId { get; init; }
    public double IdleTemperature { get; init; } = 45;
    public double LoadTemperature { get; init; } = 65;
    public double IdleValue { get; init; } = 30;
    public double LoadValue { get; init; } = 70;
    public double ResponseUp { get; init; } = 1;
    public double ResponseDown { get; init; } = 5;
}

public sealed record FlatCurve : Curve
{
    public double Value { get; init; } = 40;
}

public sealed record SyncCurve : Curve
{
    public string? FanId { get; init; }
    public double Offset { get; init; }
    public OffsetMode OffsetMode { get; init; }
}

public sealed record AutoCurve : Curve
{
    public string? SourceId { get; init; }
    public double IdleTemperature { get; init; } = 45;
    public double LoadTemperature { get; init; } = 70;
    public double MinValue { get; init; } = 25;
    public double MaxValue { get; init; } = 100;
    public double Step { get; init; } = 2;
    public double Deadband { get; init; } = 3;
    public double ResponseTime { get; init; } = 3;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(MixSensor), "mix")]
[JsonDerivedType(typeof(OffsetSensor), "offset")]
[JsonDerivedType(typeof(TimeAverageSensor), "timeAverage")]
[JsonDerivedType(typeof(FileSensor), "file")]
public abstract record CustomSensor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
}

public sealed record MixSensor : CustomSensor
{
    public MixFunction Function { get; init; } = MixFunction.Max;
    public IReadOnlyList<string> SourceIds { get; init; } = [];
    public bool AllowMissing { get; init; }
}

public sealed record OffsetSensor : CustomSensor
{
    public string? SourceId { get; init; }
    public double Offset { get; init; }
    public OffsetMode OffsetMode { get; init; }
}

public sealed record TimeAverageSensor : CustomSensor
{
    public string? SourceId { get; init; }
    public double Seconds { get; init; } = 10;
}

public sealed record FileSensor : CustomSensor
{
    public string Path { get; init; } = "";
}

public sealed record AvoidRegion(double From, double To);
public sealed record CalibrationPoint(double Duty, double Rpm);

public sealed record Calibration
{
    public double StartDuty { get; init; }
    public double StopDuty { get; init; }
    public double MinRpm { get; init; }
    public double MaxRpm { get; init; }
    public IReadOnlyList<CalibrationPoint> Rising { get; init; } = [];
    public IReadOnlyList<CalibrationPoint> Falling { get; init; } = [];
    public DateTimeOffset When { get; init; }
}

public sealed record Fan
{
    public required string Id { get; init; }          // hardware control id
    public required string Name { get; init; }        // nickname; empty = use SystemName
    public string SystemName { get; init; } = "";     // reported by the hardware, kept up to date by the service
    [JsonIgnore] public string DisplayName => Name.Length > 0 ? Name : SystemName.Length > 0 ? SystemName : Id;
    public FanRole Role { get; init; }
    public bool Enabled { get; init; }                // false = firmware control
    public bool Hidden { get; init; }                 // hidden by the user
    public int Order { get; init; }
    public string? SpeedSensorId { get; init; }       // paired RPM sensor
    public string? CurveId { get; init; }
    public double? ManualDuty { get; init; }          // non-null overrides the curve
    public double Offset { get; init; }
    public OffsetMode OffsetMode { get; init; }
    public double StepUp { get; init; } = 8;          // %/s
    public double StepDown { get; init; } = 4;
    public double StartDuty { get; init; }
    public double StopDuty { get; init; }
    public double MinDuty { get; init; }
    public double MaxDuty { get; init; } = 100;
    public IReadOnlyList<AvoidRegion> AvoidRegions { get; init; } = [];
    public Calibration? Calibration { get; init; }
}

// What a profile slot stores.
public sealed record ProfileData
{
    public IReadOnlyList<Fan> Fans { get; init; } = [];
    public IReadOnlyList<Curve> Curves { get; init; } = [];
}

public sealed record ProfileSlot
{
    public required int Index { get; init; }
    public required string Name { get; init; }
    public bool HasData { get; init; }
    public DateTimeOffset? SavedAt { get; init; }
}

public sealed record SensorPreference(string Id, string? Nickname, bool Hidden);
public sealed record CriticalRule(string SensorId, double Temperature, bool Enabled);

public sealed record ProfileRule
{
    public required string Id { get; init; }
    public bool Enabled { get; init; } = true;
    public int Priority { get; init; }
    public int SlotIndex { get; init; }
    public string? ProcessName { get; init; }         // e.g. "game.exe"
    public TimeOnly? From { get; init; }
    public TimeOnly? To { get; init; }
}

public sealed record TrayIconSetting(string Id, string TargetId, string Color);

public sealed record Settings
{
    public bool SetupCompleted { get; init; }          // false = show assisted setup on first launch
    public ThemeMode Theme { get; init; }
    public string AccentColor { get; init; } = "#0B7A75";
    public TemperatureUnit TemperatureUnit { get; init; }
    public bool HideUnpaired { get; init; } = true;
    public bool StartWithWindows { get; init; } = true;
    public bool StartMinimized { get; init; } = true;
    public int StartupDelaySeconds { get; init; }
    public bool McpEnabled { get; init; }
    public bool McpAllowWrites { get; init; }
    public bool RestoreDraftOnStart { get; init; } = true;
    public double PumpMinimumDuty { get; init; } = 60;
    public double CalibrationTemperatureLimit { get; init; } = 85;
    public IReadOnlyList<string> DisabledSources { get; init; } = [];
    public bool ExcludeUsbStorage { get; init; } = true;
    public int StorageIntervalSeconds { get; init; } = 10;
    public int UpdateIntervalMilliseconds { get; init; } = 1000;   // how often fans are controlled and readings published
    public IReadOnlyList<string> PinnedSensors { get; init; } = [];
    public IReadOnlyList<SensorPreference> SensorPreferences { get; init; } = [];
    public IReadOnlyList<CriticalRule> CriticalRules { get; init; } = [];
    public IReadOnlyList<ProfileRule> ProfileRules { get; init; } = [];
    public IReadOnlyList<TrayIconSetting> TrayIcons { get; init; } = [];
}

// Full editable state as clients see it.
public sealed record Document
{
    public long Revision { get; init; }
    public IReadOnlyList<Fan> Fans { get; init; } = [];
    public IReadOnlyList<Curve> Curves { get; init; } = [];
    public IReadOnlyList<CustomSensor> CustomSensors { get; init; } = [];
    public Settings Settings { get; init; } = new();
    public IReadOnlyList<ProfileSlot> Slots { get; init; } = [];
    public int? ActiveSlot { get; init; }
    public bool HasUnsavedChanges { get; init; }      // differs from the active slot or was never saved
    public DateTimeOffset? LastUnsavedAt { get; init; }   // a kept unsaved state exists (shown as the "Last unsaved" profile)
    public bool RestoredDraft { get; init; }          // true until saved, discarded or dismissed
    public bool CanUndo { get; init; }
    public bool CanRedo { get; init; }
}
