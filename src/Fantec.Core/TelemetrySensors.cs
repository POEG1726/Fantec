using Fantec.Contracts;

namespace Fantec.Core;

public static class TelemetrySensors
{
    public static bool Includes(string group, TelemetryKind kind, string name)
    {
        if (group is not ("CPU" or "GPU")) return false;
        if (kind != TelemetryKind.Clock) return true;

        name = name.Trim();
        return group == "GPU"
            ? name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) || name.Equals("GPU Memory", StringComparison.OrdinalIgnoreCase)
            : name.StartsWith("CPU Core", StringComparison.OrdinalIgnoreCase) ||
              name.StartsWith("Core ", StringComparison.OrdinalIgnoreCase) ||
              name.StartsWith("P-Core ", StringComparison.OrdinalIgnoreCase) ||
              name.StartsWith("E-Core ", StringComparison.OrdinalIgnoreCase) ||
              name.Equals("Cores (Average Effective)", StringComparison.OrdinalIgnoreCase);
    }
}
