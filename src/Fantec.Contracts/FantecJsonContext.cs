using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Fantec.Contracts;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PipeRequest))]
[JsonSerializable(typeof(PipeArguments))]
[JsonSerializable(typeof(PipeMessage))]
[JsonSerializable(typeof(Document))]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(History))]
[JsonSerializable(typeof(EventEntry))]
[JsonSerializable(typeof(EventEntry[]))]
[JsonSerializable(typeof(IReadOnlyList<EventEntry>))]
[JsonSerializable(typeof(ProfileData))]
[JsonSerializable(typeof(ImportReport))]
[JsonSerializable(typeof(BiosPlan))]
[JsonSerializable(typeof(IReadOnlyList<BiosTarget>))]
[JsonSerializable(typeof(double?))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonElement))]
public partial class FantecJsonContext : JsonSerializerContext
{
    public static JsonTypeInfo<T> Type<T>() =>
        Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
        ?? throw new InvalidOperationException($"No JSON metadata for {typeof(T)}.");

    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Type<T>());
}

public sealed record PipeRequest(long Id, string Method, JsonElement? Params = null);
public sealed record PipeMessage(long? Id = null, JsonElement? Result = null, PipeError? Error = null,
    string? Event = null, JsonElement? Data = null);
public sealed record PipeError(ErrorCode Code, string Message);

public sealed record PipeArguments
{
    public ClientKind? Kind { get; init; }
    public IReadOnlyList<string>? Ids { get; init; }
    public int? Max { get; init; }
    public Fan? Fan { get; init; }
    public Curve? Curve { get; init; }
    public CustomSensor? Sensor { get; init; }
    public string? Id { get; init; }
    public Settings? Settings { get; init; }
    public double? Temperature { get; init; }
    public int? Index { get; init; }
    public string? Name { get; init; }
    public string? Path { get; init; }
    public bool? Paused { get; init; }
    public bool? Hidden { get; init; }
    public double? Duty { get; init; }
    public double? Seconds { get; init; }
    public string? FanId { get; init; }
    public IReadOnlyList<string>? FanIds { get; init; }
    public string? TargetId { get; init; }
    public IReadOnlyList<BiosAssignment>? Assignments { get; init; }
    public string? BaseImageBase64 { get; init; }
}
