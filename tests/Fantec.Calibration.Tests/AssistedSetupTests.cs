using Fantec.Contracts;
using Fantec.Core;
using Xunit;
using Xunit.Abstractions;

namespace Fantec.Calibration.Tests;

public sealed class AssistedSetupTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(9)]
    public void BatchRespectsHighDutyBudgetAndMeasuresBothDirections(int count)
    {
        var clock = new TestClock();
        var backend = new SimulatorBackend(clock, configureFan: Direct);
        var fans = PairedFans(backend, count);
        backend.SetDuty("cpu", 51);
        var original = fans.ToDictionary(fan => fan.Id, fan => backend.GetDuty(fan.Id));
        var previous = fans.Select(fan => backend.GetEffectiveDuty(fan.Id)).ToArray();
        var reachedFullFirst = new HashSet<string>();
        var operation = new BatchCalibration(backend, fans, new Settings(), clock);
        var elapsed = 0d;
        var progress = operation.Progress;
        while (progress.Running && elapsed < 180)
        {
            Advance(backend, clock, operation.Tick);
            elapsed += Tick.TotalSeconds;
            var next = operation.Progress;
            var active = fans.Select(fan => backend.GetEffectiveDuty(fan.Id)).ToArray();
            Assert.True(active.Count(duty => duty >= 90) <= (count + 1) / 2,
                $"{elapsed}s: {string.Join(", ", active)}");
            for (var index = 0; index < fans.Length; index++)
            {
                if (next.Running)
                    Assert.InRange(Math.Abs(active[index] - previous[index]), 0, 5.00001);
                if (fans[index].Role == FanRole.Pump)
                    Assert.InRange(active[index], 60, 100);
                if (progress.Fans[index].Phase == CalibrationPhase.Preparing && active[index] == 100)
                    reachedFullFirst.Add(fans[index].Id);
            }

            Assert.True(next.Percent >= progress.Percent);
            Assert.True(next.SecondsRemaining >= 0);
            previous = active;
            progress = next;
        }

        output.WriteLine($"{count} fans, {elapsed} simulated seconds.");
        Assert.True(operation.Succeeded, string.Join(", ", progress.Fans.Select(fan => fan.Error ?? fan.Phase.ToString())));
        Assert.InRange(elapsed, 65, 120);
        Assert.Equal(100, progress.Percent);
        Assert.Equal(count, operation.Results.Count);
        Assert.All(fans.Where(fan => fan.Role is FanRole.CpuCooler or FanRole.Pump), fan => Assert.Contains(fan.Id, reachedFullFirst));
        foreach (var fan in fans)
        {
            var groundTruth = SimulatorBackend.FanSpecifications.Single(spec => spec.Id == fan.Id);
            var result = operation.Results[fan.Id];
            Assert.InRange(result.StartDuty, groundTruth.StartDuty - 2, groundTruth.StartDuty + 2);
            Assert.InRange(result.StopDuty, groundTruth.StopDuty - 2, groundTruth.StopDuty + 2);
            Assert.InRange(result.MaxRpm / groundTruth.MaxRpm, .97, 1.03);
            Assert.Equal(clock.GetUtcNow(), result.When);
            AssertTable(groundTruth, result.Rising, rising: true);
            AssertTable(groundTruth, result.Falling, rising: false);
            Assert.Equal(original[fan.Id], backend.GetDuty(fan.Id));
        }
    }

    [Fact]
    public void BalancedGroupsKeepTheCoarseSweepCombinedDutyConstant()
    {
        var clock = new TestClock();
        var backend = new SimulatorBackend(clock, configureFan: Direct);
        var fans = PairedFans(backend, 9).Where(fan => fan.Role == FanRole.Case).Take(4).ToArray();
        var operation = new BatchCalibration(backend, fans, new Settings(), clock);
        var complementaryTicks = 0;
        for (var tick = 0; tick < 460 && operation.IsRunning; tick++)
        {
            Advance(backend, clock, operation.Tick);
            var progress = operation.Progress;
            if (progress.Fans.All(fan => fan.Phase is CalibrationPhase.Rising or CalibrationPhase.Falling))
            {
                Assert.Equal(200, fans.Sum(fan => backend.GetEffectiveDuty(fan.Id)), 6);
                Assert.Equal(2, progress.Fans.Count(fan => fan.Phase == CalibrationPhase.Rising));
                complementaryTicks++;
            }
        }

        Assert.True(operation.Succeeded);
        Assert.True(complementaryTicks >= 180);
    }

    [Theory]
    [InlineData(17, 155)]
    [InlineData(73, 116)]
    public void NineFanSweepRemainsAccurateWithSlowSpinupAndHigherThresholds(int seed, int maximumSeconds)
    {
        SimulatedFanSpec Variant(SimulatedFanSpec spec) => Direct((seed, spec.Id) switch
        {
            (17, "cpu" or "gpu2" or "front2") => spec with { Inertia = .82 },
            (73, "cpu") => spec with { StartDuty = 40, StopDuty = 30 },
            (73, "front1") => spec with { StartDuty = 39, StopDuty = 26 },
            _ => spec
        });

        var clock = new TestClock();
        var backend = new SimulatorBackend(clock, seed, Variant);
        var fans = PairedFans(backend, 9);
        backend.SetDuty("cpu", 51);
        var operation = new BatchCalibration(backend, fans, new Settings(), clock);
        var ticks = 0;
        while (operation.IsRunning && ticks < (maximumSeconds + 1) * 4)
        {
            Advance(backend, clock, operation.Tick);
            Assert.True(fans.Count(fan => backend.GetEffectiveDuty(fan.Id) >= 90) <= 5);
            ticks++;
        }

        Assert.True(operation.Succeeded, operation.Progress.Fans[0].Error);
        Assert.InRange(ticks * Tick.TotalSeconds, 65, maximumSeconds + 1);
        foreach (var spec in SimulatorBackend.FanSpecifications.Take(fans.Length).Select(Variant))
        {
            var result = operation.Results[spec.Id];
            Assert.InRange(result.StartDuty, spec.StartDuty - 2, spec.StartDuty + 2);
            Assert.InRange(result.StopDuty, spec.StopDuty - 2, spec.StopDuty + 2);
            AssertTable(spec, result.Rising, rising: true);
            AssertTable(spec, result.Falling, rising: false);
        }
    }

    [Theory]
    [InlineData("temperature")]
    [InlineData("tachometer")]
    [InlineData("stall")]
    [InlineData("cancel")]
    public void GuardOrCancelRestoresEveryOutputWithoutResults(string interruption)
    {
        var clock = new TestClock();
        var backend = new SimulatorBackend(clock);
        var fans = PairedFans(backend, 4);
        backend.SetDuty("cpu", 54);
        backend.SetDuty("gpu1", 47);
        var operation = new BatchCalibration(backend, fans, new Settings(), clock);
        for (var tick = 0; tick < 4; tick++)
            Advance(backend, clock, operation.Tick);
        Assert.True(operation.Progress.Running);
        Assert.NotEqual(54, backend.GetDuty("cpu"));

        switch (interruption)
        {
            case "temperature": backend.SetCpuSpike(true); break;
            case "tachometer": backend.SetSensorDropout("rpm.pump", true); break;
            case "stall": backend.SetFanStalled("cpu", true); break;
            case "cancel": operation.Cancel(); break;
        }

        for (var tick = 0; tick < 80 && operation.Progress.Running; tick++)
            Advance(backend, clock, operation.Tick);

        var expectedPhase = interruption == "cancel" ? CalibrationPhase.Cancelled : CalibrationPhase.Failed;
        Assert.False(operation.Succeeded);
        Assert.False(operation.Progress.Running);
        Assert.Empty(operation.Results);
        Assert.All(operation.Progress.Fans, fan => Assert.Equal(expectedPhase, fan.Phase));
        if (interruption != "cancel")
        {
            var expected = interruption == "stall" ? "did not spin" : interruption;
            Assert.Contains(expected, operation.Progress.Fans[0].Error, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(54, backend.GetDuty("cpu"));
        Assert.Equal(47, backend.GetDuty("gpu1"));
        Assert.Null(backend.GetDuty("pump"));
        Assert.Null(backend.GetDuty("gpu2"));
    }

    [Fact]
    public void SimulatorStartsInFirmwareAndDemoProvidesSixCurves()
    {
        var backend = new SimulatorBackend(new TestClock());
        var fresh = backend.CreateDocument();
        Assert.Equal(11, fresh.Fans.Count);
        Assert.Empty(fresh.Curves);
        Assert.Equal(4, fresh.Slots.Count);
        Assert.False(fresh.Settings.SetupCompleted);
        Assert.All(fresh.Fans, fan =>
        {
            Assert.False(fan.Enabled);
            Assert.Null(fan.SpeedSensorId);
            Assert.Null(backend.GetDuty(fan.Id));
            Assert.Equal("", fan.Name);
            Assert.Equal(backend.Fans.Single(detected => detected.Id == fan.Id).Name, fan.SystemName);
        });

        Assert.Equal(25, backend.ReadSensors().Count(sensor => sensor.Kind == SensorKind.Temperature));
        Assert.Equal(9, backend.ReadSensors().Count(sensor => sensor.Kind == SensorKind.FanSpeed));
        var demo = backend.CreateDocument(demo: true);
        Assert.Equal(6, demo.Curves.Count);
        Assert.Equal(9, demo.Fans.Count(fan => fan.Enabled && fan.SpeedSensorId is not null));
        Assert.All(demo.Slots, slot => Assert.False(slot.HasData));
        Assert.All(demo.Fans.Where(fan => fan.Enabled), fan => Assert.Contains(demo.Curves, curve => curve.Id == fan.CurveId));
    }

    [Fact]
    public void TachometerUpdatesOncePerSecondAndPumpRunsAtSixtyPercent()
    {
        var a = new SimulatorBackend(seed: 17);
        var b = new SimulatorBackend(seed: 17);
        foreach (var backend in new[] { a, b })
            backend.SetDuty("pump", 60);

        for (var second = 0; second < 4; second++)
        {
            var prior = a.ReadSensors().Single(sensor => sensor.Id == "rpm.pump").Value;
            for (var tick = 0; tick < 3; tick++)
            {
                a.Advance(Tick);
                Assert.Equal((long)second, a.TachometerSequence);
                Assert.Equal(prior, a.ReadSensors().Single(sensor => sensor.Id == "rpm.pump").Value);
            }

            a.Advance(Tick);
            b.Advance(TimeSpan.FromSeconds(1));
            var rpm = a.ReadSensors().Single(sensor => sensor.Id == "rpm.pump").Value!.Value;
            Assert.Equal((long)second + 1, a.TachometerSequence);
            Assert.Equal(rpm, Math.Round(rpm));
            Assert.Equal(rpm, b.ReadSensors().Single(sensor => sensor.Id == "rpm.pump").Value);
            Assert.True(rpm > 0);
        }
    }

    [Fact]
    public void PairingUsesTachResponseAndLeavesTwoHeadersUnpaired()
    {
        var clock = new TestClock();
        var backend = new SimulatorBackend(clock);
        backend.SetDuty("front1", 50);
        var fans = backend.CreateDocument().Fans;
        var operation = new AutoPairing(backend, fans, new Settings());
        var elapsed = 0d;
        while (operation.Progress.Running && elapsed < 270)
        {
            Advance(backend, clock, operation.Tick);
            elapsed += Tick.TotalSeconds;
            Assert.InRange(backend.GetEffectiveDuty("pump"), 60, 100);
        }

        output.WriteLine($"{fans.Count} fans paired in {elapsed} simulated seconds.");
        Assert.True(operation.Succeeded, operation.Error);
        Assert.Equal(100, operation.Progress.Percent);
        Assert.InRange(elapsed, 150, 270);
        Assert.Equal(fans.Count, operation.Progress.Results.Count);
        foreach (var result in operation.Progress.Results)
        {
            var spec = SimulatorBackend.FanSpecifications.Single(fan => fan.Id == result.FanId);
            Assert.Equal(spec.SpeedSensorId, result.SpeedSensorId);
            if (spec.SpeedSensorId is not null)
                Assert.InRange(result.Confidence, .75, 1);
            else
                Assert.Equal(0, result.Confidence);
        }

        Assert.Equal(50, backend.GetDuty("front1"));
        Assert.All(fans.Where(fan => fan.Id != "front1"), fan => Assert.Null(backend.GetDuty(fan.Id)));
    }

    [Fact]
    public void PairingCancellationRestoresOriginalControl()
    {
        var clock = new TestClock();
        var backend = new SimulatorBackend(clock);
        backend.SetDuty("cpu", 53);
        var operation = new AutoPairing(backend, [backend.CreateDocument().Fans[0]], new Settings());
        Advance(backend, clock, operation.Tick);
        Assert.NotEqual(53, backend.GetDuty("cpu"));
        operation.Cancel();
        Assert.False(operation.Succeeded);
        Assert.False(operation.Progress.Running);
        Assert.Equal(53, backend.GetDuty("cpu"));
        Assert.Null(backend.GetDuty("pump"));
    }

    private static Fan[] PairedFans(SimulatorBackend backend, int count)
    {
        var document = backend.CreateDocument();
        return document.Fans.Take(count).Select(fan => fan with
        {
            SpeedSensorId = SimulatorBackend.FanSpecifications.Single(spec => spec.Id == fan.Id).SpeedSensorId
        }).ToArray();
    }

    private static SimulatedFanSpec Direct(SimulatedFanSpec spec) => spec with
    {
        OutputDelaySeconds = 0,
        OutputRampPercentPerSecond = null
    };

    private static void Advance(SimulatorBackend backend, TestClock clock, Action<TimeSpan> tick)
    {
        clock.Advance(Tick);
        backend.Advance(Tick);
        tick(Tick);
    }

    private static void AssertTable(SimulatedFanSpec groundTruth, IReadOnlyList<CalibrationPoint> table, bool rising)
    {
        Assert.Equal(rising ? table.OrderBy(point => point.Duty) : table.OrderByDescending(point => point.Duty), table);
        Assert.True(table.Count >= (groundTruth.Role == FanRole.Pump ? 5 : 11));
        foreach (var point in table)
        {
            var expected = groundTruth.SteadyRpm(point.Duty, rising);
            if (expected == 0)
                Assert.Equal(0, point.Rpm);
            else
                Assert.True(Math.Abs(point.Rpm - expected) / expected <= .03,
                    $"{groundTruth.Name} {rising} at {point.Duty}: measured {point.Rpm} vs expected {expected:F2} RPM.");
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
