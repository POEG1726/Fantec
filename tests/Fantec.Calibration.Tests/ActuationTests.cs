using Fantec.Contracts;
using Fantec.Core;
using Xunit;
using Xunit.Abstractions;

namespace Fantec.Calibration.Tests;

public sealed class ActuationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);

    [Fact]
    public void PairingReturnsTheCorrectTachometer()
    {
        var backend = new SimulatorBackend();
        var fan = backend.CreateDocument().Fans.Single(fan => fan.Id == "rear");
        var pairing = new AutoPairing(backend, [fan], new Settings());
        var elapsed = Run(backend, pairing.Tick, () => pairing.IsRunning, 60);
        Assert.True(pairing.Succeeded, pairing.Error);
        Assert.Equal("rpm.rear", Assert.Single(pairing.Progress.Results).SpeedSensorId);
        Assert.InRange(elapsed, 30, 45);
        Assert.Null(backend.GetDuty(fan.Id));
        output.WriteLine($"Pairing took {elapsed:0.##} s.");
    }

    [Fact]
    public void PulsingNearThresholdStaysCloseToTheSteadyDuty()
    {
        var backend = new SimulatorBackend(configureFan: spec => spec with
        {
            StartDuty = 8, StopDuty = 8, MinRpm = 548, Inertia = .12, PulseFromDuty = 4
        });
        var operation = new BatchCalibration(backend, Paired(backend, 1), new Settings(), TimeProvider.System);
        var elapsed = Run(backend, operation.Tick, () => operation.IsRunning, 400);

        Assert.True(operation.Succeeded, operation.Progress.Fans[0].Error);
        var result = operation.Results["cpu"];
        // A fan that only pulses may count as running one step early, but never fails the calibration.
        Assert.InRange(result.StartDuty, 6, 8);
        Assert.Equal(8, result.StopDuty);
        Assert.Contains(result.Rising, point => point.Duty == 4 && point.Rpm == 0);
        Assert.Contains(result.Falling, point => point.Duty == 6 && point.Rpm == 0);
        Assert.Null(backend.GetDuty("cpu"));
        output.WriteLine($"Low-threshold header: {elapsed:0.##} s.");
    }

    [Fact]
    public void JitteryTachometerStillCompletes()
    {
        var simulator = new SimulatorBackend();
        var backend = new SensorBackend(simulator, reading => reading.Id == "rpm.cpu" && reading.Value is > 0 and var rpm
            ? reading with { Value = rpm * (simulator.TachometerSequence % 2 == 0 ? 1.2 : .8) }
            : reading);
        var operation = new BatchCalibration(backend, Paired(simulator, 1), new Settings(), TimeProvider.System);
        Run(backend, operation.Tick, () => operation.IsRunning, 400);

        Assert.True(operation.Succeeded, operation.Progress.Fans[0].Error);
        var spec = SimulatorBackend.FanSpecifications[0];
        var result = operation.Results["cpu"];
        Assert.InRange(result.StartDuty, spec.StartDuty - 2, spec.StartDuty + 2);
        Assert.InRange(result.StopDuty, spec.StopDuty - 2, spec.StopDuty + 2);
        Assert.Null(backend.GetDuty("cpu"));
    }

    [Fact]
    public void AFanThatNeverSpinsFailsAloneAndTheOthersKeepTheirResults()
    {
        var simulator = new SimulatorBackend();
        var backend = new SensorBackend(simulator, reading => reading.Id == "rpm.gpu1" ? reading with { Value = 0 } : reading);
        backend.SetDuty("gpu1", 48);
        var fans = backend.Simulator.CreateDocument().Fans.Where(fan => fan.Id is "cpu" or "pump" or "gpu1")
            .Select(fan => fan with { SpeedSensorId = simulator.Fans.Single(detected => detected.Id == fan.Id).SpeedSensorId }).ToArray();
        var operation = new BatchCalibration(backend, fans, new Settings(), TimeProvider.System);
        Run(backend, operation.Tick, () => operation.IsRunning, 400);

        Assert.True(operation.Succeeded);
        Assert.Equal(new[] { "cpu", "pump" }, operation.Results.Keys.Order());
        var failed = Assert.Single(operation.Progress.Fans, fan => fan.Phase == CalibrationPhase.Failed);
        Assert.Equal("gpu1", failed.FanId);
        Assert.Contains("did not spin", failed.Error);
        Assert.Equal(48, backend.GetDuty("gpu1"));
    }

    private static Fan[] Paired(SimulatorBackend backend, int count) => backend.CreateDocument().Fans.Take(count)
        .Select(fan => fan with { SpeedSensorId = backend.Fans.Single(detected => detected.Id == fan.Id).SpeedSensorId }).ToArray();

    private static double Run(IControlBackend backend, Action<TimeSpan> tick, Func<bool> running, int maximumSeconds)
    {
        var ticks = 0;
        while (running() && ticks < maximumSeconds * 4)
        {
            backend.Advance(Tick);
            tick(Tick);
            ticks++;
        }

        return ticks * Tick.TotalSeconds;
    }

    private sealed class SensorBackend(SimulatorBackend backend, Func<SensorReading, SensorReading> sensor) : IControlBackend
    {
        public SimulatorBackend Simulator => backend;
        public bool Simulated => true;
        public IReadOnlyList<BackendFan> Fans => backend.Fans;
        public IReadOnlyList<SensorReading> ReadSensors() => backend.ReadSensors().Select(sensor).ToArray();
        public double? GetDuty(string fanId) => backend.GetDuty(fanId);
        public double GetEffectiveDuty(string fanId) => backend.GetEffectiveDuty(fanId);
        public void SetDuty(string fanId, double? duty) => backend.SetDuty(fanId, duty);
        public void Advance(TimeSpan elapsed) => backend.Advance(elapsed);
        public void Restore() => backend.Restore();
    }
}
