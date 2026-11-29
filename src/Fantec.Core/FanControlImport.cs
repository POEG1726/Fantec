using System.Globalization;
using System.Text.Json;
using Fantec.Contracts;

namespace Fantec.Core;

public static class FanControlImport
{
    public static (Document Document, ImportReport Report) Read(string path, Document current, IReadOnlyList<SensorReading> available)
    {
        using var stream = File.OpenRead(path);
        using var json = JsonDocument.Parse(stream);
        var root = Prop(json.RootElement, "Main");
        if (root.ValueKind != JsonValueKind.Object) root = json.RootElement;
        var sourceCurves = Array(root, "FanCurves", "Curves");
        var sourceSensors = Array(root, "CustomSensors");
        var controls = Array(root, "Controls");
        if (sourceCurves.Length == 0 && sourceSensors.Length == 0 && controls.Length == 0)
            throw new FantecException(ErrorCode.Invalid, "No Fan Control curves, sensors or controls were found.");

        var imported = new List<string>();
        var skipped = new List<string>();
        var curveNames = Index(sourceCurves, "curve");
        var sensorNames = Index(sourceSensors, "sensor");
        var curves = current.Curves.ToDictionary(x => x.Id);
        var sensors = current.CustomSensors.ToDictionary(x => x.Id);
        var fans = current.Fans.ToDictionary(x => x.Id);

        string? FindSensor(JsonElement value, SensorKind kind)
        {
            var id = Ref(value);
            var name = String(value, "Name", "NickName");
            if (id is not null && kind == SensorKind.Temperature && sensorNames.TryGetValue(id, out var custom)) return custom;
            if (id is not null && available.Any(x => x.Id == id && x.Kind == kind)) return id;
            var matches = available.Where(x => x.Kind == kind && name is not null
                && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length == 1) return matches[0].Id;
            if (id is not null || name is not null) skipped.Add($"Unmapped {kind} source '{name ?? id}'.");
            return id;
        }

        string? FindFan(JsonElement reference) => MatchFan(Ref(reference), String(reference, "Name", "NickName"))?.Id;

        Fan? MatchFan(string? id, string? name)
        {
            if (id is not null && fans.TryGetValue(id, out var exact)) return exact;
            var matches = fans.Values.Where(x => name is not null && (x.SystemName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                x.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        foreach (var item in sourceSensors)
        {
            var name = String(item, "Name", "NickName", "Identifier") ?? "(unnamed)";
            var key = Ref(item) ?? name;
            if (!sensorNames.TryGetValue(key, out var id)) continue;
            var source = FindSensor(Prop(item, "SelectedSensor", "SelectedTempSource", "Source"), SensorKind.Temperature);
            var type = Type(item, key);
            CustomSensor? result = type switch
            {
                var x when x.Contains("mix") || Present(item, "SelectedSensors") => new MixSensor
                {
                    Id = id, Name = name, Function = Mix(item), AllowMissing = Bool(item, false, "AllowMissing"),
                    SourceIds = Array(item, "SelectedSensors", "Sources").Select(x => FindSensor(x, SensorKind.Temperature))
                        .OfType<string>().ToArray()
                },
                var x when x.Contains("average") || Present(item, "SelectedTime") => new TimeAverageSensor
                {
                    Id = id, Name = name, SourceId = source, Seconds = Math.Clamp(Number(item, 10, "SelectedTime", "Seconds", "Time"), 1, 3600)
                },
                var x when x.Contains("offset") || Present(item, "SelectedOffset") => new OffsetSensor
                {
                    Id = id, Name = name, SourceId = source, Offset = Number(item, 0, "SelectedOffset", "Offset"),
                    OffsetMode = Offset(item)
                },
                var x when x.Contains("file") || Present(item, "FilePath") => new FileSensor
                {
                    Id = id, Name = name, Path = String(item, "FilePath", "Path", "SelectedFile") ?? ""
                },
                _ => null
            };
            if (result is FileSensor file && !string.IsNullOrWhiteSpace(file.Path)
                && (!Path.IsPathFullyQualified(file.Path) || file.Path.StartsWith(@"\\", StringComparison.Ordinal)))
            {
                skipped.Add($"File sensor '{name}' requires a fully qualified local path.");
                continue;
            }
            if (result is null) skipped.Add($"Unsupported custom sensor '{name}'.");
            else { sensors[id] = result; imported.Add($"Custom sensor '{name}'."); }
        }

        foreach (var item in sourceCurves)
        {
            var name = String(item, "Name", "Identifier") ?? "(unnamed)";
            var key = Ref(item) ?? name;
            if (!curveNames.TryGetValue(key, out var id)) continue;
            var source = FindSensor(Prop(item, "SelectedTempSource", "Source"), SensorKind.Temperature);
            var type = Type(item, key);
            var unit = Bool(item, false, "IsRpm", "RpmMode", "UseRpm") || String(item, "Unit")?.Equals("rpm", StringComparison.OrdinalIgnoreCase) == true
                ? CurveUnit.Rpm : CurveUnit.Percent;
            var damping = new Damping
            {
                HysteresisUp = Number(item, 2, "SelectedHysteresisUp", "SelectedHysteresis"),
                HysteresisDown = Number(item, 4, "SelectedHysteresisDown", "SelectedHysteresis"),
                ResponseUp = Number(item, 1, "SelectedResponseTimeUp", "SelectedResponseTime"),
                ResponseDown = Number(item, 5, "SelectedResponseTimeDown", "SelectedResponseTime"),
                IgnoreAtLimits = Bool(item, true, "IgnoreHysteresisAtLimits", "IgnoreHysteresisAtMinMax")
            };
            var idle = Number(item, 45, "IdleTemperature", "SelectedIdleTemperature", "SelectedIdleTemp");
            var load = Number(item, 70, "LoadTemperature", "SelectedLoadTemperature", "SelectedLoadTemp");
            Curve? curve = type switch
            {
                var x when x.Contains("graph") || Present(item, "Points") => new GraphCurve
                {
                    Id = id, Name = name, Unit = unit, SourceId = source, Damping = damping,
                    Points = ReadGraphPoints(item, name, skipped),
                    RangeMin = Number(item, 20, "RangeMin"), RangeMax = Number(item, 100, "RangeMax")
                },
                var x when x.Contains("mix") || Present(item, "SelectedFanCurves", "SelectedCurves") => new MixCurve
                {
                    Id = id, Name = name, Unit = unit, Function = Mix(item),
                    CurveIds = Array(item, "SelectedFanCurves", "SelectedCurves", "Curves")
                        .Select(Ref).OfType<string>().Select(key => curveNames.GetValueOrDefault(key, key)).ToArray()
                },
                var x when x.Contains("trigger") || (!x.Contains("auto") && Present(item, "SelectedIdleSpeed", "IdleValue")) => new TriggerCurve
                {
                    Id = id, Name = name, Unit = unit, SourceId = source, IdleTemperature = idle, LoadTemperature = load,
                    IdleValue = Number(item, 30, "IdleValue", "SelectedIdleSpeed"),
                    LoadValue = Number(item, 70, "LoadValue", "SelectedLoadSpeed"),
                    ResponseUp = damping.ResponseUp, ResponseDown = damping.ResponseDown
                },
                var x when x.Contains("sync") || Present(item, "SelectedControl") => new SyncCurve
                {
                    Id = id, Name = name, Unit = unit, FanId = FindFan(Prop(item, "SelectedControl", "SelectedFan", "FanId")),
                    Offset = Number(item, 0, "SelectedOffset", "Offset"), OffsetMode = Offset(item)
                },
                var x when x.Contains("auto") || Present(item, "SelectedDeadband", "Deadband") => new AutoCurve
                {
                    Id = id, Name = name, Unit = unit, SourceId = source, IdleTemperature = idle, LoadTemperature = load,
                    MinValue = Number(item, 25, "SelectedMinSpeed", "MinValue"), MaxValue = Number(item, 100, "SelectedMaxSpeed", "MaxValue"),
                    Deadband = Number(item, 3, "SelectedDeadband", "Deadband"),
                    Step = Number(item, 2, "SelectedStep", "Step"), ResponseTime = damping.ResponseUp
                },
                var x when x.Contains("linear") || Present(item, "SelectedMinTemp", "MinTemperature") => new LinearCurve
                {
                    Id = id, Name = name, Unit = unit, SourceId = source, Damping = damping,
                    MinTemperature = Number(item, 30, "SelectedMinTemp", "MinTemperature"),
                    MaxTemperature = Number(item, 80, "SelectedMaxTemp", "MaxTemperature"),
                    MinValue = Number(item, 25, "SelectedMinSpeed", "MinValue"), MaxValue = Number(item, 100, "SelectedMaxSpeed", "MaxValue")
                },
                var x when x.Contains("flat") || Present(item, "SelectedSpeed", "Value") => new FlatCurve
                {
                    Id = id, Name = name, Unit = unit, Value = Number(item, 40, "SelectedSpeed", "Value")
                },
                _ => null
            };
            try
            {
                if (curve is null || curve is GraphCurve { Points.Count: 0 }) skipped.Add($"Unsupported curve '{name}'.");
                else
                {
                    DocumentValidation.ValidateCurve(curve);
                    curves[id] = curve;
                    imported.Add($"Curve '{name}'.");
                }
            }
            catch (FantecException ex) { skipped.Add($"Curve '{name}' could not be imported. {ex.Message}"); }
        }

        foreach (var item in controls)
        {
            var nickname = String(item, "NickName")?.Trim();
            var name = string.IsNullOrEmpty(nickname) ? String(item, "Name") : nickname;
            var identifier = Ref(item);
            var existing = MatchFan(identifier, String(item, "Name"));
            if (existing is null)
            {
                skipped.Add($"Unmapped fan control '{name ?? identifier ?? "(unnamed)"}'.");
                continue;
            }
            var selection = Ref(Prop(item, "SelectedFanCurve", "Curve"));
            var curveId = selection is not null && curveNames.TryGetValue(selection, out var mapped) && curves.ContainsKey(mapped)
                ? mapped : null;
            if (selection is not null && curveId is null) skipped.Add($"Missing curve '{selection}' for '{existing.DisplayName}'.");
            var paired = FindSensor(Prop(item, "MatchingFanSensor", "SpeedSensorId"), SensorKind.FanSpeed);
            var manual = Bool(item, false, "ManualControl") ? Math.Clamp(Number(item, 50, "ManualControlValue"), 0, 100) : (double?)null;
            var start = Math.Clamp(Number(item, existing.StartDuty, "SelectedStart"), 0, 100);
            var min = Math.Clamp(Number(item, existing.MinDuty, "SelectedMinimum", "SelectedMin"), 0, 100);
            fans[existing.Id] = existing with
            {
                Name = string.IsNullOrEmpty(nickname) ? existing.Name : DocumentValidation.Nickname(nickname), Enabled = Bool(item, existing.Enabled, "Enable", "Enabled") && (curveId is not null || manual is not null),
                Hidden = Bool(item, existing.Hidden, "IsHidden"), CurveId = curveId, ManualDuty = manual,
                SpeedSensorId = paired is not null && available.Any(x => x.Id == paired && x.Kind == SensorKind.FanSpeed) ? paired : existing.SpeedSensorId,
                Offset = Number(item, existing.Offset, "SelectedOffset"), OffsetMode = Offset(item), MinDuty = min,
                MaxDuty = Math.Clamp(Number(item, existing.MaxDuty, "SelectedMaximum", "SelectedMax"), min, 100),
                StartDuty = start, StopDuty = Math.Clamp(Number(item, existing.StopDuty, "SelectedStop"), 0, start),
                StepUp = Math.Max(0, Number(item, existing.StepUp, "SelectedCommandStepUp")),
                StepDown = Math.Max(0, Number(item, existing.StepDown, "SelectedCommandStepDown"))
            };
            imported.Add($"Fan control '{fans[existing.Id].DisplayName}'.");
        }
        foreach (var prop in root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().ToArray() : [])
            if (prop.Name is not ("FanCurves" or "Curves" or "Controls" or "CustomSensors"))
                skipped.Add($"Fan Control field '{prop.Name}' was not imported.");
        return (current with { Fans = fans.Values.ToArray(), Curves = curves.Values.ToArray(), CustomSensors = sensors.Values.ToArray() },
            new ImportReport(imported, skipped.Distinct().ToArray()));
    }

    private static Dictionary<string, string> Index(JsonElement[] items, string kind)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var reference = Ref(item);
            if (reference is null || result.ContainsKey(reference)) continue;
            var id = $"fancontrol:{kind}:{reference}";
            result.TryAdd(reference, id);
            if (String(item, "Name") is { } name) result.TryAdd(name, id);
        }
        return result;
    }

    private static CurvePoint[] ReadGraphPoints(JsonElement item, string name, List<string> skipped)
    {
        var points = Array(item, "Points");
        var result = points.Select(Point).OfType<CurvePoint>().ToArray();
        if (result.Length != points.Length) skipped.Add($"Unrecognized graph point in curve '{name}'.");
        return result;
    }

    private static CurvePoint? Point(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var parts = item.GetString()!.Split(',');
            if (parts.Length == 2 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var temperature)
                && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var value)) return new(temperature, value);
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            var temperature = Number(item, double.NaN, "Temperature", "X");
            var value = Number(item, double.NaN, "Value", "Y");
            if (double.IsFinite(temperature) && double.IsFinite(value)) return new(temperature, value);
        }
        return null;
    }

    private static string Type(JsonElement item, string key) => (String(item, "$type", "Type") ?? key.Split('/')[0]).ToLowerInvariant();
    private static OffsetMode Offset(JsonElement item) => Bool(item, false, "ProportionalOffset", "IsProportional")
        ? OffsetMode.Proportional : OffsetMode.Absolute;
    private static MixFunction Mix(JsonElement item)
    {
        var function = Prop(item, "SelectedMixFunction", "Function");
        if (function.ValueKind == JsonValueKind.String && Enum.TryParse<MixFunction>(function.GetString(), true, out var parsed)) return parsed;
        // Legacy Fan Control stores Min, Max, Average, Sum and Subtract as ordinal values.
        return function.ValueKind == JsonValueKind.Number && function.TryGetInt32(out var ordinal) ? ordinal switch
        {
            0 => MixFunction.Min, 2 => MixFunction.Average, 3 => MixFunction.Sum, 4 => MixFunction.Subtract, _ => MixFunction.Max
        } : MixFunction.Max;
    }
    private static string? Ref(JsonElement item) => item.ValueKind == JsonValueKind.String ? item.GetString()
        : String(item, "Identifier", "Id", "Name");

    private static JsonElement Prop(JsonElement item, params string[] names)
    {
        if (item.ValueKind != JsonValueKind.Object) return default;
        foreach (var name in names)
            foreach (var property in item.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }

    private static bool Present(JsonElement item, params string[] names) => Prop(item, names).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    private static JsonElement[] Array(JsonElement item, params string[] names) =>
        Prop(item, names) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
    private static string? String(JsonElement item, params string[] names) =>
        Prop(item, names) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static bool Bool(JsonElement item, bool fallback, params string[] names) => Prop(item, names).ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback
    };
    private static double Number(JsonElement item, double fallback, params string[] names) =>
        Prop(item, names) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) && double.IsFinite(value)
            ? value : fallback;
}
