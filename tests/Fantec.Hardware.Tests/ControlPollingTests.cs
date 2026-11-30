using Xunit;

namespace Fantec.Hardware.Tests;

public sealed class ControlPollingTests
{
    [Fact]
    public void ReleasesKeepOnlyTheirOwnHardwareFastForFifteenSeconds()
    {
        var clock = new TestClock();
        var polling = new ControlPolling(clock);
        const string board = "/lpc/nct6687dr/0/";
        const string gpu = "/gpu/0/";
        polling.Observe([board + "control/3", gpu + "control/1"]);
        Assert.True(polling.NeedsFastPolling(board));

        polling.Observe([gpu + "control/1"]);
        clock.Seconds = 14;
        polling.Observe([gpu + "control/1"]);
        Assert.True(polling.NeedsFastPolling(board));
        Assert.False(polling.NeedsFastPolling("/lpc/nct6687dr/1/"));

        clock.Seconds = 15;
        polling.Observe([gpu + "control/1"]);
        Assert.False(polling.NeedsFastPolling(board));
        Assert.True(polling.NeedsFastPolling(gpu));
    }

    private sealed class TestClock : TimeProvider
    {
        public int Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}
