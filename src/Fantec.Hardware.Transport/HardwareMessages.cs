using System.Text.Json.Serialization;
using Fantec.Contracts;
using Fantec.Core;

namespace Fantec.Hardware.Transport;

public sealed record HardwareRequest(string Operation, string? FanId = null, double? Duty = null,
    HardwarePollSettings? Polling = null, bool Force = false, bool ForSnapshot = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IncludeTelemetry = false);

public sealed record HardwarePollSettings(string[] DisabledGroups, string[]? FastSensorIds,
    bool ExcludeUsbStorage, int StorageIntervalSeconds, int IdleIntervalSeconds = 10);

public sealed record HardwareReply(
    BackendFan[]? Fans = null,
    SensorReading[]? Sensors = null,
    Dictionary<string, double?>? Duties = null,
    Dictionary<string, double>? EffectiveDuties = null,
    string? Error = null,
    double? OldestNonStorageAgeSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TelemetryReading[]? Telemetry = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HardwareRequest))]
[JsonSerializable(typeof(HardwareReply))]
public partial class HardwareJson : JsonSerializerContext;
