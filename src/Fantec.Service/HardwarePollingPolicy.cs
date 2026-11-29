using Fantec.Contracts;
using Fantec.Hardware.Transport;

namespace Fantec.Service;

internal static class HardwarePollingPolicy
{
    public static string[] RetainControls(Document document) => document.Settings.StartupDelaySeconds != 0 ? [] :
        document.Fans.Where(fan => fan.Enabled && (fan.ManualDuty.HasValue || !string.IsNullOrEmpty(fan.CurveId)))
            .Select(fan => fan.Id).ToArray();

    public static HardwarePollSettings For(Document document, bool fullRate)
    {
        var settings = document.Settings;
        var disabled = settings.DisabledSources.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var needed = fullRate ? null : SensorDemand(document);
        return new HardwarePollSettings(disabled, needed, settings.ExcludeUsbStorage, settings.StorageIntervalSeconds);
    }

    private static string[] SensorDemand(Document document)
    {
        var needed = new HashSet<string>();
        var custom = document.CustomSensors.ToDictionary(sensor => sensor.Id);
        var fans = document.Fans.ToDictionary(fan => fan.Id);

        void Add(string? id)
        {
            if (id is null || !needed.Add(id)) return;
            if (fans.TryGetValue(id, out var fan)) Add(fan.SpeedSensorId);
            if (!custom.TryGetValue(id, out var sensor)) return;
            switch (sensor)
            {
                case MixSensor mix:
                    foreach (var source in mix.SourceIds) Add(source);
                    break;
                case OffsetSensor offset: Add(offset.SourceId); break;
                case TimeAverageSensor average: Add(average.SourceId); break;
            }
        }

        foreach (var fan in document.Fans.Where(fan => fan.Enabled)) Add(fan.Id);
        foreach (var curve in document.Curves)
            Add(curve switch
            {
                LinearCurve linear => linear.SourceId, GraphCurve graph => graph.SourceId,
                TriggerCurve trigger => trigger.SourceId, AutoCurve auto => auto.SourceId,
                SyncCurve sync => sync.FanId, _ => null
            });
        foreach (var id in document.Settings.PinnedSensors) Add(id);
        foreach (var rule in document.Settings.CriticalRules.Where(rule => rule.Enabled)) Add(rule.SensorId);
        foreach (var icon in document.Settings.TrayIcons) Add(icon.TargetId);
        return needed.Order(StringComparer.Ordinal).ToArray();
    }
}
