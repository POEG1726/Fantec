namespace Fantec.Core;

public sealed record HardwareSensorLabel(string SensorId, string HardwareId, string HardwareName, string SensorName, bool Storage = false);

public static class SensorNames
{
    private static readonly HashSet<string> TemperatureMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temperature Sensor Resolution",
        "Thermal Sensor Low Limit",
        "Thermal Sensor High Limit",
        "Thermal Sensor Critical Low Limit",
        "Thermal Sensor Critical High Limit"
    };

    public static bool IsTemperatureMetadata(string sensorName, bool isNvme)
    {
        var name = sensorName.Trim();
        return TemperatureMetadata.Contains(name) || isNvme &&
            (name.Equals("Warning Temperature", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("Critical Temperature", StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyDictionary<string, string> FormatHardwareNames(IEnumerable<HardwareSensorLabel> sensors)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var channels = sensors.ToArray();
        var byName = channels.ToLookup(sensor => sensor.SensorName.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var model in channels.GroupBy(HardwareLabel, StringComparer.OrdinalIgnoreCase))
        {
            var drives = model.GroupBy(sensor => sensor.HardwareId, StringComparer.Ordinal)
                .OrderBy(drive => drive.Key, StringComparer.Ordinal).ToArray();
            for (var index = 0; index < drives.Length; index++)
            {
                var label = HardwareLabel(drives[index].First());
                if (drives.Length > 1) label = $"{label} #{index + 1}";
                foreach (var sensor in drives[index])
                {
                    var name = sensor.SensorName.Trim();
                    if (sensor.Storage && name.Equals("Composite Temperature", StringComparison.OrdinalIgnoreCase))
                        names.Add(sensor.SensorId, $"{label}: Composite");
                    else
                        names.Add(sensor.SensorId, byName[name].Count() > 1 ? $"{label}: {name}" : sensor.SensorName);
                }
            }
        }
        return names;
    }

    private static string HardwareLabel(HardwareSensorLabel sensor) =>
        string.IsNullOrWhiteSpace(sensor.HardwareName) ? sensor.HardwareId : sensor.HardwareName.Trim();
}
