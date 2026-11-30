using System.Runtime.Versioning;
using System.Threading.Channels;
using Fantec.Client;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;
using Fantec.Service;
using Xunit;

namespace Fantec.Backend.Tests;

[SupportedOSPlatform("windows")]
public sealed class SnapshotRefreshTests
{
    [Fact]
    public async Task StaleSnapshotRequestsShareOneEngineReadAndAssistedWorkUsesTheCurrentSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var backend = new SnapshotBackend();
        var options = Options();
        try
        {
            using var host = new ServiceHost(options, backend);
            var running = host.RunAsync();
            try
            {
                await using var cli = new FantecClient(ClientKind.Cli, options.PipeName);
                await using var ui = new FantecClient(ClientKind.Ui, options.PipeName);
                await using var mcp = new FantecClient(ClientKind.Mcp, options.PipeName);
                var document = await cli.GetDocumentAsync(ct);
                await cli.UpdateSettingsAsync(document.Settings with { McpEnabled = true }, ct);
                await ui.ConnectAsync(ct);
                await mcp.ConnectAsync(ct);
                Assert.Equal(40, Temperature(await cli.GetSnapshotAsync(ct)));
                Assert.Equal(0, backend.SnapshotReads);

                backend.Stale = true;
                var frames = await Task.WhenAll(cli.GetSnapshotAsync(ct), ui.GetSnapshotAsync(ct), mcp.GetSnapshotAsync(ct));
                Assert.All(frames, frame => Assert.Equal(56, Temperature(frame)));
                Assert.Equal(1, backend.SnapshotReads);
                Assert.Equal(56, Temperature(await mcp.GetSnapshotAsync(ct)));
                Assert.False(backend.TelemetryRequested.Task.IsCompleted);

                var pushed = Channel.CreateUnbounded<Snapshot>();
                ui.SnapshotReceived += frame => pushed.Writer.TryWrite(frame);
                backend.Stale = true;
                var telemetry = await mcp.GetTelemetryAsync(ct);
                Snapshot sampled;
                do { sampled = await pushed.Reader.ReadAsync(ct); } while (sampled.Sequence < telemetry.Sequence);
                Assert.True(await backend.TelemetryRequested.Task.WaitAsync(ct));
                Assert.Equal(2, backend.SnapshotReads);
                Assert.Equal(sampled.Sequence, telemetry.Sequence);
                Assert.Equal(sampled.When, telemetry.When);
                Assert.Single(telemetry.Readings, reading => reading.Kind == TelemetryKind.Power);

                var fan = document.Fans.Single(fan => fan.Id == "cpu");
                await cli.UpsertFanAsync(fan with { SpeedSensorId = "rpm.cpu" }, ct);
                await cli.StartCalibrationAsync([fan.Id], ct);
                backend.Stale = true;
                _ = await mcp.GetSnapshotAsync(ct);
                Assert.Equal(2, backend.SnapshotReads);
                await cli.CancelCalibrationAsync(ct);

                await cli.StartPairingAsync([fan.Id], ct);
                _ = await ui.GetSnapshotAsync(ct);
                Assert.Equal(2, backend.SnapshotReads);
            }
            finally
            {
                host.Stop();
                await running.WaitAsync(ct);
            }
        }
        finally { Directory.Delete(options.DataDirectory, recursive: true); }
    }

    [Fact]
    public async Task ReadTimeoutEndsTheTickAndReleasesWaitingClientsWithoutRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var backend = new SnapshotBackend { TimeOut = true };
        var options = Options();
        try
        {
            using var host = new ServiceHost(options, backend);
            var running = host.RunAsync();
            try
            {
                await using var client = new FantecClient(ClientKind.Cli, options.PipeName);
                Assert.Equal(40, Temperature(await client.GetSnapshotAsync(ct)));
                backend.Stale = true;
                await Assert.ThrowsAsync<FantecException>(() => client.GetSnapshotAsync(ct));
                var error = await Assert.ThrowsAsync<HardwareHostException>(() => running.WaitAsync(ct));
                Assert.IsType<TimeoutException>(error.InnerException);
                Assert.Equal(1, backend.SnapshotReads);
            }
            finally { host.Stop(); }
        }
        finally { Directory.Delete(options.DataDirectory, recursive: true); }
    }

    private static double? Temperature(Snapshot frame) => frame.Sensors.Single(sensor => sensor.Id == "temp.cpu.package").Value;

    private static ServiceOptions Options()
    {
        var pipe = "fantec-snapshot-" + Guid.NewGuid().ToString("N");
        return ServiceOptions.Parse(["--simulate", "--data-dir", Path.Combine(Path.GetTempPath(), pipe), "--pipe", pipe, "--fast", "4"]);
    }

    private sealed class SnapshotBackend : IControlBackend
    {
        private readonly SimulatorBackend simulator = new();
        public volatile bool Stale;
        public bool TimeOut { get; init; }
        public TaskCompletionSource<bool> TelemetryRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SnapshotReads { get; private set; }
        public bool SnapshotReadNeeded => Stale;
        public bool Simulated => true;
        public IReadOnlyList<BackendFan> Fans => simulator.Fans;

        public IReadOnlyList<SensorReading> ReadSensors() => simulator.ReadSensors().Select(sensor => sensor.Id == "temp.cpu.package"
            ? sensor with { Value = SnapshotReads == 0 ? 40 : 56 } : sensor).ToArray();

        public IReadOnlyList<SensorReading> ReadSnapshotSensors()
        {
            SnapshotReads++;
            if (TimeOut) throw new HardwareHostException("Simulated read timeout.", new TimeoutException());
            Stale = false;
            return ReadSensors();
        }

        public IReadOnlyList<SensorReading> ReadWithTelemetry(bool forSnapshot, out IReadOnlyList<TelemetryReading> telemetry)
        {
            TelemetryRequested.TrySetResult(forSnapshot);
            telemetry = [new("power.cpu", "CPU Package", "CPU", TelemetryKind.Power, 42)];
            return forSnapshot ? ReadSnapshotSensors() : ReadSensors();
        }

        public double? GetDuty(string id) => simulator.GetDuty(id);
        public double? GetActualDuty(string id) => simulator.GetActualDuty(id);
        public void SetDuty(string id, double? duty) => simulator.SetDuty(id, duty);
        public void Advance(TimeSpan elapsed) => simulator.Advance(elapsed);
        public void Restore() => simulator.Restore();
    }
}
