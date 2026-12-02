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
        Assert.All(f.Engine.Document.Fans, fan => { Assert.False(fan.Enabled); Assert.Empty(fan.Name); Assert.NotEmpty(fan.SystemName); Assert.Null(fan.SpeedSensorId); });
        Assert.Equal(25, f.Engine.Snapshot.Sensors.Count(x => x.Kind == SensorKind.Temperature));
        Assert.All(f.Engine.Snapshot.Fans, fan => Assert.Equal(FanStatus.Firmware, fan.Status));
        Assert.Equal(6, f.Backend.CreateDocument(demo: true).Curves.Count);
    }

    [Fact]
    public void UpdateIntervalSetsHowOftenSnapshotsArePublishedButHistoryStaysPerSecond()
    {
        using var f = new Fixture();
        void Half(int count)
        {
            for (var i = 0; i < count; i++)
            {
                f.Clock.Now = f.Clock.Now.AddMilliseconds(500);
                f.Engine.Tick(TimeSpan.FromMilliseconds(500));
            }
        }
        Assert.Equal(1000, f.Engine.Document.Settings.UpdateIntervalMilliseconds);
        var start = f.Engine.Snapshot.Sequence;
        Half(4);
        Assert.Equal(start + 2, f.Engine.Snapshot.Sequence);

        f.Engine.Store.Edit(doc => doc with { Settings = doc.Settings with { UpdateIntervalMilliseconds = 500 } });
        Half(1);
        start = f.Engine.Snapshot.Sequence;
        var samples = f.Engine.GetHistory(["temp.cpu.package"]).Series[0].Values.Count;
        Half(4);
        Assert.Equal(start + 4, f.Engine.Snapshot.Sequence);
        Assert.Equal(samples + 2, f.Engine.GetHistory(["temp.cpu.package"]).Series[0].Values.Count);
    }

    [Fact]
    public void GraphReachesItsLowestPointWhenTheInputFallsFarBelowIt()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Directory, "dimm.sensor");
        File.WriteAllText(path, "47");
        f.Engine.Store.Edit(doc => doc with
        {
            CustomSensors = [new FileSensor { Id = "dimm", Name = "DIMM", Path = path }],
            Curves = [new GraphCurve
            {
                Id = "side", Name = "Side exhaust", SourceId = "dimm", Points = [new(45.9, 0), new(46, 20), new(48, 30)],
                Damping = new Damping { HysteresisUp = 1, HysteresisDown = 2, ResponseUp = 1, ResponseDown = 1, IgnoreAtLimits = false }
            }]
        });
        double Output() => f.Engine.Snapshot.Curves.Single(x => x.Id == "side").Output!.Value;
        f.Step(2);
        Assert.Equal(25, Output(), precision: 3);

        // The held 47 °C is less than the 2 °C hysteresis above the lowest point at 45.9 °C.
        File.WriteAllText(path, "38");
        f.Step(5);
        Assert.Equal(0, Output(), precision: 3);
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
    public void ConvertsRpmThroughCalibration()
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
        Assert.Equal(FanStatus.Following, f.Rear().Status);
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
    public void SavedProfileIsWhatUnsavedChangesAreMeasuredAgainst()
    {
        using var f = new Fixture();
        f.Engine.Store.SaveSlot(0);
        f.EditFan(x => x with { Name = "Edited" });
        Assert.True(f.Engine.Store.Current.HasUnsavedChanges);
        Assert.NotEqual("Edited", f.Engine.Store.SavedProfile.Fans.Single(x => x.Id == "rear").Name);
        f.Engine.Store.SaveSlot(0);
        Assert.Equal("Edited", f.Engine.Store.SavedProfile.Fans.Single(x => x.Id == "rear").Name);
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

    [Fact]
    public void DiscoveryKeepsMissingControlsAndDoesNotChangeDraftOrHistoryState()
    {
        using var f = new Fixture();
        f.Engine.Store.SaveSlot(0);
        var backend = new InventorySimulator(f.Backend)
        {
            Detected = [.. f.Backend.Fans.Where(fan => fan.Id != "rear"), new("new.startup", "New startup fan", FanRole.Case)]
        };

        var engine = new ControlEngine(backend, f.Directory, f.Backend.CreateDocument(), f.Clock);
        Assert.Contains(engine.Document.Fans, fan => fan.Id == "rear");
        Assert.Contains(engine.Document.Fans, fan => fan.Id == "new.startup" && !fan.Enabled);
        Assert.False(engine.Document.HasUnsavedChanges);
        Assert.False(engine.Document.CanUndo);

        engine.Store.Edit(doc => doc with
        {
            Fans = doc.Fans.Select(fan => fan.Id == "rear" ? fan with { Name = "Edited" } : fan).ToArray()
        });
        engine.Store.Undo();
        var before = engine.Document.Revision;
        backend.Detected = [.. backend.Detected, new("new.refresh", "New refreshed fan", FanRole.Case)];
        engine.InvalidateSensors();
        Assert.Equal(before + 1, engine.Document.Revision);
        Assert.False(engine.Document.HasUnsavedChanges);
        Assert.False(engine.Document.CanUndo);
        Assert.True(engine.Document.CanRedo);

        engine.Store.Redo();
        Assert.Contains(engine.Document.Fans, fan => fan.Id == "rear" && fan.Name == "Edited");
        Assert.Contains(engine.Document.Fans, fan => fan.Id == "new.refresh");
        engine.LoadSlot(0);
        Assert.False(engine.Document.HasUnsavedChanges);
        Assert.Contains(f.Reopen().Current.Fans, fan => fan.Id == "new.refresh");
    }

    [Fact]
    public void SystemNameMigratesAndFollowsDetectedHardwareWithoutCreatingADraft()
    {
        using var f = new Fixture();
        var rear = f.Engine.FindFan("rear");
        f.Engine.Store.Edit(doc => doc with
        {
            Fans = doc.Fans.Select(fan => fan.Id == rear.Id ? fan with { Name = rear.SystemName, SystemName = "" } : fan).ToArray()
        });
        f.Engine.Store.SaveSlot(0);
        var backend = new InventorySimulator(f.Backend);
        var engine = new ControlEngine(backend, f.Directory, f.Backend.CreateDocument(), f.Clock);
        Assert.Empty(engine.FindFan("rear").Name);
        Assert.Equal(rear.SystemName, engine.FindFan("rear").SystemName);
        Assert.False(engine.Document.HasUnsavedChanges);
        Assert.False(engine.Document.CanUndo);

        backend.Detected = backend.Detected.Select(x => x.Id == "rear" ? x with { Name = "Changed header label" } : x).ToArray();
        engine.InvalidateSensors();
        Assert.Equal("Changed header label", engine.FindFan("rear").DisplayName);
        Assert.False(engine.Document.HasUnsavedChanges);
        Assert.False(engine.Document.CanUndo);

        backend.Detected = backend.Detected.Where(x => x.Id != "rear").ToArray();
        engine.LoadSlot(0);
        engine.InvalidateSensors();
        Assert.Equal("Changed header label", engine.FindFan("rear").SystemName);
        Assert.False(engine.Document.HasUnsavedChanges);

        var changed = engine.UpsertFan(engine.FindFan("rear") with { Name = "  Back fan  ", SystemName = "Untrusted label" });
        var named = changed.Fans.Single(x => x.Id == "rear");
        Assert.Equal("Back fan", named.Name);
        Assert.Equal("Back fan", named.DisplayName);
        Assert.Equal("Changed header label", named.SystemName);
        engine.UpsertFan(named with { Name = "   " });
        Assert.Equal("Changed header label", engine.FindFan("rear").DisplayName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FanControlImportUsesSystemNamesForMatchingButOnlyImportsNicknames(bool provideNickname)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Directory, "fancontrol.json");
        var nickname = provideNickname ? ""","NickName":"  Back fan  " """ : "";
        File.WriteAllText(path, $$$"""
        {"Main":{"Controls":[{"Name":"Rear Exhaust"{{{nickname}}},"Enable":true,"ManualControl":true,"ManualControlValue":50}]}}
        """);
        var (document, report) = FanControlImport.Read(path, f.Engine.Document, f.Engine.RawSensors);
        var fan = document.Fans.Single(item => item.Id == "rear");
        Assert.Equal(provideNickname ? "Back fan" : "", fan.Name);
        Assert.Equal("Rear Exhaust", fan.SystemName);
        Assert.Contains(fan.DisplayName, Assert.Single(report.Imported));
    }

    [Fact]
    public void UnconfiguredEnabledFanReleasesToFirmwareButMissingCurveAndCriticalRemainFailSafe()
    {
        using var f = new Fixture();
        f.EditFan(fan => fan with { Enabled = true, ManualDuty = 65, StepUp = 100 });
        f.Step();
        Assert.Equal(65, f.Backend.GetDuty("rear"));

        f.EditFan(fan => fan with { ManualDuty = null });
        f.Step();
        Assert.Equal(FanStatus.Firmware, f.Rear().Status);
        Assert.Null(f.Backend.GetDuty("rear"));

        f.EditFan(fan => fan with { CurveId = "missing" });
        f.Step();
        Assert.Equal(FanStatus.SensorMissing, f.Rear().Status);
        Assert.Equal(100, f.Backend.GetDuty("rear"));

        f.EditFan(fan => fan with { CurveId = null });
        f.Engine.Store.Edit(doc => doc with
        {
            Settings = doc.Settings with { CriticalRules = [new("temp.cpu.package", 1, true)] }
        });
        f.Step();
        Assert.Equal(FanStatus.Critical, f.Rear().Status);
        Assert.Equal(100, f.Backend.GetDuty("rear"));
        Assert.Equal(FanStatus.Firmware, f.Engine.Snapshot.Fans.Single(fan => fan.Id == "bottom").Status);
        var warning = Assert.Single(f.Engine.Events(100), e => e.Message.StartsWith("Critical temperature reached", StringComparison.Ordinal));
        Assert.EndsWith("°C).", warning.Message);
    }

    [Fact]
    public void MissingSourceKeepsFirmwareWhileSensorsAreStillLoading()
    {
        using var f = new Fixture();
        var backend = new InventorySimulator(f.Backend);
        var engine = new ControlEngine(backend, f.Directory, f.Backend.CreateDocument(), f.Clock);
        void Step()
        {
            f.Clock.Now = f.Clock.Now.AddSeconds(1);
            engine.Tick(TimeSpan.FromSeconds(1));
        }
        FanReading Rear() => engine.Snapshot.Fans.Single(x => x.Id == "rear");
        engine.UpsertFan(engine.FindFan("rear") with { Enabled = true, ManualDuty = 65, StepUp = 100 });
        Step();
        Assert.Equal(65, backend.GetDuty("rear"));

        backend.SensorsPending = true;
        engine.UpsertFan(engine.FindFan("rear") with { ManualDuty = null, CurveId = "missing" });
        Step();
        Assert.Equal(FanStatus.Firmware, Rear().Status);
        Assert.Null(backend.GetDuty("rear"));

        backend.SensorsPending = false;
        Step();
        Assert.Equal(FanStatus.SensorMissing, Rear().Status);
        Assert.Equal(100, backend.GetDuty("rear"));
    }

    [Theory]
    [InlineData("curve", FanStatus.Following)]
    [InlineData("manual", FanStatus.Manual)]
    [InlineData("override", FanStatus.Override)]
    [InlineData("boost", FanStatus.Boost)]
    public void PumpFloorOverridesStopsLimitsOffsetsAvoidRegionsAndSlew(string command, FanStatus status)
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Engine.FindFan("pump").MinDuty);
        f.Engine.Store.Edit(doc => doc with
        {
            Settings = doc.Settings with { PumpMinimumDuty = 71 },
            Curves = [new FlatCurve { Id = "slow", Name = "Slow", Value = 3 }]
        });
        f.Engine.UpsertFan(f.Engine.FindFan("pump") with
        {
            Enabled = true, CurveId = "slow", ManualDuty = command == "manual" ? 2 : null,
            Offset = -6, AvoidRegions = [new(0, 15)], MaxDuty = 40, StartDuty = 80, StopDuty = 74, StepUp = 1
        });
        f.Backend.SetDuty("pump", 15);
        if (command == "override") f.Engine.Override("pump", 2, 10);
        if (command == "boost") f.Engine.Boost(2, 10);
        f.Step();
        var reading = f.Engine.Snapshot.Fans.Single(fan => fan.Id == "pump");
        Assert.Equal(status, reading.Status);
        Assert.Equal(71, reading.Target);
        Assert.Equal(71, f.Backend.GetDuty("pump"));
    }

    [Theory]
    [InlineData(FanRole.Pump, FanRole.Case, true)]
    [InlineData(FanRole.Case, FanRole.Pump, true)]
    [InlineData(FanRole.Case, FanRole.CpuCooler, false)]
    public void UpsertingAcrossPumpRoleClearsCalibrationAndThresholds(FanRole previous, FanRole next, bool cleared)
    {
        using var f = new Fixture();
        f.Engine.UpsertFan(f.Engine.FindFan("pump") with { Role = previous, Enabled = true, ManualDuty = 0, StepDown = 100 });
        f.Engine.UpsertFan(f.Engine.FindFan("pump") with
        {
            Calibration = new Calibration { StartDuty = 70, StopDuty = 50, MinRpm = 400, MaxRpm = 1200 },
            StartDuty = 70, StopDuty = 50
        });
        f.Engine.UpsertFan(f.Engine.FindFan("pump") with { Role = next });
        var fan = f.Engine.FindFan("pump");
        Assert.Equal(cleared, fan.Calibration is null);
        Assert.Equal(cleared ? 0 : 70, fan.StartDuty);
        Assert.Equal(cleared ? 0 : 50, fan.StopDuty);
        Assert.Equal("Pump", fan.DisplayName);
        if (next == FanRole.Case)
        {
            f.Step();
            Assert.Equal(0, f.Backend.GetDuty("pump"));
        }
    }

    private sealed class InventorySimulator(SimulatorBackend backend) : IControlBackend
    {
        public bool Simulated => true;
        public IReadOnlyList<BackendFan> Detected { get; set; } = backend.Fans;
        public IReadOnlyList<BackendFan> Fans => Detected;
        public bool SensorsPending { get; set; }
        public IReadOnlyList<SensorReading> ReadSensors() => backend.ReadSensors();
        public double? GetDuty(string fanId) => backend.Fans.Any(fan => fan.Id == fanId) ? backend.GetDuty(fanId) : null;
        public double GetEffectiveDuty(string fanId) => backend.GetEffectiveDuty(fanId);
        public void SetDuty(string fanId, double? duty) => backend.SetDuty(fanId, duty);
        public void Advance(TimeSpan elapsed) => backend.Advance(elapsed);
        public void Restore() => backend.Restore();
    }

    private sealed class Fixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "fantec-test-" + Guid.NewGuid().ToString("N"));
        public TestClock Clock { get; } = new();
        public SimulatorBackend Backend { get; }
        public ControlEngine Engine { get; }

        public Fixture(bool demo = false)
        {
            Backend = new SimulatorBackend(Clock);
            Engine = new ControlEngine(Backend, Directory, Backend.CreateDocument(demo), Clock, name => name == "game.exe");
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

    [Fact]
    public void ReorderFansKeepsOtherFansInPlaceAndRenumbers()
    {
        using var f = new Fixture();
        var ordered = f.Engine.Document.Fans.OrderBy(x => x.Order).Select(x => x.Id).ToArray();
        Assert.True(ordered.Length >= 4);
        // Swap the 1st and 3rd fan; the 2nd and the rest are not mentioned and keep their places.
        var doc = f.Engine.ReorderFans([ordered[2], ordered[0], "unknown", ordered[2]]);
        var after = doc.Fans.OrderBy(x => x.Order).ToArray();
        Assert.Equal([ordered[2], ordered[1], ordered[0], .. ordered[3..]], after.Select(x => x.Id));
        Assert.Equal(Enumerable.Range(0, after.Length), after.Select(x => x.Order));
        f.Engine.Store.Undo();
        Assert.Equal(ordered, f.Engine.Document.Fans.OrderBy(x => x.Order).Select(x => x.Id));
    }

    [Fact]
    public void ReorderCurvesMovesOnlyTheNamedCurves()
    {
        using var f = new Fixture();
        f.Engine.Store.Edit(doc => doc with
        {
            Curves = [new FlatCurve { Id = "a", Name = "A" }, new FlatCurve { Id = "b", Name = "B" },
                      new FlatCurve { Id = "c", Name = "C" }, new FlatCurve { Id = "d", Name = "D" }]
        });
        var doc = f.Engine.ReorderCurves(["d", "b"]);
        Assert.Equal(["a", "d", "c", "b"], doc.Curves.Select(x => x.Id));
        f.Engine.Store.Undo();
        Assert.Equal(["a", "b", "c", "d"], f.Engine.Document.Curves.Select(x => x.Id));
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 23, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
