using System.Text.Json;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class TelemetryTests
{
    [Theory]
    [InlineData("CPU", TelemetryKind.Clock, "Core #1", true)]
    [InlineData("CPU", TelemetryKind.Clock, "CPU Core #1 (Effective)", true)]
    [InlineData("CPU", TelemetryKind.Clock, "P-Core #2", true)]
    [InlineData("CPU", TelemetryKind.Clock, "E-Core #2 (Effective)", true)]
    [InlineData("CPU", TelemetryKind.Clock, "Cores (Average Effective)", true)]
    [InlineData("CPU", TelemetryKind.Clock, "Bus Speed", false)]
    [InlineData("GPU", TelemetryKind.Clock, "GPU Core", true)]
    [InlineData("GPU", TelemetryKind.Clock, "GPU Memory", true)]
    [InlineData("GPU", TelemetryKind.Clock, "GPU Shader", false)]
    [InlineData("GPU", TelemetryKind.Power, "GPU Package", true)]
    [InlineData("CPU", TelemetryKind.Load, "CPU Total", true)]
    [InlineData("Storage", TelemetryKind.Load, "Total Activity", false)]
    public void SelectsCpuAndGpuTelemetryChannels(string group, TelemetryKind kind, string name, bool included) =>
        Assert.Equal(included, TelemetrySensors.Includes(group, kind, name));

    [Fact]
    public void SimulatorTelemetryFollowsLoadAndStaysOutOfSensors()
    {
        var simulator = new SimulatorBackend();
        var sensors = simulator.ReadWithTelemetry(false, out var idle);
        simulator.ReadWithTelemetry(false, out var sameTime);
        Assert.Equal(idle.ToArray(), sameTime.ToArray());
        Assert.Equal(simulator.ReadSensors().ToArray(), sensors.ToArray());
        Assert.Empty(sensors.Select(sensor => sensor.Id).Intersect(idle.Select(reading => reading.Id)));

        simulator.SetCpuSpike(true);
        simulator.Advance(TimeSpan.FromSeconds(2));
        simulator.ReadWithTelemetry(false, out var active);
        foreach (var reading in active.Where(reading => reading.Group == "CPU"))
            Assert.True(reading.Value > idle.Single(prior => prior.Id == reading.Id).Value);
        Assert.All(active.Where(reading => reading.Kind == TelemetryKind.Load), reading => Assert.InRange(reading.Value!.Value, 0, 100));
    }

    [Fact]
    public void OrdinaryHardwareMessagesOmitTelemetryAndRequestedReadingsRoundTrip()
    {
        var read = JsonSerializer.SerializeToElement(new HardwareRequest("read"), HardwareJson.Default.HardwareRequest);
        var reply = JsonSerializer.SerializeToElement(new HardwareReply(Sensors: []), HardwareJson.Default.HardwareReply);
        Assert.False(read.TryGetProperty("includeTelemetry", out _));
        Assert.False(reply.TryGetProperty("telemetry", out _));

        var requested = JsonSerializer.SerializeToElement(new HardwareRequest("read", ForSnapshot: true, IncludeTelemetry: true),
            HardwareJson.Default.HardwareRequest).Deserialize(HardwareJson.Default.HardwareRequest)!;
        Assert.True(requested.IncludeTelemetry && requested.ForSnapshot);
        var available = new TelemetryReading("/cpu/0/power/0", "CPU Package", "CPU", TelemetryKind.Power, 30.5);
        var missing = new TelemetryReading("/cpu/0/clock/0", "Core #1", "CPU", TelemetryKind.Clock, null);
        var sample = JsonSerializer.SerializeToElement(new HardwareReply(Telemetry: [available, missing]), HardwareJson.Default.HardwareReply)
            .Deserialize(HardwareJson.Default.HardwareReply)!;
        Assert.Equal(new[] { available, missing }, sample.Telemetry);
    }
}
