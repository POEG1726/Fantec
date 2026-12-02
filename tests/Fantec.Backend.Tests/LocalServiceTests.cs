using System.ComponentModel;
using Fantec.Client;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class LocalServiceTests
{
    [Theory]
    [InlineData(1, ServiceStartResult.Started, 1)]
    [InlineData(2, ServiceStartResult.AlreadyRunning, 0)]
    [InlineData(4, ServiceStartResult.AlreadyRunning, 0)]
    [InlineData(5, ServiceStartResult.AlreadyRunning, 0)]
    [InlineData(6, ServiceStartResult.AlreadyRunning, 0)]
    [InlineData(7, ServiceStartResult.AlreadyRunning, 0)]
    [InlineData(99, ServiceStartResult.Failed, 0)]
    public void StartsOnlyWhenStopped(int state, ServiceStartResult expected, int starts)
    {
        var service = new FakeService((LocalServiceState)state);
        Assert.Equal(expected, Run(service, new()));
        Assert.Equal(starts, service.Starts);
        Assert.True(service.Disposed);
    }

    [Fact]
    public void WaitsForAStopBeforeStarting()
    {
        var service = new FakeService(LocalServiceState.StopPending, LocalServiceState.StopPending, LocalServiceState.Stopped);
        var clock = new Clock();

        Assert.Equal(ServiceStartResult.Started, Run(service, clock));
        Assert.Equal(TimeSpan.FromMilliseconds(200), clock.Elapsed);
        Assert.Equal(1, service.Starts);
    }

    [Fact]
    public void StillStoppingAfterTenSecondsFailsWithoutStarting()
    {
        var service = new FakeService(LocalServiceState.StopPending);
        var clock = new Clock();

        Assert.Equal(ServiceStartResult.Failed, Run(service, clock));
        Assert.Equal(TimeSpan.FromSeconds(10), clock.Elapsed);
        Assert.Equal(0, service.Starts);
        Assert.True(service.Disposed);
    }

    [Theory]
    [InlineData(5, ServiceStartResult.Denied)]
    [InlineData(1060, ServiceStartResult.NotInstalled)]
    [InlineData(1058, ServiceStartResult.Failed)]
    public void MapsOpenQueryAndStartErrors(int error, ServiceStartResult expected)
    {
        Assert.Equal(expected, LocalService.TryStart(() => throw new Win32Exception(error), new Clock(), _ => { }));
        var queryFailed = new FakeService(LocalServiceState.Stopped) { QueryError = error };
        Assert.Equal(expected, Run(queryFailed, new()));
        Assert.True(queryFailed.Disposed);
        var startFailed = new FakeService(LocalServiceState.Stopped) { StartErrors = new([error]) };
        Assert.Equal(expected, Run(startFailed, new()));
    }

    [Fact]
    public void ConcurrentStartReportsAlreadyRunning()
    {
        var service = new FakeService(LocalServiceState.Stopped) { StartErrors = new([1056]) };
        Assert.Equal(ServiceStartResult.AlreadyRunning, Run(service, new()));
    }

    [Theory]
    [InlineData(1056)]
    [InlineData(1061)]
    public void ChecksAgainIfAnotherStartOrStopWonTheRace(int error)
    {
        var service = new FakeService(LocalServiceState.Stopped, LocalServiceState.StopPending, LocalServiceState.Stopped)
        {
            StartErrors = new([error, 0])
        };
        var clock = new Clock();

        Assert.Equal(ServiceStartResult.Started, Run(service, clock));
        Assert.Equal(TimeSpan.FromMilliseconds(100), clock.Elapsed);
        Assert.Equal(2, service.Starts);
    }

    [Fact]
    public void UnexpectedErrorsDoNotEscape()
    {
        Assert.Equal(ServiceStartResult.Failed,
            LocalService.TryStart(() => throw new DllNotFoundException(), new Clock(), _ => { }));
    }

    private static ServiceStartResult Run(FakeService service, Clock clock) =>
        LocalService.TryStart(() => service, clock, clock.Advance);

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public void Advance(TimeSpan time) => Elapsed += time;
    }

    private sealed class FakeService(params LocalServiceState[] states) : ILocalService
    {
        private int queries;
        public int Starts { get; private set; }
        public bool Disposed { get; private set; }
        public int QueryError { get; init; }
        public Queue<int> StartErrors { get; init; } = new();

        public LocalServiceState QueryState() => QueryError != 0 ? throw new Win32Exception(QueryError)
            : states[Math.Min(queries++, states.Length - 1)];

        public int Start()
        {
            Starts++;
            return StartErrors.TryDequeue(out var error) ? error : 0;
        }

        public void Dispose() => Disposed = true;
    }
}
