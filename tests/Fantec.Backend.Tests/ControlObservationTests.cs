using System.Runtime.Versioning;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Service;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class ControlObservationTests
{
    [Fact]
    public void TakesOverFromObservedFirmwareDutyAndReportsItSeparately()
    {
        using var f = new Fixture();
        f.Backend.Actual = 56;
        var engine = f.Open(configured: true);
        var first = Assert.Single(engine.Snapshot.Fans);
        Assert.Equal(56, first.Actual);
        Assert.Equal(56, first.Duty);
        f.Step(engine);
        var next = Assert.Single(engine.Snapshot.Fans);
        Assert.Equal(56, next.Actual);
        Assert.Equal(52, next.Duty);

        engine.SetPaused(true);
        f.Step(engine);
        var released = Assert.Single(engine.Snapshot.Fans);
        Assert.Equal(FanStatus.Firmware, released.Status);
        Assert.Equal(56, released.Actual);
        Assert.Null(released.Duty);
    }

    [Fact]
    public void UnverifiedCommandNeverAppearsAsFollowing()
    {
        using var f = new Fixture();
        f.Backend.Actual = 38;
        var engine = f.Open(configured: true);
        f.Backend.Failed = true;
        f.Step(engine);
        var reading = Assert.Single(engine.Snapshot.Fans);
        Assert.Equal(FanStatus.ControlFailed, reading.Status);
        Assert.Equal(38, reading.Actual);
        Assert.Equal(34, reading.Duty);
    }

    [Fact]
    public void RecoverableWriteErrorKeepsThePreviousCommandAndLogsOnce()
    {
        using var f = new Fixture();
        f.Backend.Actual = 52;
        var engine = f.Open(configured: true);
        f.Backend.Reject = true;
        f.Step(engine, 2);
        var reading = Assert.Single(engine.Snapshot.Fans);
        Assert.Equal(52, reading.Duty);
        Assert.Equal(FanStatus.ControlFailed, reading.Status);
        Assert.Single(engine.Events(50), e => e.Message.Contains("Fake bus busy", StringComparison.Ordinal));
        f.Backend.Reject = false;
        f.Step(engine);
        Assert.Equal(FanStatus.Manual, Assert.Single(engine.Snapshot.Fans).Status);
    }

    [Fact]
    public void StallGuardAllowsForOutputLatencyBeforeReportingStoppedRotor()
    {
        using var f = new Fixture();
        f.Backend.Actual = 0;
        f.Backend.Rpm = 0;
        var engine = f.Open(configured: true);
        f.Step(engine, 10);
        Assert.DoesNotContain(engine.Events(50), e => e.Message.Contains("stalled", StringComparison.Ordinal));
        f.Step(engine, 15);
        Assert.Single(engine.Events(50), e => e.Message.Contains("stalled", StringComparison.Ordinal));
    }

    [Fact]
    public void PairsNewKnownFansOnlyDuringDiscoveryAndKeepsExplicitUnpairing()
    {
        using var f = new Fixture();
        f.Backend.Discover = true;
        f.Backend.Rpm = 0;
        f.Backend.Inventory =
        [
            new("case", "Case fan", FanRole.Case, SpeedSensorId: "rpm.case"),
            new("gpu", "GPU fan", FanRole.Gpu, SpeedSensorId: "rpm.gpu"),
            new("duplicate1", "Fan 1", FanRole.Case, SpeedSensorId: "rpm.shared"),
            new("duplicate2", "Fan 2", FanRole.Case, SpeedSensorId: "rpm.shared")
        ];
        var engine = f.Open();
        Assert.Null(engine.FindFan("case").SpeedSensorId);
        Assert.Equal("rpm.gpu", engine.FindFan("gpu").SpeedSensorId);
        Assert.Null(engine.FindFan("duplicate1").SpeedSensorId);
        f.Backend.Rpm = 400;
        f.Step(engine, 2);
        Assert.Equal("rpm.case", engine.FindFan("case").SpeedSensorId);
        Assert.False(engine.Document.CanUndo);
        Assert.False(engine.Document.HasUnsavedChanges);

        engine.UpsertFan(engine.FindFan("case") with { SpeedSensorId = null });
        f.Step(engine);
        Assert.Null(engine.FindFan("case").SpeedSensorId);
        Assert.Null(f.Open().FindFan("case").SpeedSensorId);
        engine.Store.Import(new Document());
        Assert.Null(f.Open().FindFan("case").SpeedSensorId);
    }

    [Fact]
    public void DiscoveryDoesNotPairWhenTheTachFirstSpinsAfterTheWindow()
    {
        using var f = new Fixture();
        f.Backend.Discover = true;
        f.Backend.Rpm = 0;
        var engine = f.Open();
        f.Step(engine, 6);
        f.Backend.Rpm = 600;
        f.Step(engine);
        Assert.Null(engine.FindFan("case").SpeedSensorId);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void KeepsTransitiveSensorInputsAndConnectedClientsAtFullRate()
    {
        var document = new Document
        {
            Fans = [new Fan { Id = "active", Name = "", Enabled = true, CurveId = "curve", SpeedSensorId = "tach" }],
            Curves = [new LinearCurve { Id = "curve", Name = "Curve", SourceId = "average" }],
            CustomSensors =
            [
                new TimeAverageSensor { Id = "average", Name = "Average", SourceId = "mix" },
                new MixSensor { Id = "mix", Name = "Mix", SourceIds = ["cpu", "gpu"] }
            ],
            Settings = new Settings
            {
                PinnedSensors = ["pinned"], CriticalRules = [new("critical", 75, true), new("off", 75, false)],
                TrayIcons = [new("tray", "tray-tile", "")], DisabledSources = ["Storage"],
                StorageIntervalSeconds = 45
            }
        };
        var idle = HardwarePollingPolicy.For(document, fullRate: false);
        Assert.Equal(["active", "average", "cpu", "critical", "gpu", "mix", "pinned", "tach", "tray-tile"], Assert.IsType<string[]>(idle.FastSensorIds));
        Assert.Equal(["Storage"], idle.DisabledGroups);
        Assert.Equal(45, idle.StorageIntervalSeconds);
        Assert.Null(HardwarePollingPolicy.For(document, fullRate: true).FastSensorIds);
        Assert.Equal(["active"], HardwarePollingPolicy.RetainControls(document));
        Assert.Empty(HardwarePollingPolicy.RetainControls(document with
        {
            Settings = document.Settings with { StartupDelaySeconds = 5 }
        }));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "fantec-observation-" + Guid.NewGuid().ToString("N"));
        private readonly Clock clock = new();
        public TestBackend Backend { get; } = new();

        public ControlEngine Open(bool configured = false) => new(Backend, directory, new Document
        {
            Fans = configured ? [new Fan
            {
                Id = "case", Name = "Case fan", Role = FanRole.Case, Enabled = true,
                SpeedSensorId = "rpm.case", ManualDuty = 30, StepUp = 100
            }] : []
        }, clock);

        public void Step(ControlEngine engine, int seconds = 1)
        {
            for (var i = 0; i < seconds; i++)
            {
                clock.Now = clock.Now.AddSeconds(1);
                engine.Tick(TimeSpan.FromSeconds(1));
            }
        }

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestBackend : IControlBackend
    {
        private double? duty;
        public bool Simulated => true;
        public bool Discover { get; set; }
        public bool PairOnDiscovery => Discover;
        public double Actual { get; set; } = 40;
        public double Rpm { get; set; } = 900;
        public bool Failed { get; set; }
        public bool Reject { get; set; }
        public IReadOnlyList<BackendFan> Inventory { get; set; } =
            [new("case", "Case fan", FanRole.Case, SpeedSensorId: "rpm.case",
                OutputDelaySeconds: 4.5, OutputRampPercentPerSecond: 5)];
        public IReadOnlyList<BackendFan> Fans => Inventory;
        public IReadOnlyList<SensorReading> ReadSensors() => Inventory.Select(fan => fan.SpeedSensorId).OfType<string>().Distinct()
            .Select(id => new SensorReading
            {
                Id = id, Name = id, Group = "Motherboard", Kind = SensorKind.FanSpeed, Value = Rpm
            }).ToArray();
        public double? GetActualDuty(string fanId) => Actual;
        public double GetEffectiveDuty(string fanId) => 30;
        public double? GetDuty(string fanId) => duty;
        public bool ControlFailed(string fanId) => Failed;
        public void SetDuty(string fanId, double? value)
        {
            if (Reject) throw new FanControlException("Fake bus busy.");
            duty = value;
        }
        public void Advance(TimeSpan elapsed) { }
        public void Restore() => duty = null;
    }
}

