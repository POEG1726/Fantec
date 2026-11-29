using Fantec.Contracts;

namespace Fantec.Core;

public sealed record FanControlLabel(string Id, string HardwareId, string HardwareName, int Index, string Name, string Group);
public sealed record FanSpeedLabel(string Id, string HardwareId, int Index, string Name);

public static class FanControlNames
{
    public static BackendFan[] Resolve(IReadOnlyList<FanControlLabel> controls, IReadOnlyList<FanSpeedLabel> speeds)
    {
        var matched = speeds.DistinctBy(speed => speed.Id).ToLookup(speed => (speed.HardwareId, speed.Index));
        var controlNames = controls.Select(control => Clean(control.Name)).ToArray();
        var controlCounts = Count(controlNames);

        var candidates = controls.Select((control, i) =>
        {
            var tachs = matched[(control.HardwareId, control.Index)];
            var speed = tachs.Count() == 1 ? tachs.First() : null;
            var controlName = controlNames[i];
            var speedName = speed is null ? "" : Clean(speed.Name);
            var useSpeed = GenericName(speedName, control.Index) is null &&
                (GenericName(controlName, control.Index) is not null || controlCounts[controlName] > 1);
            var chosen = useSpeed ? speedName : controlName;
            var generic = GenericName(chosen, control.Index);
            return new Candidate(control, generic ?? chosen, generic is not null, speed?.Id);
        }).ToArray();

        var counts = Count(candidates.Select(fan => fan.Name));
        var qualified = candidates.Select(fan =>
        {
            var device = string.IsNullOrWhiteSpace(fan.Control.HardwareName) ? "Hardware" : fan.Control.HardwareName.Trim();
            return fan.Generic || counts[fan.Name] > 1 ? $"{device}: {fan.Name}" : fan.Name;
        }).ToArray();

        var qualifiedCounts = Count(qualified);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new BackendFan[candidates.Length];
        foreach (var i in Enumerable.Range(0, result.Length).OrderBy(i => candidates[i].Control.Id, StringComparer.Ordinal))
        {
            var fan = candidates[i];
            var label = qualified[i];
            if (qualifiedCounts[label] > 1) label = $"{label} ({fan.Control.Index + 1})";
            var unique = label;
            for (var suffix = 2; !names.Add(unique); suffix++) unique = $"{label} [{suffix}]";
            result[i] = new BackendFan(fan.Control.Id, unique, Role(fan.Name, fan.Control.Name, fan.Control.Group), SpeedSensorId: fan.SpeedSensorId);
        }
        return result;
    }

    private static Dictionary<string, int> Count(IEnumerable<string> names) =>
        names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

    private static string Clean(string name)
    {
        var trimmed = name.Trim();
        return trimmed.EndsWith(" Control", StringComparison.OrdinalIgnoreCase) ? trimmed[..^8].TrimEnd() : trimmed;
    }

    private static string? GenericName(string name, int index)
    {
        if (name.Length == 0 || name.Equals("Fan", StringComparison.OrdinalIgnoreCase)) return $"Fan {index + 1}";
        foreach (var prefix in new[] { "Fan Control ", "Fan Speed ", "Fan " })
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var number = name.AsSpan(prefix.Length).TrimStart('#');
            if (int.TryParse(number, out var channel) && channel >= 0) return $"Fan {channel}";
        }
        return name.Equals("Fan Speed", StringComparison.OrdinalIgnoreCase) ? $"Fan {index + 1}" : null;
    }

    private static FanRole Role(string name, string controlName, string group)
    {
        bool Contains(string word) => name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            controlName.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (Contains("pump")) return FanRole.Pump;
        if (group.Equals("GPU", StringComparison.OrdinalIgnoreCase)) return FanRole.Gpu;
        return group.Equals("CPU", StringComparison.OrdinalIgnoreCase) || Contains("cpu")
            ? FanRole.CpuCooler : FanRole.Case;
    }

    private sealed record Candidate(FanControlLabel Control, string Name, bool Generic, string? SpeedSensorId);
}
