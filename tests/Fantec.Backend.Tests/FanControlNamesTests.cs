using Fantec.Contracts;
using Fantec.Core;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class FanControlNamesTests
{
    [Fact]
    public void PreservesSpecificBoardLabelsAndStripsControlSuffix()
    {
        var fans = FanControlNames.Resolve(
        [
            new("cpu", "board", "Nuvoton", 0, " CPU Fan Control ", "Motherboard"),
            new("pump", "board", "Nuvoton", 1, "Pump Fan", "Motherboard"),
            new("sys", "board", "Nuvoton", 2, "System Fan #1", "Motherboard")
        ],
        [
            new("cpu-speed", "board", 0, "Fan #1"),
            new("other-speed", "other-board", 1, "Radiator"),
            new("system-speed", "board", 2, "Fan #3")
        ]);
        Assert.Equal(["CPU Fan", "Pump Fan", "System Fan #1"], fans.Select(fan => fan.Name));
        Assert.Equal([FanRole.CpuCooler, FanRole.Pump, FanRole.Case], fans.Select(fan => fan.Role));
        Assert.Equal("cpu-speed", fans[0].SpeedSensorId);
        Assert.Null(fans[1].SpeedSensorId);
    }

    [Fact]
    public void UsesBetterTachLabelAndQualifiesGenericAndDuplicateControls()
    {
        var fans = FanControlNames.Resolve(
        [
            new("gpu1", "gpu", "Radeon RX 9070 XT", 0, "Fan Control #1", "GPU"),
            new("gpu2", "gpu", "Radeon RX 9070 XT", 1, "Fan #2", "GPU"),
            new("aio", "aio", "AIO device", 0, "Pump", "Liquid cooling"),
            new("board", "board", "Motherboard", 3, "Pump Control", "Motherboard"),
            new("intake", "board", "Motherboard", 4, "Fan #5", "Motherboard")
        ],
        [
            new("gpu-tach", "gpu", 0, "Fan Speed #1"),
            new("intake-tach", "board", 4, "Front Intake")
        ]);
        Assert.Equal(["Radeon RX 9070 XT: Fan 1", "Radeon RX 9070 XT: Fan 2", "AIO device: Pump",
            "Motherboard: Pump", "Front Intake"], fans.Select(fan => fan.Name));
        Assert.Equal("intake-tach", fans[^1].SpeedSensorId);
    }

    [Fact]
    public void DistinguishesDuplicateDeviceLabelsDeterministically()
    {
        FanControlLabel[] controls =
        [
            new("right", "gpu-b", "GPU", 0, "Fan", "GPU"),
            new("left", "gpu-a", "GPU", 0, "Fan", "GPU")
        ];
        var first = FanControlNames.Resolve(controls, []).ToDictionary(fan => fan.Id, fan => fan.Name);
        var second = FanControlNames.Resolve(controls.Reverse().ToArray(), []);
        Assert.NotEqual(first["right"], first["left"]);
        Assert.All(second, fan => Assert.Equal(first[fan.Id], fan.Name));
    }
}

