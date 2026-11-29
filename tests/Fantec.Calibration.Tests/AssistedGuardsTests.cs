using Fantec.Contracts;
using Fantec.Core;
using Xunit;

namespace Fantec.Calibration.Tests;

public sealed class AssistedGuardsTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);

    [Theory]
    [InlineData(false, "temp.cpu.package", "CPU Package")]
    [InlineData(false, "temp.gpu.core", "GPU Core")]
    [InlineData(true, "temp.cpu.package", "CPU Package")]
    [InlineData(true, "temp.gpu.core", "GPU Core")]
    public void HotCpuOrGpuRefusesToStart(bool pairing, string sensorId, string name)
    {
        var backend = new ControlledBackend();
        backend.Temperatures[sensorId] = 85;
        var refusal = Assert.Throws<FantecException>(() => Start(backend, pairing));
        Assert.Equal(ErrorCode.Invalid, refusal.Code);
        Assert.Contains(name, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("limit 85", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, backend.DutyWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatingAndHiddenTemperaturesAreIgnoredForTheRun(bool pairing)
    {
        var backend = new ControlledBackend();
        backend.Temperatures["temp.board.mos"] = 127;
        backend.Temperatures["temp.cpu.package"] = 90;
        var settings = new Settings { SensorPreferences = [new("temp.cpu.package", null, true)] };
        var ignored = new List<string>();
        var run = Start(backend, pairing, settings, reading => ignored.Add(reading.Id));
        Assert.Equal(["temp.board.mos", "temp.cpu.package"], ignored.Order());

        Advance(backend, run, 4);
        backend.Temperatures["temp.board.mos"] = 45;
        Advance(backend, run, 4);
        backend.Temperatures["temp.board.mos"] = 127;
        RunToCompletion(backend, run);
        Assert.True(run.Succeeded(), run.Error());
        Assert.Equal(2, ignored.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviouslyCoolInputTripsGuardDuringRun(bool pairing)
    {
        var backend = new ControlledBackend();
        backend.SetDuty("cpu", 54);
        var run = Start(backend, pairing);
        Advance(backend, run, 4);
        Assert.NotEqual(54, backend.GetDuty("cpu"));

        backend.Temperatures["temp.board.mos"] = 127;
        Advance(backend, run, 1);
        Assert.False(run.Running());
        Assert.False(run.Succeeded());
        Assert.Contains("MOS", run.Error(), StringComparison.Ordinal);
        AssertRestored(backend);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TachometerRecoveryWithinGraceResumesWithoutChangingDutyDuringGap(bool pairing)
    {
        var backend = new ControlledBackend();
        backend.SetDuty("cpu", 54);
        var run = Start(backend, pairing);
        Advance(backend, run, 4);

        AssertTachometerHold(backend, run, 11);
        backend.Simulator.SetSensorDropout("rpm.cpu", false);
        RunToCompletion(backend, run);
        Assert.True(run.Succeeded(), run.Error());
        AssertRestored(backend);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TachometerGraceRestartsAfterRecoveryThenRestoresOnExpiry(bool pairing)
    {
        var backend = new ControlledBackend();
        backend.SetDuty("cpu", 54);
        var run = Start(backend, pairing);
        Advance(backend, run, 4);

        AssertTachometerHold(backend, run, 11);
        backend.Simulator.SetSensorDropout("rpm.cpu", false);
        Advance(backend, run, 1);
        AssertTachometerHold(backend, run, 11);
        Advance(backend, run, 1);
        Assert.False(run.Running());
        Assert.False(run.Succeeded());
        Assert.Contains("after 3 seconds", run.Error(), StringComparison.Ordinal);
        AssertRestored(backend);
    }

    [Fact]
    public void PairingGracesAKnownTachometerMissingAtStart()
    {
        var backend = new ControlledBackend();
        var fan = backend.Simulator.CreateDocument().Fans[0] with { SpeedSensorId = "rpm.cpu" };
        backend.Simulator.SetSensorDropout("rpm.cpu", true);
        var pairing = new AutoPairing(backend, [fan], new Settings());
        for (var i = 0; i < 11; i++)
        {
            backend.Advance(Tick);
            pairing.Tick(Tick);
            Assert.True(pairing.IsRunning);
        }

        Assert.Equal(0, backend.DutyWrites);
        pairing.Tick(Tick);
        Assert.False(pairing.IsRunning);
        Assert.Contains("rpm.cpu", pairing.Error, StringComparison.Ordinal);
        Assert.Null(backend.GetDuty("cpu"));
    }

    [Fact]
    public void PairingGracesNewTachometerSeenDuringBaseline()
    {
        var backend = new ControlledBackend();
        backend.SetDuty("cpu", 54);
        backend.Simulator.SetSensorDropout("rpm.cpu", true);
        var run = Start(backend, pairing: true);
        backend.Simulator.SetSensorDropout("rpm.cpu", false);
        Advance(backend, run, 1);

        AssertTachometerHold(backend, run, 11);
        Advance(backend, run, 1);
        Assert.False(run.Running());
        Assert.Contains("rpm.cpu", run.Error(), StringComparison.Ordinal);
        AssertRestored(backend);
    }

    [Fact]
    public void PairingFinishesWhenAnUnpairedHeaderNeverReportsTachometer()
    {
        var backend = new ControlledBackend();
        var fans = backend.Simulator.CreateDocument().Fans.Where(fan => fan.Id is "cpu" or "aux1").ToArray();
        backend.Simulator.SetSensorDropout("rpm.cpu", true);
        var pairing = new AutoPairing(backend, fans, new Settings());
        for (var i = 0; i < 120 && pairing.IsRunning; i++)
        {
            backend.Advance(Tick);
            pairing.Tick(Tick);
        }

        Assert.True(pairing.Succeeded, pairing.Error);
        Assert.Equal(2, pairing.Progress.Results.Count);
        Assert.All(pairing.Progress.Results, result => Assert.Null(result.SpeedSensorId));
    }

    private static void AssertTachometerHold(ControlledBackend backend, Operation run, int ticks)
    {
        backend.Simulator.SetSensorDropout("rpm.cpu", true);
        var previousWrites = backend.DutyWrites;
        Advance(backend, run, ticks);
        Assert.True(run.Running(), run.Error());
        Assert.Equal(previousWrites, backend.DutyWrites);
    }

    private static Operation Start(ControlledBackend backend, bool pairing, Settings? settings = null, Action<SensorReading>? ignored = null)
    {
        var fans = backend.Simulator.CreateDocument().Fans.Take(3).ToArray();
        if (pairing)
        {
            var run = new AutoPairing(backend, fans, settings ?? new Settings(), ignored);
            return new Operation(run.Tick, () => run.IsRunning, () => run.Succeeded, () => run.Error);
        }

        var paired = fans.Select(fan => fan with { SpeedSensorId = $"rpm.{fan.Id}" }).ToArray();
        var calibration = new BatchCalibration(backend, paired, settings ?? new Settings(), backend.Clock, ignored);
        return new Operation(calibration.Tick, () => calibration.IsRunning, () => calibration.Succeeded, () => calibration.Progress.Fans[0].Error);
    }

    private static void RunToCompletion(ControlledBackend backend, Operation run)
    {
        for (var i = 0; i < 450 && run.Running(); i++)
            Advance(backend, run, 1);
    }

    private static void Advance(ControlledBackend backend, Operation run, int ticks)
    {
        for (var i = 0; i < ticks; i++)
        {
            backend.Advance(Tick);
            run.Tick(Tick);
        }
    }

    private static void AssertRestored(ControlledBackend backend)
    {
        Assert.Equal(54, backend.GetDuty("cpu"));
        Assert.Null(backend.GetDuty("pump"));
        Assert.Null(backend.GetDuty("gpu1"));
    }

    private sealed record Operation(Action<TimeSpan> Tick, Func<bool> Running, Func<bool> Succeeded, Func<string?> Error);

    private sealed class ControlledBackend : IControlBackend
    {
        public TestClock Clock { get; } = new();
        public SimulatorBackend Simulator { get; }
        public Dictionary<string, double> Temperatures { get; } = new(StringComparer.Ordinal);
        public int DutyWrites { get; private set; }
        public bool Simulated => true;
        public IReadOnlyList<BackendFan> Fans => Simulator.Fans;

        public ControlledBackend() => Simulator = new SimulatorBackend(Clock);

        public IReadOnlyList<SensorReading> ReadSensors() => Simulator.ReadSensors().Select(sensor =>
            Temperatures.TryGetValue(sensor.Id, out var temperature) ? sensor with { Value = temperature } : sensor).ToArray();

        public double? GetDuty(string fanId) => Simulator.GetDuty(fanId);
        public double GetEffectiveDuty(string fanId) => Simulator.GetEffectiveDuty(fanId);

        public void SetDuty(string fanId, double? duty)
        {
            DutyWrites++;
            Simulator.SetDuty(fanId, duty);
        }

        public void Advance(TimeSpan elapsed)
        {
            Clock.Now += elapsed;
            Simulator.Advance(elapsed);
        }

        public void Restore() => Simulator.Restore();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
