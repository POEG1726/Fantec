using Fantec.Contracts;
using Fantec.Core;
using Xunit;
using Xunit.Abstractions;

namespace Fantec.Calibration.Tests;

public sealed class ActuationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(9)]
    public void EarlyFeedbackDoesNotSettleTheFourAndAHalfSecondOutputDelay(int count)
    {
        var backend = new SimulatorBackend(configureFan: Slow);
        var fans = Paired(backend, count);
        var calibration = new BatchCalibration(backend, fans, new Settings(), TimeProvider.System);
        var elapsed = 0d;
        var rates = fans.Select(fan => backend.GetEffectiveDuty(fan.Id)).ToArray();
        while (calibration.IsRunning && elapsed < 420)
        {
            backend.Advance(Tick);
            calibration.Tick(Tick);
            elapsed += Tick.TotalSeconds;
            var duties = fans.Select(fan => backend.GetEffectiveDuty(fan.Id)).ToArray();
            Assert.True(duties.Count(duty => duty >= 90) <= (count + 1) / 2);
            Assert.True(duties.Zip(rates).All(row => Math.Abs(row.First - row.Second) <= 1.25001));
            if (elapsed <= 4.5)
                Assert.All(calibration.Progress.Fans, fan => Assert.Equal(0, fan.Percent));
            rates = duties;
        }

        Assert.True(calibration.Succeeded, calibration.Progress.Fans[0].Error);
        Assert.InRange(elapsed, 230, 390);
        var specs = SimulatorBackend.FanSpecifications.Take(count).ToArray();
        var errors = specs.Select(spec => Accuracy(spec, calibration.Results[spec.Id])).ToArray();
        output.WriteLine($"{count} slow headers: {elapsed:0.##} s, worst start {errors.Max(error => error.Start):0.##} pp, " +
            $"stop {errors.Max(error => error.Stop):0.##} pp, RPM {100 * errors.Max(error => error.Rpm):0.##}%.");
        Assert.All(fans, fan => Assert.Null(backend.GetDuty(fan.Id)));
    }

    [Fact]
    public void HeaderAppliesQueuedCommandAfterDelayAndThenSlews()
    {
        var backend = new SimulatorBackend();
        var start = backend.GetActualDuty("rear")!.Value;
        backend.SetDuty("rear", 70);
        backend.SetDuty("cpu", 70);
        Assert.Equal(70, backend.GetDuty("rear"));
        Assert.Equal(70, backend.GetActualDuty("cpu"));
        backend.Advance(TimeSpan.FromSeconds(4.5));
        Assert.Equal(start, backend.GetActualDuty("rear"));
        backend.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(start + 5, backend.GetActualDuty("rear")!.Value, 6);
        backend.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(70, backend.GetActualDuty("rear"));
    }

    [Fact]
    public void CalibrationStoresTheMeasuredDutyAxis()
    {
        using var backend = new ReportingBackend(new SimulatorBackend(), read => Math.Min(100, read + .375));
        var calibration = new BatchCalibration(backend, Paired(backend.Simulator, 1), new Settings(), TimeProvider.System);
        var elapsed = Run(backend, calibration.Tick, () => calibration.IsRunning, 130);
        Assert.True(calibration.Succeeded, calibration.Progress.Fans[0].Error);
        Assert.True(elapsed <= 105);
        Assert.Contains(calibration.Results["cpu"].Rising, point => point.Duty == 10.375);
        Assert.Contains(calibration.Results["cpu"].Falling, point => point.Duty == 90.375);
    }

    [Fact]
    public void DirectAndMissingReadbackCompleteWithTheSameTimingAndTable()
    {
        var direct = new SimulatorBackend();
        using var unreported = new ReportingBackend(new SimulatorBackend(), _ => null);
        var fans = Paired(direct, 4);
        direct.SetDuty("cpu", 51);
        unreported.SetDuty("cpu", 51);
        var expected = new BatchCalibration(direct, fans, new Settings(), TimeProvider.System);
        var fallback = new BatchCalibration(unreported, fans, new Settings(), TimeProvider.System);
        var time = Run(direct, expected.Tick, () => expected.IsRunning, 130);
        Assert.Equal(106, time);
        Assert.Equal(time, Run(unreported, fallback.Tick, () => fallback.IsRunning, 130));
        Assert.True(expected.Succeeded && fallback.Succeeded);
        foreach (var fan in fans)
        {
            Assert.Equal(expected.Results[fan.Id].Rising, fallback.Results[fan.Id].Rising);
            Assert.Equal(expected.Results[fan.Id].Falling, fallback.Results[fan.Id].Falling);
        }
        output.WriteLine($"Four direct headers took {time:0.##} s with and without readback.");
    }

    [Fact]
    public void PairingWaitsThroughTheSlowProbeAndReturnsTheCorrectTachometer()
    {
        var backend = new SimulatorBackend();
        var fan = backend.CreateDocument().Fans.Single(fan => fan.Id == "rear");
        var pairing = new AutoPairing(backend, [fan], new Settings());
        var elapsed = Run(backend, pairing.Tick, () => pairing.IsRunning, 60);
        Assert.True(pairing.Succeeded, pairing.Error);
        Assert.Equal("rpm.rear", Assert.Single(pairing.Progress.Results).SpeedSensorId);
        Assert.InRange(elapsed, 35, 55);
        Assert.Null(backend.GetDuty(fan.Id));
        output.WriteLine($"Slow pairing took {elapsed:0.##} s.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StuckReadbackTimesOutAndRestoresOutput(bool pairing)
    {
        using var backend = new ReportingBackend(new SimulatorBackend(configureFan: Slow), _ => 45);
        var fan = Paired(backend.Simulator, 1);
        if (pairing)
        {
            var operation = new AutoPairing(backend, fan, new Settings());
            var elapsed = Run(backend, operation.Tick, () => operation.IsRunning, 60);
            Assert.InRange(elapsed, 10, 12);
            Assert.False(operation.Succeeded);
            Assert.Contains("did not reach", operation.Error);
        }
        else
        {
            var operation = new BatchCalibration(backend, fan, new Settings(), TimeProvider.System);
            var elapsed = Run(backend, operation.Tick, () => operation.IsRunning, 60);
            Assert.InRange(elapsed, 18, 20);
            Assert.False(operation.Succeeded);
            Assert.Contains("did not reach", operation.Progress.Fans[0].Error);
        }

        Assert.Null(backend.GetDuty("cpu"));
    }

    [Fact]
    public void StallCheckWaitsForThePhysicalHighDuty()
    {
        var backend = new SimulatorBackend(configureFan: Slow);
        backend.SetFanStalled("cpu", true);
        backend.Advance(TimeSpan.FromSeconds(4));
        var fan = Paired(backend, 1);
        var calibration = new BatchCalibration(backend, fan, new Settings(), TimeProvider.System);
        Run(backend, calibration.Tick, () => calibration.IsRunning, 13);
        Assert.True(calibration.IsRunning);
        Assert.True(backend.GetActualDuty("cpu") < 100);
        Run(backend, calibration.Tick, () => calibration.IsRunning, 20);
        Assert.False(calibration.IsRunning);
        Assert.Contains("did not spin", calibration.Progress.Fans[0].Error);
        Assert.Null(backend.GetDuty("cpu"));
    }

    [Fact]
    public void AnUnstableTachometerCannotSettleAnAppliedOutput()
    {
        var simulator = new SimulatorBackend();
        using var backend = new ReportingBackend(simulator, duty => duty, reading => reading.Id == "rpm.cpu"
            ? reading with { Value = 600 + simulator.TachometerSequence * 50 }
            : reading);
        var calibration = new BatchCalibration(backend, Paired(simulator, 1), new Settings(), TimeProvider.System);
        Run(backend, calibration.Tick, () => calibration.IsRunning, 30);
        Assert.False(calibration.IsRunning);
        Assert.False(calibration.Succeeded);
        Assert.Contains("did not reach stable RPM", calibration.Progress.Fans[0].Error);
        Assert.Null(backend.GetDuty("cpu"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PulsingNearThresholdRecordsTheFirstSteadyDutyWithinTheTimeBudget(bool slow)
    {
        SimulatedFanSpec LowThreshold(SimulatedFanSpec spec) => spec with
        {
            StartDuty = 8, StopDuty = 8, MinRpm = 548, Inertia = .12,
            OutputDelaySeconds = slow ? 4.5 : 0, OutputRampPercentPerSecond = slow ? 5 : null
        };
        var reference = new SimulatorBackend(configureFan: LowThreshold);
        var pulsing = new SimulatorBackend(configureFan: spec => LowThreshold(spec) with { PulseFromDuty = 4 });
        var baseline = new BatchCalibration(reference, Paired(reference, 1), new Settings(), TimeProvider.System);
        var operation = new BatchCalibration(pulsing, Paired(pulsing, 1), new Settings(), TimeProvider.System);
        var before = Run(reference, baseline.Tick, () => baseline.IsRunning, 390);
        var after = Run(pulsing, operation.Tick, () => operation.IsRunning, 390);

        Assert.True(baseline.Succeeded, baseline.Progress.Fans[0].Error);
        Assert.True(operation.Succeeded, operation.Progress.Fans[0].Error);
        var result = operation.Results["cpu"];
        Assert.Equal(8, result.StartDuty);
        Assert.Equal(8, result.StopDuty);
        Assert.Contains(result.Rising, point => point.Duty == 6 && point.Rpm == 0);
        Assert.Contains(result.Falling, point => point.Duty == 6 && point.Rpm == 0);
        Assert.True(after <= before + 30);
        Assert.Null(pulsing.GetDuty("cpu"));
        output.WriteLine($"{(slow ? "Slow" : "Direct")} low-threshold header: {before:0.##} s steady, {after:0.##} s pulsing.");
    }

    [Fact]
    public void OneUnstableFanIsRestoredAndDoesNotDiscardTheOtherResults()
    {
        var simulator = new SimulatorBackend();
        using var backend = new ReportingBackend(simulator, duty => duty, reading => reading.Id == "rpm.gpu1" &&
            simulator.GetEffectiveDuty("gpu1") >= 90
            ? reading with { Value = 600 + simulator.TachometerSequence * 50 }
            : reading);
        backend.SetDuty("gpu1", 48);
        var operation = new BatchCalibration(backend, Paired(simulator, 3), new Settings(), TimeProvider.System);

        Run(backend, operation.Tick, () => !operation.Progress.Fans.Any(fan => fan.FanId == "gpu1" && fan.Error is not null), 100);
        Assert.True(operation.IsRunning);
        Assert.Equal(48, backend.GetDuty("gpu1"));
        Run(backend, operation.Tick, () => operation.IsRunning, 140);

        Assert.True(operation.Succeeded);
        Assert.Equal(new[] { "cpu", "pump" }, operation.Results.Keys.Order());
        var failed = Assert.Single(operation.Progress.Fans, fan => fan.Phase == CalibrationPhase.Failed);
        Assert.Equal("gpu1", failed.FanId);
        Assert.Contains("did not reach stable RPM", failed.Error);
        Assert.All(operation.Progress.Fans.Where(fan => fan.FanId != "gpu1"), fan =>
        {
            Assert.Equal(CalibrationPhase.Done, fan.Phase);
            Assert.Null(fan.Error);
        });
        Assert.Equal(48, backend.GetDuty("gpu1"));
    }

    [Fact]
    public void TachLossStillAbortsTheBatchAfterOneFanFinishes()
    {
        var backend = new SimulatorBackend();
        var fans = Paired(backend, 3);
        var operation = new BatchCalibration(backend, fans, new Settings(), TimeProvider.System);
        Run(backend, operation.Tick, () => operation.IsRunning &&
            operation.Progress.Fans.All(fan => fan.Phase != CalibrationPhase.Done), 120);
        Assert.True(operation.IsRunning);
        Assert.Contains(operation.Progress.Fans, fan => fan.Phase == CalibrationPhase.Done);

        backend.SetSensorDropout("rpm.cpu", true);
        Run(backend, operation.Tick, () => operation.IsRunning, 4);
        Assert.False(operation.IsRunning);
        Assert.Empty(operation.Results);
        Assert.Contains("Tachometer signal lost", operation.Error);
        Assert.All(fans, fan => Assert.Null(backend.GetDuty(fan.Id)));
    }

    private static SimulatedFanSpec Slow(SimulatedFanSpec spec) => spec with { OutputDelaySeconds = 4.5, OutputRampPercentPerSecond = 5 };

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

    private static (double Start, double Stop, double Rpm) Accuracy(SimulatedFanSpec spec, Fantec.Contracts.Calibration calibration)
    {
        double Error(CalibrationPoint point, bool rising)
        {
            var truth = spec.SteadyRpm(point.Duty, rising);
            if (truth > 0)
                return Math.Abs(point.Rpm - truth) / truth;
            Assert.Equal(0, point.Rpm);
            return 0;
        }

        var start = Math.Abs(calibration.StartDuty - spec.StartDuty);
        var stop = Math.Abs(calibration.StopDuty - spec.StopDuty);
        var rpm = calibration.Rising.Select(point => Error(point, true))
            .Concat(calibration.Falling.Select(point => Error(point, false))).Max();
        Assert.InRange(start, 0, 2);
        Assert.InRange(stop, 0, 2);
        Assert.InRange(rpm, 0, .03);
        return (start, stop, rpm);
    }

    private sealed class ReportingBackend(SimulatorBackend backend, Func<double, double?> feedback,
        Func<SensorReading, SensorReading>? sensor = null) : IControlBackend, IDisposable
    {
        public SimulatorBackend Simulator => backend;
        public bool Simulated => true;
        public long? TachometerSequence => backend.TachometerSequence;
        public IReadOnlyList<BackendFan> Fans => backend.Fans;
        public IReadOnlyList<SensorReading> ReadSensors() => sensor is null ? backend.ReadSensors() : backend.ReadSensors().Select(sensor).ToArray();
        public double? GetDuty(string fanId) => backend.GetDuty(fanId);
        public double? GetActualDuty(string fanId) => feedback(backend.GetEffectiveDuty(fanId));
        public double GetEffectiveDuty(string fanId) => backend.GetEffectiveDuty(fanId);
        public void SetDuty(string fanId, double? duty) => backend.SetDuty(fanId, duty);
        public void Advance(TimeSpan elapsed) => backend.Advance(elapsed);
        public void Restore() => backend.Restore();
        public void Dispose() => Restore();
    }
}
