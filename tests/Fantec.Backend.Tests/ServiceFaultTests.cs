using System.Runtime.Versioning;
using Fantec.Client;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;
using Fantec.Service;
using Xunit;

namespace Fantec.Backend.Tests;

[SupportedOSPlatform("windows")]
public sealed class ServiceFaultTests
{
    [Fact]
    public async Task SimulatedHostFailureRestoresOutputsLogsAndReturnsNonZero()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pipe = "fantec-backend-failure-" + Guid.NewGuid().ToString("N");
        var data = Path.Combine(Path.GetTempPath(), pipe);
        try
        {
            var backend = new FailingSimulator();
            var options = ServiceOptions.Parse(["--simulate", "--data-dir", data, "--pipe", pipe, "--fast", "4"]);
            var running = Program.RunConsoleAsync(options, backend);
            try
            {
                await using var client = new FantecClient(ClientKind.Cli, pipe);
                await client.ConnectAsync(timeout.Token);
                backend.TriggerFailure();
                Assert.Equal(1, await running.WaitAsync(timeout.Token));
            }
            finally { backend.TriggerFailure(); }

            Assert.Null(backend.GetDuty("rear"));
            Assert.Contains("Simulated transport failure", File.ReadAllText(Path.Combine(data, "service-error.log")));
            Assert.Contains(new EventJournal(data).Latest(10),
                entry => entry.Level == EventLevel.Error && entry.Message == "Simulated transport failure.");
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    private sealed class FailingSimulator : IControlBackend
    {
        private readonly SimulatorBackend simulator = new();
        private volatile bool fail;

        public bool Simulated => true;
        public IReadOnlyList<BackendFan> Fans => simulator.Fans;
        public IReadOnlyList<SensorReading> ReadSensors() => simulator.ReadSensors();
        public double? GetDuty(string fanId) => simulator.GetDuty(fanId);
        public void SetDuty(string fanId, double? duty) => simulator.SetDuty(fanId, duty);
        public void Advance(TimeSpan elapsed)
        {
            if (fail)
            {
                simulator.SetDuty("rear", 70);
                throw new HardwareHostException("Simulated transport failure.");
            }
            simulator.Advance(elapsed);
        }
        public void Restore() => simulator.Restore();
        public void TriggerFailure() => fail = true;
    }
}
