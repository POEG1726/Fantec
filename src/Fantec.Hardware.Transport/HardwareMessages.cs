using System.Text.Json.Serialization;
using Fantec.Contracts;
using Fantec.Core;

namespace Fantec.Hardware.Transport;

public sealed record HardwareRequest(string Operation, string? FanId = null, double? Duty = null,
    HardwareStorageSettings? Storage = null, string[]? RestoreIds = null);

public sealed record HardwareStorageSettings(bool Enabled, bool ExcludeUsb, int IntervalSeconds);

public sealed record HardwareReply(
    BackendFan[]? Fans = null,
    SensorReading[]? Sensors = null,
    Dictionary<string, double?>? Duties = null,
    Dictionary<string, double>? EffectiveDuties = null,
    string? Error = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HardwareRequest))]
[JsonSerializable(typeof(HardwareReply))]
public partial class HardwareJson : JsonSerializerContext;
