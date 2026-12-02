using System.Text.Json.Serialization;

namespace Fantec.Contracts;

// Editable document. One instance is "live"; profile slots store ProfileData copies.
// Ids are stable opaque strings. Percentages are 0-100, temperatures are always °C, times are seconds.
// Properties with a default use set, not init: the JSON source generator gives a missing init property zero,
// so a file written before a field existed would lose its default.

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
    public CurveUnit Unit { get; set; } = CurveUnit.Percent;
}

public sealed record Damping
{
    public double HysteresisUp { get; set; } = 2;
    public double HysteresisDown { get; set; } = 4;
    public double ResponseUp { get; set; } = 1;
    public double ResponseDown { get; set; } = 5;
    public bool IgnoreAtLimits { get; set; } = true;
}

public sealed record LinearCurve : Curve
{
    public string? SourceId { get; init; }
    public double MinTemperature { get; set; } = 30;
    public double MaxTemperature { get; set; } = 80;
    public double MinValue { get; set; } = 25;
    public double MaxValue { get; set; } = 100;
    public Damping Damping { get; set; } = new();
}

public sealed record GraphCurve : Curve
{
    public string? SourceId { get; init; }
    public IReadOnlyList<CurvePoint> Points { get; set; } = [];
    public double RangeMin { get; set; } = 20;
    public double RangeMax { get; set; } = 100;
    public Damping Damping { get; set; } = new();
}

public sealed record MixCurve : Curve
{
    public MixFunction Function { get; set; } = MixFunction.Max;
    public IReadOnlyList<string> CurveIds { get; set; } = [];
}

public sealed record TriggerCurve : Curve
{
    public string? SourceId { get; init; }
    public double IdleTemperature { get; set; } = 45;
    public double LoadTemperature { get; set; } = 65;
    public double IdleValue { get; set; } = 30;
    public double LoadValue { get; set; } = 70;
    public double ResponseUp { get; set; } = 1;
    public double ResponseDown { get; set; } = 5;
}

public sealed record FlatCurve : Curve
{
    public double Value { get; set; } = 40;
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
    public double IdleTemperature { get; set; } = 45;
    public double LoadTemperature { get; set; } = 70;
    public double MinValue { get; set; } = 25;
    public double MaxValue { get; set; } = 100;
    public double Step { get; set; } = 2;
    public double Deadband { get; set; } = 3;
    public double ResponseTime { get; set; } = 3;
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
    public MixFunction Function { get; set; } = MixFunction.Max;
    public IReadOnlyList<string> SourceIds { get; set; } = [];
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
    public double Seconds { get; set; } = 10;
}

public sealed record FileSensor : CustomSensor
{
    public string Path { get; set; } = "";
}

public sealed record AvoidRegion(double From, double To);
public sealed record CalibrationPoint(double Duty, double Rpm);

public sealed record Calibration
{
    public double StartDuty { get; init; }
    public double StopDuty { get; init; }
    public double MinRpm { get; init; }
    public double MaxRpm { get; init; }
    public IReadOnlyList<CalibrationPoint> Rising { get; set; } = [];
    public IReadOnlyList<CalibrationPoint> Falling { get; set; } = [];
    public DateTimeOffset When { get; init; }
}

public sealed record Fan
{
    public required string Id { get; init; }          // hardware control id
    public required string Name { get; init; }        // nickname; empty = use SystemName
    public string SystemName { get; set; } = "";     // reported by the hardware, kept up to date by the service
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
    public double StepUp { get; set; } = 8;          // %/s
    public double StepDown { get; set; } = 8;
    public double StartDuty { get; init; }
    public double StopDuty { get; init; }
    public double MinDuty { get; init; }
    public double MaxDuty { get; set; } = 100;
    public IReadOnlyList<AvoidRegion> AvoidRegions { get; set; } = [];
    public Calibration? Calibration { get; init; }
}

// What a profile slot stores.
public sealed record ProfileData
{
    public IReadOnlyList<Fan> Fans { get; set; } = [];
    public IReadOnlyList<Curve> Curves { get; set; } = [];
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
    public bool Enabled { get; set; } = true;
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
    public string AccentColor { get; set; } = "#0B7A75";
    public TemperatureUnit TemperatureUnit { get; init; }
    public bool Animations { get; set; } = true;                 // the window's own fades; independent of the Windows setting
    public int AnimationMilliseconds { get; set; } = 250;        // fading in; fading out takes 60 % of it
    public bool HideUnpaired { get; set; } = true;
    public bool StartWithWindows { get; init; }
    public bool StartMinimized { get; set; } = true;
    public int StartupDelaySeconds { get; init; }
    public bool RestoreDraftOnStart { get; set; } = true;
    public double PumpMinimumDuty { get; set; } = 60;
    public IReadOnlyList<string> DisabledSources { get; set; } = [];
    public bool ExcludeUsbStorage { get; set; } = true;
    public int StorageIntervalSeconds { get; set; } = 10;
    public int UpdateIntervalMilliseconds { get; set; } = 1000;   // how often fans are controlled and readings published
    public IReadOnlyList<string> PinnedSensors { get; set; } = [];
    public IReadOnlyList<SensorPreference> SensorPreferences { get; set; } = [];
    public IReadOnlyList<CriticalRule> CriticalRules { get; set; } = [];
    public IReadOnlyList<ProfileRule> ProfileRules { get; set; } = [];
    public IReadOnlyList<TrayIconSetting> TrayIcons { get; set; } = [];
    public bool VerboseLog { get; init; }              // the service pushes trace lines and the window writes logs\verbose.log
}

// Full editable state as clients see it.
public sealed record Document
{
    public long Revision { get; init; }
    public IReadOnlyList<Fan> Fans { get; set; } = [];
    public IReadOnlyList<Curve> Curves { get; set; } = [];
    public IReadOnlyList<CustomSensor> CustomSensors { get; set; } = [];
    public Settings Settings { get; set; } = new();
    public IReadOnlyList<ProfileSlot> Slots { get; set; } = [];
    public int? ActiveSlot { get; init; }
    public bool HasUnsavedChanges { get; init; }      // differs from the active slot or was never saved
    public DateTimeOffset? LastUnsavedAt { get; init; }   // a kept unsaved state exists (shown as the "Last unsaved" profile)
    public bool RestoredDraft { get; init; }          // true until saved, discarded or dismissed
    public bool CanUndo { get; init; }
    public bool CanRedo { get; init; }
}
