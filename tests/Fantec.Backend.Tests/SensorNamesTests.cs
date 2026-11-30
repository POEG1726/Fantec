using Fantec.Core;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class SensorNamesTests
{
    [Theory]
    [InlineData("Temperature Sensor Resolution", false)]
    [InlineData("Thermal Sensor Low Limit", false)]
    [InlineData("Thermal Sensor High Limit", false)]
    [InlineData("Thermal Sensor Critical Low Limit", false)]
    [InlineData("Thermal Sensor Critical High Limit", false)]
    [InlineData("Warning Temperature", true)]
    [InlineData("Critical Temperature", true)]
    public void FiltersCapturedMetadataNames(string name, bool isNvme)
    {
        Assert.True(SensorNames.IsTemperatureMetadata(name, isNvme));
    }

    [Theory]
    [InlineData("DIMM #0", false)]
    [InlineData("Core (Tctl/Tdie)", false)]
    [InlineData("GPU Memory Junction", false)]
    [InlineData("Composite Temperature", true)]
    [InlineData("Temperature #1", true)]
    [InlineData("Temperature #2", true)]
    [InlineData("Warning Temperature", false)]
    [InlineData("Critical Temperature", false)]
    [InlineData("Critical Temperature Sensor", true)]
    public void PreservesLiveReadingsAndNonNvmeChannels(string name, bool isNvme)
    {
        Assert.False(SensorNames.IsTemperatureMetadata(name, isNvme));
    }

    [Fact]
    public void CapturedLiveStorageChannelsGetUniqueLabelsInStableDriveOrder()
    {
        // The captured sensor list gives IDs and channel names. Model names are test inputs.
        HardwareSensorLabel[] sensors =
        [
            new("/nvme/3/temperature/0", "/nvme/3", "Example NVMe", "Composite Temperature"),
            new("/nvme/0/temperature/0", "/nvme/0", "Samsung SSD 990 PRO 2TB", "Composite Temperature"),
            new("/nvme/0/temperature/1", "/nvme/0", "Samsung SSD 990 PRO 2TB", "Temperature #1"),
            new("/nvme/0/temperature/2", "/nvme/0", "Samsung SSD 990 PRO 2TB", "Temperature #2"),
            new("/nvme/2/temperature/0", "/nvme/2", "Example NVMe", "Composite Temperature"),
            new("/nvme/1/temperature/0", "/nvme/1", "Example Other NVMe", "Composite Temperature"),
            new("/nvme/1/temperature/1", "/nvme/1", "Example Other NVMe", "Temperature #1"),
            new("/nvme/1/temperature/2", "/nvme/1", "Example Other NVMe", "Temperature #2")
        ];

        var names = SensorNames.FormatHardwareNames(sensors.Select(sensor => sensor with { Storage = true }));
        var reversed = SensorNames.FormatHardwareNames(sensors.Reverse().Select(sensor => sensor with { Storage = true }));
        Assert.Equal(names.OrderBy(pair => pair.Key), reversed.OrderBy(pair => pair.Key));
        Assert.Equal("Samsung SSD 990 PRO 2TB: Composite", names["/nvme/0/temperature/0"]);
        Assert.Equal("Example Other NVMe: Composite", names["/nvme/1/temperature/0"]);
        Assert.Equal("Example NVMe #1: Composite", names["/nvme/2/temperature/0"]);
        Assert.Equal("Example NVMe #2: Composite", names["/nvme/3/temperature/0"]);
        Assert.Equal("Samsung SSD 990 PRO 2TB: Temperature #1", names["/nvme/0/temperature/1"]);
        Assert.Equal("Samsung SSD 990 PRO 2TB: Temperature #2", names["/nvme/0/temperature/2"]);
        Assert.Equal("Example Other NVMe: Temperature #1", names["/nvme/1/temperature/1"]);
        Assert.Equal("Example Other NVMe: Temperature #2", names["/nvme/1/temperature/2"]);
        Assert.Equal(sensors.Length, names.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void IdenticalModelsQualifyRepeatedChannelsAndLeaveUniqueChannelsUnchanged()
    {
        var names = SensorNames.FormatHardwareNames([
            new("second-1", "second", "Same NVMe", "Temperature #1"),
            new("first-1", "first", "Same NVMe", "Temperature #1"),
            new("first-2", "first", "Same NVMe", "Temperature #2")
        ]);

        Assert.Equal("Same NVMe #1: Temperature #1", names["first-1"]);
        Assert.Equal("Same NVMe #2: Temperature #1", names["second-1"]);
        Assert.Equal("Temperature #2", names["first-2"]);
    }

    [Fact]
    public void UsesHardwareIdForAnUnnamedDevice()
    {
        const string sensorId = "/nvme/0/temperature/0";
        var names = SensorNames.FormatHardwareNames([new(sensorId, "/nvme/0", " ", "Composite Temperature", Storage: true)]);

        Assert.Equal("/nvme/0: Composite", names[sensorId]);
    }

    [Fact]
    public void QualifiesRepeatedGpuCoreLabelsAndPreservesOtherLabels()
    {
        var names = SensorNames.FormatHardwareNames([
            new("amd", "/gpu-amd/0", "Radeon", "GPU Core"),
            new("nvidia", "/gpu-nvidia/0", "GeForce", "GPU Core"),
            new("memory", "/gpu-nvidia/0", "GeForce", "GPU Memory Junction")
        ]);

        Assert.Equal("Radeon: GPU Core", names["amd"]);
        Assert.Equal("GeForce: GPU Core", names["nvidia"]);
        Assert.Equal("GPU Memory Junction", names["memory"]);
    }
}
