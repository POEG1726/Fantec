using System.Globalization;

namespace Fantec.Contracts;

/// <summary>Short text for verbose log lines.</summary>
public static class TraceText
{
    public static bool IsRead(string method) => method is "getDocument" or "getSnapshot" or "getHistory" or "getEvents"
        or "evaluateCurve" or "getBiosTargets" or "planBiosExport" or "getSavedProfile";

    public static string Arguments(PipeArguments? args)
    {
        if (args is null) return "";
        List<string> parts = [];
        if (args.Fan is { } fan)
            parts.Add($"fan {fan.Id} {(fan.Enabled ? "enabled" : "disabled")} manual {Number(fan.ManualDuty)} curve {fan.CurveId ?? "-"}");
        if (args.FanId is { } id) parts.Add($"fan {id}");
        if (args.Curve is { } curve) parts.Add($"curve {curve.Id}");
        if (args.Index is { } index) parts.Add($"slot {index}");
        if (args.Paused is { } paused) parts.Add(paused ? "pause" : "resume");
        if (args.Duty is { } duty) parts.Add($"duty {Number(duty)}");
        if (args.Seconds is { } seconds) parts.Add($"for {Number(seconds)} s");
        return string.Join(' ', parts);
    }

    public static string Number(double? value) => value is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) : "-";
}
