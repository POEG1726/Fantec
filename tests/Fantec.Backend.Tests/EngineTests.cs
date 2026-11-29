using Fantec.Contracts;
using Fantec.Core;
using Xunit;

namespace Fantec.Backend.Tests;

public sealed class EngineTests
{
    [Fact]
    public void FreshSimulatorIsUnpairedAndInFirmware()
    {
        using var f = new Fixture();
        Assert.Equal(11, f.Engine.Document.Fans.Count);
        Assert.Equal(4, f.Engine.Document.Slots.Count);
        Assert.Empty(f.Engine.Document.Curves);
        Assert.All(f.Engine.Document.Slots, slot => Assert.False(slot.HasData));
        Assert.All(f.Engine.Document.Fans, fan => { Assert.False(fan.Enabled); Assert.Null(fan.SpeedSensorId); });
        Assert.Equal(25, f.Engine.Snapshot.Sensors.Count(x => x.Kind == SensorKind.Temperature));
        Assert.All(f.Engine.Snapshot.Fans, fan => Assert.Equal(FanStatus.Firmware, fan.Status));
        Assert.Equal(6, f.Backend.CreateDocument(demo: true).Curves.Count);
    }

    [Fact]
    public void AppliesOffsetAvoidClampAndStepInOrderThenReleasesOnPause()
    {
        using var f = new Fixture();
        f.EditFan(fan => fan with
        {
            Enabled = true, ManualDuty = 80, Offset = -25, OffsetMode = OffsetMode.Proportional,
            AvoidRegions = [new(40, 68)], MaxDuty = 61, StepUp = 2, StepDown = 3
        });
        var before = f.Backend.GetEffectiveDuty("rear");
        f.Step();
        var live = f.Rear();
        Assert.Equal(61, live.Target);
        Assert.Equal(Math.Min(before + 2, 61), live.Duty!.Value, precision: 0);
        f.Engine.SetPaused(true);
        Assert.Null(f.Backend.GetDuty("rear"));
        f.Step();
        Assert.Equal(FanStatus.Firmware, f.Rear().Status);
    }

    [Fact]
    public void MissingNestedSensorsFailSafeAndTemperatureOverrideHoldsUntilFiveDegreesLower()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Directory, "temperature.sensor");
        File.WriteAllText(path, "40");
        f.Engine.Store.Edit(doc => doc with
        {
            CustomSensors =
            [
                new FileSensor { Id = "file", Name = "External", Path = path },
                new OffsetSensor { Id = "nested", Name = "Adjusted", SourceId = "file", Offset = 5 },
                new MixSensor { Id = "mix", Name = "Mixed", SourceIds = ["nested", "missing"], AllowMissing = true }
            ],
            Curves = [new LinearCurve { Id = "curve", Name = "Cooling", SourceId = "mix" }],
            Settings = doc.Settings with { CriticalRules = [new("file", 50, true)] }
        });
        f.EditFan(fan => fan with { Enabled = true, CurveId = "curve", StepUp = 100, StepDown = 100 });
        f.Step();
        Assert.Equal(45, f.Engine.Snapshot.Sensors.Single(x => x.Id == "mix").Value);
        Assert.Equal(FanStatus.Following, f.Rear().Status);
        File.WriteAllText(path, "51");
        f.Step();
        Assert.Equal(FanStatus.Critical, f.Rear().Status);
        Assert.Equal(100, f.Rear().Duty);
        File.WriteAllText(path, "47");
        f.Step();
        Assert.Equal(FanStatus.Critical, f.Rear().Status);
        File.WriteAllText(path, "45");
        f.Step();
        Assert.Equal(FanStatus.Following, f.Rear().Status);
        File.WriteAllText(path, "unavailable");
        f.Step();
        Assert.Equal(FanStatus.SensorMissing, f.Rear().Status);
        Assert.Equal(100, f.Rear().Duty);
    }

    [Fact]
    public void DetectsCyclesAcrossCustomSensorsAndFanSync()
    {
        using var f = new Fixture();
        var revision = f.Engine.Document.Revision;
        Assert.Throws<FantecException>(() => f.Engine.Store.Edit(doc => doc with
        {
            CustomSensors =
            [
                new OffsetSensor { Id = "a", Name = "A", SourceId = "b" },
                new TimeAverageSensor { Id = "b", Name = "B", SourceId = "a" }
            ]
        }));
        Assert.Throws<FantecException>(() => f.Engine.Store.Edit(doc => doc with
        {
            Fans = doc.Fans.Select(fan => fan.Id == "rear" ? fan with { CurveId = "mix" } : fan).ToArray(),
            Curves =
            [
                new MixCurve { Id = "mix", Name = "Mix", CurveIds = ["sync"] },
                new SyncCurve { Id = "sync", Name = "Sync", FanId = "rear" }
            ]
        }));
        Assert.Equal(revision, f.Engine.Document.Revision);
    }

    [Fact]
    public void ConvertsRpmThroughCalibrationAndAlertsOnceForAStall()
    {
        using var f = new Fixture();
        var table = new CalibrationPoint[] { new(30, 500), new(50, 900), new(100, 1600) };
        f.Engine.Store.Edit(doc => doc with
        {
            Curves = [new FlatCurve { Id = "rpm", Name = "RPM", Unit = CurveUnit.Rpm, Value = 900 }]
        });
        f.EditFan(fan => fan with
        {
            Enabled = true, SpeedSensorId = "rpm.rear", CurveId = "rpm", StartDuty = 31, StopDuty = 23,
            StepUp = 100, StepDown = 100,
            Calibration = new Calibration { StartDuty = 31, StopDuty = 23, MinRpm = 500, MaxRpm = 1600, Rising = table, Falling = table }
        });
        f.Step();
        Assert.Equal(50, f.Rear().Duty);
        f.Backend.SetFanStalled("rear", true);
        f.Step(9);
        Assert.Equal(FanStatus.Stalled, f.Rear().Status);
        Assert.Equal(100, f.Rear().Duty);
        Assert.Single(f.Engine.Events(100), x => x.Level == EventLevel.Error && x.TargetId == "rear");
    }

    [Fact]
    public void RecoversDraftAndSwapsLastUnsavedAcrossRestart()
    {
        using var f = new Fixture();
        f.Engine.Store.SaveSlot(0);
        f.EditFan(x => x with { Name = "Work in progress" });
        var recovered = f.Reopen();
        Assert.True(recovered.Current.RestoredDraft);
        Assert.Equal("Work in progress", recovered.Current.Fans.Single(x => x.Id == "rear").Name);
        recovered.Discard();
        Assert.NotNull(recovered.Current.LastUnsavedAt);
        recovered.Edit(doc => doc with
        {
            Fans = doc.Fans.Select(x => x.Id == "rear" ? x with { Name = "Second draft" } : x).ToArray()
        });
        recovered.RestoreLastUnsaved();
        Assert.Equal("Work in progress", recovered.Current.Fans.Single(x => x.Id == "rear").Name);
        var next = f.Reopen();
        next.RestoreLastUnsaved();
        Assert.Equal("Second draft", next.Current.Fans.Single(x => x.Id == "rear").Name);
        Assert.True(File.Exists(Path.Combine(f.Directory, "draft.json.bak")));
    }

    [Fact]
    public void RulesRespectPriorityOvernightAndManualSuspension()
    {
        using var f = new Fixture();
        f.Engine.Store.SaveSlot(0);
        f.EditFan(fan => fan with { Name = "Automatic" });
        f.Engine.Store.SaveSlot(1);
        f.Engine.LoadSlot(0);
        f.Engine.Store.Edit(doc => doc with
        {
            Settings = doc.Settings with
            {
                ProfileRules =
                [
                    new() { Id = "automatic", SlotIndex = 1, Priority = 0, ProcessName = "game.exe", From = new(22, 0), To = new(3, 0) },
                    new() { Id = "fallback", SlotIndex = 0, Priority = 10 }
                ]
            }
        });
        f.Step();
        Assert.Equal(0, f.Engine.Document.ActiveSlot);
        Assert.False(f.Engine.Document.HasUnsavedChanges);
        Assert.True(f.Reopen().ProfileRulesSuspended);
        f.Engine.SetPaused(false);
        Assert.False(f.Reopen().ProfileRulesSuspended);
        f.Step();
        Assert.Equal(1, f.Engine.Document.ActiveSlot);
    }

    [Fact]
    public void KeepsTenMinutesOfHistoryAndUsesClockForExpiry()
    {
        using var f = new Fixture();
        f.Engine.Boost(80, 3);
        f.Step();
        Assert.Equal(FanStatus.Boost, f.Rear().Status);
        f.Step(3);
        Assert.Equal(FanStatus.Firmware, f.Rear().Status);
        f.Step(608);
        var history = f.Engine.GetHistory(["temp.cpu.package"]);
        Assert.Equal(600, Assert.Single(history.Series).Values.Count);
        Assert.Equal(f.Clock.GetUtcNow().AddSeconds(-599), history.Start);
    }

    [Fact]
    public void ImportsFanControlGraphAndReportsUnmatchedControls()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Directory, "fancontrol.json");
        File.WriteAllText(path, """
        {"Main":{"FanCurves":[{"Name":"CPU","Points":["30,35","80,100"],"SelectedTempSource":{"Identifier":"temp.cpu.package"}}],
          "Controls":[{"Identifier":"rear","Enable":true,"SelectedFanCurve":{"Name":"CPU"}},{"Identifier":"different-pc"}],
          "DisplayTrayIconTemperature":true}}
        """);
        var (document, report) = FanControlImport.Read(path, f.Engine.Document, f.Engine.RawSensors);
        Assert.Equal(2, report.Imported.Count);
        Assert.Equal(2, report.Skipped.Count);
        f.Engine.Store.Import(document);
        f.Step();
        Assert.Equal(FanStatus.Following, f.Rear().Status);
    }

    private sealed class Fixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "fantec-test-" + Guid.NewGuid().ToString("N"));
        public TestClock Clock { get; } = new();
        public SimulatorBackend Backend { get; }
        public ControlEngine Engine { get; }

        public Fixture()
        {
            Backend = new SimulatorBackend(Clock);
            Engine = new ControlEngine(Backend, Directory, Backend.CreateDocument(), Clock, name => name == "game.exe");
        }

        public DocumentStore Reopen() => new(Directory, Backend.CreateDocument(), Clock);
        public FanReading Rear() => Engine.Snapshot.Fans.Single(x => x.Id == "rear");
        public void EditFan(Func<Fan, Fan> change) => Engine.Store.Edit(doc => doc with
        {
            Fans = doc.Fans.Select(x => x.Id == "rear" ? change(x) : x).ToArray()
        });

        public void Step(int count = 1)
        {
            for (var i = 0; i < count; i++)
            {
                Clock.Now = Clock.Now.AddSeconds(1);
                Engine.Tick(TimeSpan.FromSeconds(1));
            }
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 23, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
