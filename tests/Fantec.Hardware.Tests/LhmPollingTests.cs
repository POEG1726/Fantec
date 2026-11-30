using Xunit;

namespace Fantec.Hardware.Tests;

public sealed class LhmPollingTests
{
    [Fact]
    public void SnapshotRefreshesOnlyStaleIdleHardwareAndKeepsStorageInterval()
    {
        var clock = new TestClock();
        var polling = new LhmPolling(clock, new([], ["/cpu/0/temp/1"], false, 30));
        Assert.True(polling.ShouldUpdate("/cpu/0", false, false, false, []));
        Assert.True(polling.ShouldUpdate("/gpu/0", false, false, false, []));
        Assert.True(polling.ShouldUpdate("/nvme/0", true, false, false, []));

        clock.Milliseconds = 1000;
        Assert.False(polling.ShouldUpdate("/gpu/0", false, false, true, []));
        clock.Milliseconds = 1100;
        Assert.True(polling.ShouldUpdate("/cpu/0", false, false, false, []));
        Assert.False(polling.ShouldUpdate("/gpu/0", false, false, false, []));
        Assert.Equal(1.1, polling.OldestNonStorageAge(["/cpu/0", "/gpu/0"]));
        Assert.True(polling.ShouldUpdate("/gpu/0", false, false, true, []));
        Assert.False(polling.ShouldUpdate("/gpu/0", false, false, true, []));
        Assert.False(polling.ShouldUpdate("/nvme/0", true, false, true, []));
        Assert.Null(polling.OldestNonStorageAge([]));

        clock.Milliseconds = 30000;
        Assert.True(polling.ShouldUpdate("/nvme/0", true, false, true, []));
    }

    [Fact]
    public void ReleasedHardwareReturnsToIdleImmediately()
    {
        var clock = new TestClock();
        var polling = new LhmPolling(clock, new([], [], false, 30));
        const string board = "/lpc/nct6687dr/0";
        Assert.True(polling.ShouldUpdate(board, false, false, false, [board + "/control/0"]));
        clock.Milliseconds = 1000;
        Assert.True(polling.ShouldUpdate(board, false, false, false, [board + "/control/0"]));
        clock.Milliseconds = 2000;
        Assert.False(polling.ShouldUpdate(board, false, false, false, []));
        clock.Milliseconds = 11000;
        Assert.True(polling.ShouldUpdate(board, false, false, false, []));
    }

    private sealed class TestClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
