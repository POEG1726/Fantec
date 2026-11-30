using System.Globalization;
using System.Text;
using System.Text.Json;
using Fantec.Contracts;

namespace Fantec.Cli;

internal static class HumanOutput
{
    public static string Format(JsonElement result, Command command, IReadOnlyList<Fan> fans) => command.Method switch
    {
        "getSnapshot" => SnapshotText(Read<Snapshot>(result), fans),
        "getTelemetry" => TelemetryText(Read<TelemetryFrame>(result)),
        "getHistory" => HistoryText(Read<History>(result)),
        "getEvents" => EventText(Read<IReadOnlyList<EventEntry>>(result)),
        "evaluateCurve" => result.ValueKind == JsonValueKind.Null ? "Curve output unavailable." : $"Curve output {result.GetDouble():0.###}",
        "importFanControl" => ImportText(Read<ImportReport>(result)),
        "getBiosTargets" => TargetText(Read<IReadOnlyList<BiosTarget>>(result)),
        "planBiosExport" => PlanText(Read<BiosPlan>(result)),
        _ when result.ValueKind == JsonValueKind.Object => DocumentText(Read<Document>(result)),
        _ => "OK."
    };

    private static T Read<T>(JsonElement result) =>
        result.Deserialize(FantecJsonContext.Type<T>()) ?? throw new JsonException("Service returned an empty result.");

    private static string SnapshotText(Snapshot snapshot, IReadOnlyList<Fan> fans)
    {
        var names = fans.ToDictionary(fan => fan.Id, fan => fan.DisplayName);
        string Label(string id) => names.TryGetValue(id, out var name) && name != id ? $"{name} ({id})" : id;

        StringBuilder text = new();
        text.AppendLine($"{(snapshot.Simulated ? "Simulator" : "Hardware")}  {(snapshot.Paused ? "Paused" : "Running")}  {snapshot.When:u}");
        if (snapshot.BoostSecondsRemaining is { } boost)
            text.AppendLine($"Boost remaining {boost:0.#} s");
        if (snapshot.Fans.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"{"Fan (ID)",-30} {"RPM",8} {"Applied",8} {"Actual",8} {"Target",8}  Status");
            foreach (var fan in snapshot.Fans)
                text.AppendLine($"{Label(fan.Id),-30} {Value(fan.Rpm),8} {Value(fan.Duty, "%"),8} "
                    + $"{Value(fan.Actual, "%"),8} {Value(fan.Target, "%"),8}  {fan.Status}");
        }
        foreach (var group in snapshot.Sensors.GroupBy(sensor => sensor.Group))
        {
            text.AppendLine();
            text.AppendLine(group.Key);
            foreach (var sensor in group)
                text.AppendLine($"  {sensor.Name,-24} {Value(sensor.Value, sensor.Kind == SensorKind.Temperature ? " °C" : " RPM"),12}  {sensor.Id}");
        }
        if (snapshot.Curves.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Curves");
            foreach (var curve in snapshot.Curves)
                text.AppendLine($"  {curve.Id,-24} {Value(curve.Input, " °C"),10} → {Value(curve.Output)}");
        }
        if (snapshot.Calibration.Running)
            text.AppendLine($"Calibration {snapshot.Calibration.Percent:0.#}%  {Value(snapshot.Calibration.SecondsRemaining, " s")} remaining");
        foreach (var fan in snapshot.Calibration.Fans)
            text.AppendLine($"  {Label(fan.FanId)}  {fan.Phase}  {fan.Duty:0.#}%  {Value(fan.Rpm, " RPM")}  {fan.Error}");
        if (snapshot.Pairing.Running)
            text.AppendLine($"Pairing {snapshot.Pairing.Percent:0.#}%  {(snapshot.Pairing.CurrentFanId is { } fanId ? Label(fanId) : "")}");
        foreach (var pair in snapshot.Pairing.Results)
            text.AppendLine($"  {Label(pair.FanId)}  {pair.SpeedSensorId ?? "unpaired"}  {pair.Confidence:P0}");
        return text.ToString().TrimEnd();
    }

    private static string TelemetryText(TelemetryFrame frame)
    {
        StringBuilder text = new();
        text.AppendLine($"Telemetry sample {frame.Sequence}  {frame.When:O}");
        if (frame.Readings.Count == 0) text.AppendLine("No telemetry available.");
        foreach (var group in frame.Readings.GroupBy(reading => reading.Group))
        {
            text.AppendLine(group.Key);
            foreach (var reading in group)
            {
                var unit = reading.Kind switch
                {
                    TelemetryKind.Power => " W",
                    TelemetryKind.Clock => " MHz",
                    TelemetryKind.Load => " %",
                    _ => ""
                };
                text.AppendLine($"  {reading.Name,-24} {Value(reading.Value, unit),12}  {reading.Id}");
            }
        }
        return text.ToString().TrimEnd();
    }

    private static string DocumentText(Document document)
    {
        StringBuilder text = new();
        text.AppendLine($"Revision {document.Revision}  {(document.HasUnsavedChanges ? "Unsaved changes" : "Saved")}  "
            + $"Active slot {document.ActiveSlot?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
        foreach (var slot in document.Slots)
            text.AppendLine($"  Slot {slot.Index}  {slot.Name}  {(slot.HasData ? slot.SavedAt?.ToString("u") : "empty")}");
        if (document.RestoredDraft) text.AppendLine("A draft was restored.");
        if (document.LastUnsavedAt is { } kept) text.AppendLine($"Last unsaved profile  {kept:u}");
        text.AppendLine();
        text.AppendLine($"Fans ({document.Fans.Count})");
        foreach (var fan in document.Fans.OrderBy(fan => fan.Order))
        {
            var target = fan.Enabled ? fan.ManualDuty is { } duty ? Value(duty, "%") : fan.CurveId ?? "no curve" : "firmware";
            text.AppendLine($"  {fan.DisplayName,-24} {fan.Id,-20} {target,-16} {fan.SpeedSensorId ?? "unpaired"}");
        }
        text.AppendLine();
        text.AppendLine($"Curves ({document.Curves.Count})");
        foreach (var curve in document.Curves)
            text.AppendLine($"  {curve.Name,-24} {curve.Id,-20} {curve.Unit}");
        text.AppendLine();
        text.AppendLine($"Custom sensors ({document.CustomSensors.Count})");
        foreach (var sensor in document.CustomSensors)
            text.AppendLine($"  {sensor.Name,-24} {sensor.Id}");
        text.Append($"\nMCP {(document.Settings.McpEnabled ? "enabled" : "disabled")}  "
            + $"writes {(document.Settings.McpAllowWrites ? "enabled" : "disabled")}");
        return text.ToString();
    }

    private static string HistoryText(History history)
    {
        if (history.Series.Count == 0) return "No history available.";
        StringBuilder text = new();
        text.AppendLine($"History beginning {history.Start:u}  Interval {history.IntervalSeconds:0.###} s");
        foreach (var series in history.Series)
        {
            var known = series.Values.OfType<double>().ToArray();
            text.AppendLine($"  {series.Id,-24} {known.Length}/{series.Values.Count} samples  "
                + $"min {Value(known.Length > 0 ? known.Min() : null)}  max {Value(known.Length > 0 ? known.Max() : null)}  "
                + $"latest {Value(series.Values.LastOrDefault())}");
        }
        return text.ToString().TrimEnd();
    }

    private static string EventText(IReadOnlyList<EventEntry> events) => events.Count == 0
        ? "No events."
        : string.Join(Environment.NewLine, events.Select(entry =>
            $"{entry.When:u}  {entry.Level,-7}  {entry.Message}{(entry.TargetId is { } id ? $" ({id})" : "")}"));

    private static string ImportText(ImportReport report)
    {
        StringBuilder text = new();
        text.AppendLine($"Imported {report.Imported.Count}, skipped {report.Skipped.Count}.");
        foreach (var line in report.Imported) text.AppendLine($"  Imported  {line}");
        foreach (var line in report.Skipped) text.AppendLine($"  Skipped   {line}");
        return text.ToString().TrimEnd();
    }

    private static string TargetText(IReadOnlyList<BiosTarget> targets)
    {
        StringBuilder text = new();
        foreach (var target in targets)
        {
            text.AppendLine($"{target.DisplayName}  ({target.Id})");
            if (!target.WriteAvailable) text.AppendLine($"  Write unavailable  {target.WriteUnavailableReason}");
            foreach (var header in target.Headers)
                text.AppendLine($"  {header.Name,-14} {header.Id,-12} {string.Join(", ", header.Sources)}");
        }
        return text.Length == 0 ? "No BIOS targets." : text.ToString().TrimEnd();
    }

    private static string PlanText(BiosPlan plan)
    {
        StringBuilder text = new();
        text.AppendLine($"BIOS export plan for {plan.TargetId}");
        foreach (var header in plan.Headers)
        {
            if (header.Refusal is { } refusal)
            {
                text.AppendLine($"  {header.HeaderId}  Refused  {refusal}");
                continue;
            }
            text.AppendLine($"  {header.HeaderId}  Maximum fitting error {header.MaxError:0.##} percentage points");
            foreach (var point in header.Points)
                text.AppendLine($"    {point.Temperature:0.##} °C  →  {point.Value:0.##}%");
            foreach (var warning in header.Warnings)
                text.AppendLine($"    Warning  {warning}");
            foreach (var change in header.Changes)
                text.AppendLine($"    0x{change.Offset:X3}  {change.Name}  {change.OldValue?.ToString() ?? "—"} → {change.NewValue}");
        }
        if (plan.PatchedBase64 is not null)
            text.AppendLine("A patched image is available in the JSON result as patchedBase64.");
        return text.ToString().TrimEnd();
    }

    private static string Value(double? value, string suffix = "") => value is { } number ? $"{number:0.##}{suffix}" : "—";
}
