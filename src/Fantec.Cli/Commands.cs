using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Fantec.Contracts;

namespace Fantec.Cli;

internal enum ParameterKind
{
    Text, Integer, Number, Boolean, StringList, JsonObject, JsonArray, Path, Binary
}

internal sealed record Parameter(string Name, ParameterKind Kind, string Description, bool Optional = false,
    JsonTypeInfo? Model = null)
{
    public string CliLabel
    {
        get
        {
            var value = Kind switch
            {
                ParameterKind.StringList => $"{Name}...",
                ParameterKind.JsonArray or ParameterKind.JsonObject => $"{Name}.json",
                ParameterKind.Binary => "base-image.bin",
                _ => Name
            };
            return Optional ? $"[{value}]" : $"<{value}>";
        }
    }
}

internal sealed record Command(
    string Name,
    string Method,
    string Description,
    bool Mutates,
    Parameter[] Parameters,
    Func<IFantecClient, Arguments, CancellationToken, Task<JsonElement>> Run,
    bool ExposeInMcp = true)
{
    public string Usage => string.Join(' ', new[] { Name }.Concat(Parameters.Select(p => p.CliLabel)));

    public JsonElement InputSchema()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("type", "object");
        writer.WriteBoolean("additionalProperties", false);
        writer.WriteStartObject("properties");
        foreach (var parameter in Parameters)
        {
            if (parameter.Model?.GetJsonSchemaAsNode(new JsonSchemaExporterOptions
            {
                TransformSchemaNode = (_, node) =>
                {
                    if (node is JsonObject model && model["$ref"]?.GetValue<string>() is { } reference && reference.StartsWith('#'))
                        model["$ref"] = $"#/properties/{parameter.Name}{reference[1..]}";
                    return node;
                }
            }) is JsonObject schema)
            {
                schema["description"] = parameter.Description;
                writer.WritePropertyName(parameter.Name);
                schema.WriteTo(writer);
                continue;
            }
            writer.WriteStartObject(parameter.Name);
            writer.WriteString("type", parameter.Kind switch
            {
                ParameterKind.Integer => "integer",
                ParameterKind.Number => "number",
                ParameterKind.Boolean => "boolean",
                ParameterKind.StringList or ParameterKind.JsonArray => "array",
                ParameterKind.JsonObject => "object",
                _ => "string"
            });
            writer.WriteString("description", parameter.Description);
            if (parameter.Kind is ParameterKind.StringList or ParameterKind.JsonArray)
            {
                writer.WriteStartObject("items");
                writer.WriteString("type", parameter.Kind == ParameterKind.StringList ? "string" : "object");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteStartArray("required");
        foreach (var parameter in Parameters.Where(p => !p.Optional))
            writer.WriteStringValue(parameter.Name);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

internal sealed class Arguments(IDictionary<string, JsonElement> values)
{
    public T Get<T>(string name)
    {
        if (!values.TryGetValue(name, out var value))
            throw new FantecException(ErrorCode.Invalid, $"Missing {name}.");
        return value.Deserialize(FantecJsonContext.Type<T>())
            ?? throw new FantecException(ErrorCode.Invalid, $"{name} cannot be null.");
    }

    public T Get<T>(string name, T fallback) => values.ContainsKey(name) ? Get<T>(name) : fallback;

    public static async Task<Arguments> FromCommandLineAsync(Command command, IReadOnlyList<string> words, CancellationToken ct)
    {
        Dictionary<string, JsonElement> values = [];
        var index = 0;
        foreach (var parameter in command.Parameters)
        {
            if (index >= words.Count && parameter.Optional) continue;
            if (index >= words.Count) throw new FantecException(ErrorCode.Invalid, $"Usage: fantec {command.Usage}");
            var word = words[index++];
            values[parameter.Name] = parameter.Kind switch
            {
                ParameterKind.Integer when int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                    => FantecJsonContext.Element(number),
                ParameterKind.Number when double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && double.IsFinite(number) => FantecJsonContext.Element(number),
                ParameterKind.Boolean when bool.TryParse(word, out var flag) => FantecJsonContext.Element(flag),
                ParameterKind.StringList => FantecJsonContext.Element<IReadOnlyList<string>>(words.Skip(index - 1).ToArray()),
                ParameterKind.Path => FantecJsonContext.Element(Path.GetFullPath(word)),
                ParameterKind.Text => FantecJsonContext.Element(word),
                ParameterKind.JsonObject or ParameterKind.JsonArray => await ReadJsonAsync(word, ct),
                ParameterKind.Binary => FantecJsonContext.Element(Convert.ToBase64String(await File.ReadAllBytesAsync(word, ct))),
                _ => throw new FantecException(ErrorCode.Invalid, $"Invalid {parameter.Name}: {word}.")
            };
            if (parameter.Kind == ParameterKind.StringList) index = words.Count;
        }
        if (index < words.Count) throw new FantecException(ErrorCode.Invalid, $"Usage: fantec {command.Usage}");
        return new Arguments(values);
    }

    public void Validate(Command command)
    {
        foreach (var name in values.Keys)
            if (command.Parameters.All(p => p.Name != name))
                throw new FantecException(ErrorCode.Invalid, $"Unknown argument {name}.");
        foreach (var parameter in command.Parameters)
        {
            if (!values.TryGetValue(parameter.Name, out var value))
            {
                if (parameter.Optional) continue;
                throw new FantecException(ErrorCode.Invalid, $"Missing {parameter.Name}.");
            }
            var valid = parameter.Kind switch
            {
                ParameterKind.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                ParameterKind.Number => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n),
                ParameterKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                ParameterKind.StringList => value.ValueKind == JsonValueKind.Array
                    && value.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String),
                ParameterKind.JsonArray => value.ValueKind == JsonValueKind.Array
                    && value.EnumerateArray().All(e => e.ValueKind == JsonValueKind.Object),
                ParameterKind.JsonObject => value.ValueKind == JsonValueKind.Object,
                _ => value.ValueKind == JsonValueKind.String
            };
            if (!valid) throw new FantecException(ErrorCode.Invalid, $"Invalid {parameter.Name}.");
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(string path, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        return document.RootElement.Clone();
    }
}

internal static class Commands
{
    private static readonly Parameter Id = new("id", ParameterKind.Text, "Stable object ID.");
    private static readonly Parameter FanIds = new("fanIds", ParameterKind.StringList, "Fan control IDs.");
    private static readonly Parameter Curve = new("curve", ParameterKind.JsonObject, "Curve object with its type discriminator.",
        Model: FantecJsonContext.Type<Curve>());
    private static readonly Parameter SlotIndex = new("index", ParameterKind.Integer, "Profile slot index reported by getDocument.");
    private static readonly Parameter PathParameter = new("path", ParameterKind.Path, "Configuration file path.");
    private static readonly Parameter Duty = new("duty", ParameterKind.Number, "Fan duty in percent (0–100).");
    private static readonly Parameter Seconds = new("seconds", ParameterKind.Number, "Duration in seconds. Zero clears the override.");

    public static IReadOnlyList<Command> All { get; } =
    [
        Read("get-document", "getDocument", "Read the editable document, settings and profile slots.", [],
            (c, _, ct) => c.GetDocumentAsync(ct)),
        Read("get-snapshot", "getSnapshot", "Read current fan, sensor and operation status.", [],
            (c, _, ct) => c.GetSnapshotAsync(ct)),
        Read("get-history", "getHistory", "Read the recent one-second samples.",
            [new("ids", ParameterKind.StringList, "Series IDs. Omit to return all series.", Optional: true)],
            (c, a, ct) => c.GetHistoryAsync(a.Get<IReadOnlyList<string>>("ids", []), ct)),
        Read("get-events", "getEvents", "Read recent event log entries.",
            [new("max", ParameterKind.Integer, "Maximum entries to return.", Optional: true)],
            (c, a, ct) => c.GetEventsAsync(a.Get("max", 100), ct)),
        Read("get-saved-profile", "getSavedProfile", "Read the fans and curves of the active profile as saved, which unsaved changes are measured against.", [],
            (c, _, ct) => c.GetSavedProfileAsync(ct)),
        Write("upsert-fan", "upsertFan", "Update a fan by replacing its document entry.",
            [new("fan", ParameterKind.JsonObject, "Complete fan object, including id and name.", Model: FantecJsonContext.Type<Fan>())],
            (c, a, ct) => c.UpsertFanAsync(a.Get<Fan>("fan"), ct)),
        Write("upsert-curve", "upsertCurve", "Create or replace a curve.", [Curve],
            (c, a, ct) => c.UpsertCurveAsync(a.Get<Curve>("curve"), ct)),
        Write("delete-curve", "deleteCurve", "Delete a curve.", [Id],
            (c, a, ct) => c.DeleteCurveAsync(a.Get<string>("id"), ct)),
        Write("upsert-custom-sensor", "upsertCustomSensor", "Create or replace a custom sensor.",
            [new("sensor", ParameterKind.JsonObject, "Custom sensor with its type discriminator.",
                Model: FantecJsonContext.Type<CustomSensor>())],
            (c, a, ct) => c.UpsertCustomSensorAsync(a.Get<CustomSensor>("sensor"), ct)),
        Write("delete-custom-sensor", "deleteCustomSensor", "Delete a custom sensor.", [Id],
            (c, a, ct) => c.DeleteCustomSensorAsync(a.Get<string>("id"), ct)),
        Write("update-settings", "updateSettings", "Replace application settings.",
            [new("settings", ParameterKind.JsonObject, "Complete Settings object from getDocument.")],
            (c, a, ct) => c.UpdateSettingsAsync(a.Get<Settings>("settings"), ct), exposeInMcp: false),
        Read("evaluate-curve", "evaluateCurve", "Evaluate a curve at a temperature in Celsius.",
            [Curve, new("temperature", ParameterKind.Number, "Input temperature in Celsius.")],
            (c, a, ct) => c.EvaluateCurveAsync(a.Get<Curve>("curve"), a.Get<double>("temperature"), ct)),
        Write("undo", "undo", "Undo a document edit.", [], (c, _, ct) => c.UndoAsync(ct)),
        Write("redo", "redo", "Redo a document edit.", [], (c, _, ct) => c.RedoAsync(ct)),
        Write("discard-draft", "discardDraft", "Discard the draft and restore the saved profile.", [],
            (c, _, ct) => c.DiscardDraftAsync(ct)),
        Write("restore-last-unsaved", "restoreLastUnsaved", "Restore the retained unsaved profile.", [],
            (c, _, ct) => c.RestoreLastUnsavedAsync(ct)),
        Write("dismiss-draft-notice", "dismissDraftNotice", "Dismiss the restored draft notice.", [],
            (c, _, ct) => c.DismissDraftNoticeAsync(ct)),
        Write("save-slot", "saveSlot", "Save the current profile to a slot.",
            [SlotIndex, new("overwrite", ParameterKind.Boolean, "Confirm replacing a populated slot.", Optional: true)],
            SaveSlotAsync),
        Write("load-slot", "loadSlot", "Load a profile slot and suspend automatic profile rules.", [SlotIndex],
            (c, a, ct) => c.LoadSlotAsync(a.Get<int>("index"), ct)),
        Write("rename-slot", "renameSlot", "Rename a profile slot.",
            [SlotIndex, new("name", ParameterKind.Text, "Display name.")],
            (c, a, ct) => c.RenameSlotAsync(a.Get<int>("index"), a.Get<string>("name"), ct)),
        Write("clear-slot", "clearSlot", "Empty a profile slot.", [SlotIndex],
            (c, a, ct) => c.ClearSlotAsync(a.Get<int>("index"), ct)),
        Write("add-slot", "addSlot", "Add an empty profile slot.", [], (c, _, ct) => c.AddSlotAsync(ct)),
        Action("export-file", "exportFile", "Export the current configuration to a file.", [PathParameter],
            (c, a, ct) => c.ExportFileAsync(a.Get<string>("path"), ct), exposeInMcp: false),
        Write("import-file", "importFile", "Load a Fantec configuration file.", [PathParameter],
            (c, a, ct) => c.ImportFileAsync(a.Get<string>("path"), ct), exposeInMcp: false),
        Write("import-fan-control", "importFanControl", "Import a Fan Control configuration and report skipped entries.",
            [PathParameter], (c, a, ct) => c.ImportFanControlAsync(a.Get<string>("path"), ct), exposeInMcp: false),
        Action("set-paused", "setPaused", "Pause or resume software control.",
            [new("paused", ParameterKind.Boolean, "True returns fan control to firmware until resumed.")],
            (c, a, ct) => c.SetPausedAsync(a.Get<bool>("paused"), ct)),
        Action("boost", "boost", "Temporarily apply a duty to all controlled fans.", [Duty, Seconds],
            (c, a, ct) => c.BoostAsync(a.Get<double>("duty"), a.Get<double>("seconds"), ct)),
        Action("override-fan", "overrideFan", "Temporarily override a controlled fan.",
            [new("fanId", ParameterKind.Text, "Fan control ID."), Duty, Seconds],
            (c, a, ct) => c.OverrideFanAsync(a.Get<string>("fanId"), a.Get<double>("duty"), a.Get<double>("seconds"), ct)),
        Action("refresh-sensors", "refreshSensors", "Refresh the sensor list.", [], (c, _, ct) => c.RefreshSensorsAsync(ct)),
        Action("start-calibration", "startCalibration", "Start calibration of paired fans.", [FanIds],
            (c, a, ct) => c.StartCalibrationAsync(a.Get<IReadOnlyList<string>>("fanIds"), ct)),
        Action("cancel-calibration", "cancelCalibration", "Cancel calibration and restore fan outputs.", [],
            (c, _, ct) => c.CancelCalibrationAsync(ct)),
        Action("start-pairing", "startPairing", "Start automatic fan-to-tachometer pairing.", [FanIds],
            (c, a, ct) => c.StartPairingAsync(a.Get<IReadOnlyList<string>>("fanIds"), ct)),
        Action("cancel-pairing", "cancelPairing", "Cancel pairing and restore fan outputs.", [],
            (c, _, ct) => c.CancelPairingAsync(ct)),
        Read("get-bios-targets", "getBiosTargets", "List BIOS export targets and their supported headers.", [],
            (c, _, ct) => c.GetBiosTargetsAsync(ct)),
        Read("plan-bios-export", "planBiosExport", "Fit BIOS curves and optionally patch a supplied HwmSetupData image.",
            [new("targetId", ParameterKind.Text, "BIOS target ID from getBiosTargets."),
                new("assignments", ParameterKind.JsonArray,
                    "Assignments with headerId, fanId and source. Omit to map the board's fans to their headers and take each source from the fan's curve.",
                    Optional: true, Model: FantecJsonContext.Type<IReadOnlyList<BiosAssignment>>()),
                new("baseImageBase64", ParameterKind.Binary, "Optional base64 variable contents.", Optional: true)],
            (c, a, ct) => c.PlanBiosExportAsync(a.Get<string>("targetId"), a.Get<IReadOnlyList<BiosAssignment>?>("assignments", null),
                a.Get<string?>("baseImageBase64", null), ct)),
        Action("shutdown", "shutdown", "Restore fan outputs and stop the running service.", [],
            (c, _, ct) => c.ShutdownAsync(ct), exposeInMcp: false)
    ];

    private static async Task<Document> SaveSlotAsync(IFantecClient client, Arguments args, CancellationToken ct)
    {
        var index = args.Get<int>("index");
        if (!args.Get("overwrite", false))
        {
            var document = await client.GetDocumentAsync(ct);
            if (document.Slots.Any(slot => slot.Index == index && slot.HasData))
                throw new FantecException(ErrorCode.Conflict, "The slot already contains a profile. Confirm overwrite to replace it.");
        }
        return await client.SaveSlotAsync(index, ct);
    }

    private static Command Read<T>(string name, string method, string description, Parameter[] args,
        Func<IFantecClient, Arguments, CancellationToken, Task<T>> run) =>
        new(name, method, description, false, args, async (c, a, ct) => FantecJsonContext.Element(await run(c, a, ct)));

    private static Command Write<T>(string name, string method, string description, Parameter[] args,
        Func<IFantecClient, Arguments, CancellationToken, Task<T>> run, bool exposeInMcp = true) =>
        new(name, method, description, true, args, async (c, a, ct) => FantecJsonContext.Element(await run(c, a, ct)), exposeInMcp);

    private static Command Action(string name, string method, string description, Parameter[] args,
        Func<IFantecClient, Arguments, CancellationToken, Task> run, bool exposeInMcp = true) =>
        new(name, method, description, true, args, async (c, a, ct) =>
        {
            await run(c, a, ct);
            return FantecJsonContext.Element(true);
        }, exposeInMcp);
}
