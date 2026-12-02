using System.Buffers.Binary;
using System.Diagnostics;
using Fantec.Contracts;
using Xunit;
using Xunit.Abstractions;

namespace Fantec.Bios.Tests;

public sealed class HwmSetupDataTests(ITestOutputHelper output)
{
    private static readonly LinearCurve Linear = new()
    {
        Id = "curve", Name = "CPU", SourceId = "temp.cpu.package",
        MinTemperature = 30, MaxTemperature = 80, MinValue = 20, MaxValue = 90
    };

    [Fact]
    public void ExposesTwoOfflineTargetsWithExactTitlesAndEightSharedHeaders()
    {
        var targets = HwmSetupData.GetTargets();
        Assert.Equal(
            ["MSI MPG B850M EDGE TI MAX WIFI (MS-7E92), BIOS 1.A33",
             "MSI MPG B850M EDGE TI MAX WIFI (MS-7E92), BIOS 5.A12 (board version 5.0)"],
            targets.Select(target => target.DisplayName));
        Assert.Equal(["msi-7e92-1a33", "msi-7e92-5a12"], targets.Select(target => target.Id));
        Assert.Equal(["1.A33", "5.A12"], targets.Select(target => target.BiosVersion));
        Assert.Null(targets[0].BoardVersion);
        Assert.Equal("5.0", targets[1].BoardVersion);
        Assert.Same(targets[0].Headers, targets[1].Headers);
        Assert.Equal(8, targets[0].Headers.Count);
        Assert.All(targets[0].Headers, header => Assert.Equal(["CPU Core", "System", "MOS", "Chipset A"], header.Sources));
        var json = FantecJsonContext.Element(targets);
        Assert.False(json[0].TryGetProperty("boardVersion", out _));
        Assert.Equal("5.0", json[1].GetProperty("boardVersion").GetString());
        Assert.False(json[1].TryGetProperty("displayName", out _));
        var plan = HwmSetupData.Plan(targets[0].Id, DocumentWith(Linear), [CpuAssignment()], null);
        Assert.Null(plan.PatchedBase64);
        var header = Assert.Single(plan.Headers);
        Assert.Null(header.Refusal);
        Assert.Equal(4, header.Points.Count);
        Assert.InRange(header.MaxError, 0, 0.01);
        Assert.All(header.Changes, change => Assert.Null(change.OldValue));
    }

    [Fact]
    public void GeneratesIdenticalPlansForBothTargetsExceptForTargetId()
    {
        var original = Base(mode: 0);
        original[85] = 1; // PUMP Fan 1 DC mode
        original[87] = 4; // PUMP Fan 1 active points
        original[96] = 100; // PUMP Fan 1 critical temperature
        var data = Convert.ToBase64String(original);
        BiosAssignment[] assignments = [CpuAssignment(), new("pump-fan-1", "fan", "CPU Core")];
        var doc = DocumentWith(Linear);
        var first = HwmSetupData.Plan(HwmSetupData.TargetId, doc, assignments, data);
        var second = HwmSetupData.Plan("MSI-7E92-5A12", doc, assignments, data);
        Assert.Equal(HwmSetupData.TargetId, first.TargetId);
        Assert.Equal(HwmSetupData.TargetId5A12, second.TargetId);
        Assert.All(second.Headers, header => Assert.Null(header.Refusal));
        Assert.Equal(FantecJsonContext.Element(first).GetRawText(),
            FantecJsonContext.Element(second with { TargetId = first.TargetId }).GetRawText());
    }

    [Fact]
    public void RefusesAnUnlistedBiosExportVersion()
    {
        var error = Assert.Throws<FantecException>(() =>
            HwmSetupData.Plan("msi-7e92-5a13", DocumentWith(Linear), [CpuAssignment()], null));
        Assert.Equal(ErrorCode.NotFound, error.Code);
    }

    [Theory]
    [InlineData(0, 11, 20, 29, 37)]
    [InlineData(1, 79, 88, 98, 108)]
    [InlineData(2, 199, 208, 218, 228)]
    [InlineData(3, 271, 280, 290, 300)]
    [InlineData(4, 319, 328, 338, 348)]
    [InlineData(5, 367, 376, 386, 396)]
    [InlineData(6, 415, 424, 434, 444)]
    [InlineData(7, 631, 640, 650, 660)]
    public void WritesOnlyTheFourPointFieldsForRandomBuffers(int headerIndex, int smart, int temp, int duty, int voltage)
    {
        var random = new Random(headerIndex);
        for (var iteration = 0; iteration < 32; iteration++)
        {
            var mode = iteration % 2;
            var original = new byte[HwmSetupData.Size];
            random.NextBytes(original);
            original[smart + 6] = (byte)mode;
            original[smart + 8] = 4;
            original[temp + 8] = (byte)random.Next(80, 101);
            var target = HwmSetupData.GetTargets()[iteration % 2];
            var value = random.NextDouble() * 100;
            var curve = new FlatCurve { Id = "curve", Name = "Flat", Value = value };
            var plan = HwmSetupData.Plan(target.Id, DocumentWith(curve),
                [new(target.Headers[headerIndex].Id, "fan", "MOS")], Convert.ToBase64String(original));
            var header = Assert.Single(plan.Headers);
            Assert.Null(header.Refusal);
            var patched = Assert.IsType<byte[]>(Convert.FromBase64String(plan.PatchedBase64!));
            Assert.Equal(1, patched[smart]);
            Assert.Equal(3U, BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(smart + 1, 4)));
            for (var position = 0; position < original.Length; position++)
            {
                var allowed = position >= smart && position < smart + 5 ||
                    position >= temp && position < temp + 4 ||
                    position >= duty && position < duty + 4 ||
                    mode == 1 && position >= voltage && position < voltage + 8;
                if (!allowed)
                    Assert.Equal(original[position], patched[position]);
                Assert.Equal(original[position] != patched[position],
                    header.Changes.Any(change => change.Offset <= position && position < change.Offset + change.Size &&
                        ByteAt(change.OldValue!.Value, position - change.Offset) != ByteAt(change.NewValue, position - change.Offset)));
            }
            Assert.Equal(4, header.Points.Count);
            Assert.True(patched.Skip(temp).Take(4).SequenceEqual(patched.Skip(temp).Take(4).Distinct().Order()));
            for (var point = 0; point < 4; point++)
            {
                Assert.InRange(Math.Abs(value - patched[duty + point]), 0, 4);
                if (point > 0)
                    Assert.True(patched[duty + point] > patched[duty + point - 1]);
                if (mode == 1)
                    Assert.Equal(patched[duty + point] * 12,
                        BinaryPrimitives.ReadUInt16LittleEndian(patched.AsSpan(voltage + point * 2, 2)));
            }
        }
    }

    [Fact]
    public void FitsAboveRoundedRequestsAndReportsOvershootAtSubDegreeGraphBreaks()
    {
        double[] temperatures = [0, 29.5, 42.25, 50.75, 64.5, 83.25, 100];
        double[] values = [20.15, 20.15, 30.5, 62.25, 71, 100, 100];
        var points = temperatures.Zip(values, (t, v) => new CurvePoint(t, v)).ToArray();
        var graph = new GraphCurve { Id = "curve", Name = "Graph", SourceId = "CPU Core", Points = points };
        var header = Plan(graph);
        Assert.Null(header.Refusal);
        Assert.InRange(header.MaxError, 0.1, 15);
        var temperaturesToCheck = temperatures.Concat(header.Points.Select(point => point.Temperature)).Distinct();
        var error = temperaturesToCheck.Max(t => Interpolate(header.Points, t) - Interpolate(points, t));
        Assert.Equal(error, header.MaxError, 7);
        Assert.All(temperaturesToCheck, t =>
            Assert.True(Interpolate(header.Points, t) >= Math.Ceiling(Interpolate(points, t)) - 1e-9, $"At {t} °C"));
    }

    [Fact]
    public void AppliesPumpFloorAndUsesDisplayNameInWarnings()
    {
        var doc = DocumentWith(new FlatCurve { Id = "curve", Name = "Quiet", Value = 32 });
        doc = doc with
        {
            Fans = [doc.Fans[0] with { Name = "", SystemName = "Loop pump", Role = FanRole.Pump, MaxDuty = 50 }],
            Settings = doc.Settings with { PumpMinimumDuty = 61.4 }
        };
        var header = Assert.Single(HwmSetupData.Plan(HwmSetupData.TargetId, doc, [CpuAssignment()], null).Headers);
        Assert.Null(header.Refusal);
        Assert.Equal([62, 63, 64, 65], header.Points.Select(point => point.Value));
        Assert.Equal(3.6, header.MaxError, 8);
        Assert.All(header.Warnings, warning => Assert.Contains("Loop pump", warning));
    }

    [Fact]
    public void WarnsAboutUnavoidableShortfallWithPeakAndTemperatureRange()
    {
        var original = Base(mode: 0);
        original[28] = 60;
        var result = HwmSetupData.Plan(HwmSetupData.TargetId,
            DocumentWith(new FlatCurve { Id = "curve", Name = "Full", Value = 100 }),
            [CpuAssignment()], Convert.ToBase64String(original));
        var header = Assert.Single(result.Headers);
        Assert.Null(header.Refusal);
        Assert.Equal([97, 98, 99, 100], header.Points.Select(point => point.Value));
        Assert.Equal(0, header.MaxError);
        var warning = Assert.Single(header.Warnings, w => w.Contains("shortfall", StringComparison.Ordinal));
        Assert.Contains("3 percentage points", warning);
        Assert.Contains("0–3 °C", warning);
    }

    [Fact]
    public void MatchesBruteForceOnRandomSmallGrids()
    {
        var random = new Random(7192);
        for (var trial = 0; trial < 51; trial++)
        {
            var highestTemperature = trial == 0 ? 7 : random.Next(4, 8);
            var highestDuty = trial == 0 ? 8 : random.Next(4, 9);
            IEnumerable<CurvePoint> requested = trial == 0
                ? [new(0, 0), new(0.6, 5.7), new(2.4, 7.5), new(4, 0), new(100, 0)]
                : Enumerable.Range(0, 6).Select(point => new CurvePoint(
                point is 0 ? 0 : point is 5 ? 100 : point + random.Next(1, 4) / 4d,
                random.Next(0, highestDuty * 4 + 1) / 4d));
            var shape = CurveShape.FromPoints(requested);
            var fit = FourPointFit.Fit(shape, highestTemperature, highestDuty);
            var samples = shape.Breaks.ToArray();
            var optimum = (Shortfall: double.PositiveInfinity, Overshoot: double.PositiveInfinity);
            foreach (var temperatures in Choices(highestTemperature))
            foreach (var duties in Choices(highestDuty))
            {
                var candidate = temperatures.Zip(duties, (t, d) => new CurvePoint(t, d)).ToArray();
                var score = Score(candidate, samples, shape);
                if (score.Shortfall < optimum.Shortfall - 1e-9 ||
                    Math.Abs(score.Shortfall - optimum.Shortfall) <= 1e-9 && score.Overshoot < optimum.Overshoot)
                    optimum = score;
            }

            var result = Score(fit.Points, samples, shape);
            Assert.Equal(optimum.Shortfall, result.Shortfall, 8);
            Assert.Equal(optimum.Overshoot, result.Overshoot, 8);
            Assert.Equal(result.Overshoot, fit.Overshoot, 8);
            Assert.Equal(result.Shortfall, fit.Shortfalls.Select(range => range.Size).DefaultIfEmpty().Max(), 8);
        }

        static IEnumerable<int[]> Choices(int maximum)
        {
            for (var a = 0; a <= maximum - 3; a++)
            for (var b = a + 1; b <= maximum - 2; b++)
            for (var c = b + 1; c <= maximum - 1; c++)
            for (var d = c + 1; d <= maximum; d++)
                yield return [a, b, c, d];
        }

        static (double Shortfall, double Overshoot) Score(CurvePoint[] fit, double[] samples, CurveShape request)
        {
            var shortfall = 0d;
            var overshoot = 0d;
            foreach (var temperature in samples.Concat(fit.Select(knot => knot.Temperature)))
            {
                var value = request.At(temperature);
                var actual = Interpolate(fit, temperature);
                shortfall = Math.Max(shortfall, Math.Ceiling(value) - actual);
                overshoot = Math.Max(overshoot, actual - value);
            }
            return (shortfall, overshoot);
        }
    }

    [Theory]
    [InlineData(21, false)]
    [InlineData(201, true)]
    public void TimesTheFullHeaderPlan(int pointCount, bool noisy)
    {
        var random = new Random(7192);
        var graph = new GraphCurve
        {
            Id = "curve", Name = "Case", SourceId = "CPU Core",
            Points = Enumerable.Range(0, pointCount).Select(i =>
            {
                var temperature = 100d * i / (pointCount - 1);
                var noise = noisy ? random.NextDouble() * 30 - 15 : Math.Sin(temperature * 0.14) * 5;
                return new CurvePoint(temperature, Math.Clamp(16 + temperature * 0.82 + noise, 0, 100));
            }).ToArray()
        };
        var document = DocumentWith(graph);
        var assignments = new[] { CpuAssignment() };
        _ = HwmSetupData.Plan(HwmSetupData.TargetId, document, assignments, null);
        var milliseconds = new double[5];
        for (var i = 0; i < milliseconds.Length; i++)
        {
            var started = Stopwatch.GetTimestamp();
            var result = HwmSetupData.Plan(HwmSetupData.TargetId, document, assignments, null);
            milliseconds[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Assert.Null(Assert.Single(result.Headers).Refusal);
        }
        Array.Sort(milliseconds);
        output.WriteLine($"{pointCount}-point header plan median {milliseconds[2]:0.00} ms, maximum {milliseconds[^1]:0.00} ms.");
#if !DEBUG
        Assert.True(milliseconds[2] < 100, $"Median header plan took {milliseconds[2]:0.0} ms.");
#endif
    }

    [Fact]
    public void MixLeavesOutInputsOnAnotherSource()
    {
        var flat = new FlatCurve { Id = "flat", Name = "Floor", Value = 45 };
        var source = Linear with { Id = "source" };
        var nested = new MixCurve { Id = "nested", Name = "Nested", Function = MixFunction.Min, CurveIds = ["source", "flat"] };
        var mix = new MixCurve { Id = "curve", Name = "Mixed", Function = MixFunction.Max, CurveIds = ["nested", "source"] };
        var header = Plan(mix, source, flat, nested);
        Assert.Null(header.Refusal);
        Assert.Empty(LeftOut(header));
        // The System curve is left out of both mixes; only the flat floor would remain, so the fan is refused.
        header = Plan(mix, source with { SourceId = "temp.board.system" }, flat, nested);
        Assert.Contains("'temp.board.system' uses System, not CPU Core", header.Refusal);
        Assert.Contains("cycle", Plan(mix with { CurveIds = ["curve"] }).Refusal);
    }

    [Fact]
    public void ExportsTheReadablePartOfThisPcsCpuAndMemoryMix()
    {
        SensorReading[] sensors =
        [
            new() { Id = "/amdcpu/0/temperature/2", Name = "Core (Tctl/Tdie)", Group = "CPU" },
            new() { Id = "/ram/0/temperature/0", Name = "DIMM #1", Group = "Memory" },
            new() { Id = "/ram/0/temperature/1", Name = "DIMM #2", Group = "Memory" }
        ];
        CustomSensor[] custom =
        [
            new TimeAverageSensor { Id = "cpu-avg", Name = "CPU Tctl 5 s average", SourceId = "/amdcpu/0/temperature/2", Seconds = 5 },
            new MixSensor { Id = "dimm-max", Name = "DIMM max", SourceIds = ["/ram/0/temperature/0", "/ram/0/temperature/1"] }
        ];
        var cpu = new GraphCurve
        {
            Id = "cpu", Name = "CPU", SourceId = "cpu-avg", Points = [new(40, 25), new(60, 40), new(75, 70), new(85, 100)]
        };
        var memory = new GraphCurve
        {
            Id = "cpu-dimm", Name = "CPU fans for memory", SourceId = "dimm-max", Points = [new(30, 30), new(50, 60), new(70, 100)]
        };
        var mix = new MixCurve { Id = "cpu-fan", Name = "CPU fans", Function = MixFunction.Max, CurveIds = ["cpu", "cpu-dimm"] };
        var doc = new Document
        {
            Fans = [BoardFan(0, "CPU Fan") with { Name = "CPU Fans", CurveId = "cpu-fan" }],
            Curves = [cpu, memory, mix],
            CustomSensors = custom
        };
        var header = Assert.Single(HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null, sensors).Headers);
        Assert.Null(header.Refusal);
        Assert.Equal("CPU Core", header.Source);
        Assert.Equal("For 'CPU Fans', 'CPU fans for memory' is left out: 'DIMM max' has no BIOS temperature source.",
            Assert.Single(LeftOut(header)));
        var alone = Assert.Single(HwmSetupData.Plan(HwmSetupData.TargetId,
            doc with { Fans = [doc.Fans[0] with { CurveId = "cpu" }] }, null, null, sensors).Headers);
        Assert.Equal(4, header.Points.Count);
        Assert.Equal(alone.Points, header.Points);
    }

    [Fact]
    public void MixWithNoReadableInputFollowsTheNearestSource()
    {
        // The BIOS reads neither sensor, so the curve follows the board sensor that reads nearest the first one now.
        SensorReading[] sensors =
        [
            new() { Id = "/ram/0/temperature/0", Name = "DIMM #1", Group = "Memory", Value = 41 },
            new() { Id = "/gpu-nvidia/0/temperature/0", Name = "GPU Core", Group = "GPU", Value = 60 },
            new() { Id = "/lpc/nct6687dr/0/temperature/0", Name = "CPU Core", Group = "Motherboard", Value = 50 },
            new() { Id = "/lpc/nct6687dr/0/temperature/1", Name = "System", Group = "Motherboard", Value = 35 },
            new() { Id = "/lpc/nct6687dr/0/temperature/2", Name = "VRM MOS", Group = "Motherboard", Value = 44 },
            new() { Id = "/lpc/nct6687dr/0/temperature/3", Name = "Chipset", Group = "Motherboard", Value = 55 }
        ];
        var mix = new MixCurve { Id = "curve", Name = "Mixed", Function = MixFunction.Max, CurveIds = ["dimm", "gpu"] };
        var doc = new Document
        {
            Fans = [BoardFan(0, "CPU Fan")],
            Curves = [mix, Linear with { Id = "dimm", SourceId = "/ram/0/temperature/0" }, Linear with { Id = "gpu", SourceId = "/gpu-nvidia/0/temperature/0" }]
        };
        var header = Assert.Single(HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null, sensors).Headers);
        Assert.Null(header.Refusal);
        Assert.Equal("MOS", header.Source);
        Assert.Equal(4, header.Points.Count);
        Assert.Equal(
            ["For 'CPU Fan', 'CPU' follows MOS in the BIOS: 'DIMM #1' has no BIOS temperature source.",
             "For 'CPU Fan', 'CPU' follows MOS in the BIOS: 'GPU Core' has no BIOS temperature source."],
            header.Warnings.Where(w => w.Contains(" follows ", StringComparison.Ordinal)));
    }

    [Fact]
    public void MixKeepsAFlatInputBesideACpuCurve()
    {
        var flat = new FlatCurve { Id = "flat", Name = "Floor", Value = 50 };
        var mix = new MixCurve { Id = "curve", Name = "Mixed", Function = MixFunction.Max, CurveIds = ["source", "flat"] };
        var header = Plan(mix, Linear with { Id = "source" }, flat);
        Assert.Null(header.Refusal);
        Assert.Empty(LeftOut(header));
        Assert.All(header.Points, point => Assert.True(point.Value >= 50));
        Assert.True(header.Points[^1].Value >= 90);
    }

    [Fact]
    public void AutomaticPlanPicksTheSourceMostInputsUse()
    {
        var mix = new MixCurve { Id = "curve", Name = "Mixed", Function = MixFunction.Max, CurveIds = ["cpu", "system-1", "system-2"] };
        var doc = new Document
        {
            Fans = [BoardFan(3, "System Fan #1")],
            Curves =
            [
                mix, Linear with { Id = "cpu", Name = "Processor" },
                Linear with { Id = "system-1", Name = "Case 1", SourceId = "temp.board.system" },
                Linear with { Id = "system-2", Name = "Case 2", SourceId = "temp.board.system", MaxValue = 70 }
            ]
        };
        var header = Assert.Single(HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null).Headers);
        Assert.Null(header.Refusal);
        Assert.Equal("System", header.Source);
        Assert.Equal("For 'System Fan #1', 'Processor' is left out: 'temp.cpu.package' uses CPU Core, not System.",
            Assert.Single(LeftOut(header)));
    }

    [Fact]
    public void RefusesUnsupportedCurvesAndSource()
    {
        Assert.Contains("RPM", Plan(Linear with { Unit = CurveUnit.Rpm }).Refusal);
        Assert.Contains("cannot represent", Plan(new AutoCurve { Id = "curve", Name = "Auto" }).Refusal);
        Assert.Contains("cannot represent", Plan(new TriggerCurve { Id = "curve", Name = "Trigger" }).Refusal);
        Assert.Contains("cannot represent", Plan(new SyncCurve { Id = "curve", Name = "Sync" }).Refusal);
        Assert.Contains("uses System, not CPU Core", Plan(Linear with { SourceId = "temp.board.system" }).Refusal);
        // A sensor the BIOS cannot read at all follows the assigned source instead.
        var gpu = Plan(Linear with { SourceId = "temp.gpu.core" });
        Assert.Null(gpu.Refusal);
        Assert.Contains(gpu.Warnings, w => w.Contains("follows CPU Core in the BIOS", StringComparison.Ordinal));
    }

    [Fact]
    public void RefusesDifferentLevelSelectAndLeavesEntireBufferIntact()
    {
        var original = Base(mode: 0);
        original[19] = 5;
        var result = HwmSetupData.Plan(HwmSetupData.TargetId, DocumentWith(Linear), [CpuAssignment()],
            Convert.ToBase64String(original));
        Assert.Contains("level select", Assert.Single(result.Headers).Refusal);
        Assert.Equal(Convert.ToBase64String(original), result.PatchedBase64);
    }

    [Fact]
    public void RefusesBothDuplicateAssignmentsAndBadBuffers()
    {
        var original = Convert.ToBase64String(Base(mode: 0));
        var result = HwmSetupData.Plan(HwmSetupData.TargetId, DocumentWith(Linear), [CpuAssignment(), CpuAssignment()], original);
        Assert.All(result.Headers, header => Assert.Contains("only once", header.Refusal));
        Assert.Equal(original, result.PatchedBase64);
        var ex = Assert.Throws<FantecException>(() =>
            HwmSetupData.Plan(HwmSetupData.TargetId, DocumentWith(Linear), [CpuAssignment()], "abc"));
        Assert.Equal(ErrorCode.Invalid, ex.Code);
        ex = Assert.Throws<FantecException>(() =>
            HwmSetupData.Plan(HwmSetupData.TargetId, DocumentWith(Linear), [CpuAssignment()], Convert.ToBase64String(new byte[1])));
        Assert.Equal(ErrorCode.Invalid, ex.Code);
    }

    [Fact]
    public void AutomaticPlanMapsBoardFansToTheirHeaders()
    {
        var doc = new Document
        {
            Fans =
            [
                BoardFan(0, "CPU Fan") with { Name = "Front" },
                BoardFan(1, "Pump Fan") with { CurveId = null, ManualDuty = 60 },
                BoardFan(2, "Chipset Fan"),
                BoardFan(3, "System Fan #1"),
                BoardFan(4, "System Fan #2") with { CurveId = null },
                BoardFan(7, "System Fan #5"),
                BoardFan(9, "EZ-Connect Fan") with { Enabled = false },
                new Fan { Id = "/gpu-nvidia/0/control/0", Name = "", SystemName = "System Fan #4", Enabled = true, CurveId = "curve" }
            ],
            Curves = [Linear]
        };
        var plan = HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null);
        Assert.Equal(["cpu-fan-1", "pump-fan-1", "system-fan-1"], plan.Headers.Select(header => header.HeaderId));
        Assert.Equal(["/lpc/nct6687dr/0/control/0", "/lpc/nct6687dr/0/control/1", "/lpc/nct6687dr/0/control/3"],
            plan.Headers.Select(header => header.FanId));
        Assert.All(plan.Headers, header => Assert.Null(header.Refusal));
        Assert.All(plan.Headers, header => Assert.Equal("CPU Core", header.Source));
    }

    [Fact]
    public void AutomaticPlanTakesTheSourceFromTheCurve()
    {
        var graph = new GraphCurve
        {
            Id = "graph", Name = "Graph", SourceId = "/amdcpu/0/temperature/2",
            Points = [new(30, 20), new(60, 50), new(80, 90)]
        };
        var system = Linear with { Id = "system", SourceId = "temp.board.system" };
        var gpu = Linear with { Id = "gpu", SourceId = "/gpu-nvidia/0/temperature/0" };
        var mixed = new MixCurve { Id = "mixed", Name = "Mixed", Function = MixFunction.Max, CurveIds = ["graph", "system"] };
        var flat = new FlatCurve { Id = "flat", Name = "Flat", Value = 40 };
        var doc = new Document
        {
            Fans =
            [
                BoardFan(0, "CPU Fan") with { CurveId = "graph" },
                BoardFan(3, "System Fan #1") with { CurveId = "system" },
                BoardFan(4, "System Fan #2") with { CurveId = "gpu" },
                BoardFan(5, "System Fan #3") with { CurveId = "mixed" },
                BoardFan(6, "System Fan #4") with { CurveId = "flat" }
            ],
            Curves = [graph, system, gpu, mixed, flat]
        };
        SensorReading[] sensors =
        [
            new() { Id = "/amdcpu/0/temperature/2", Name = "CPU Core", Group = "CPU" },
            new() { Id = "/gpu-nvidia/0/temperature/0", Name = "GPU Core", Group = "GPU" }
        ];
        var plans = HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null, sensors).Headers
            .ToDictionary(header => header.HeaderId);
        Assert.Null(plans["cpu-fan-1"].Refusal);
        Assert.Equal("CPU Core", plans["cpu-fan-1"].Source);
        Assert.Null(plans["system-fan-1"].Refusal);
        Assert.Equal("System", plans["system-fan-1"].Source);
        // Without readings to compare, an unreadable sensor follows the header's default source.
        Assert.Null(plans["system-fan-2"].Refusal);
        Assert.Contains(plans["system-fan-2"].Warnings, w => w.Contains("'GPU Core' has no BIOS temperature source", StringComparison.Ordinal));
        // One input on each source: the first one wins and the other is left out.
        Assert.Null(plans["system-fan-3"].Refusal);
        Assert.Equal("CPU Core", plans["system-fan-3"].Source);
        Assert.Contains("uses System, not CPU Core", Assert.Single(LeftOut(plans["system-fan-3"])));
        Assert.Null(plans["system-fan-4"].Refusal);
        Assert.Equal("CPU Core", plans["system-fan-4"].Source);
    }

    [Fact]
    public void AutomaticPlanKnowsThisBoardsSensorNamesAndTimeAverages()
    {
        // Sensor ids and names as this MS-7E92 reports them.
        SensorReading[] sensors =
        [
            new() { Id = "/lpc/nct6687dr/0/temperature/0", Name = "CPU Core", Group = "Motherboard" },
            new() { Id = "/lpc/nct6687dr/0/temperature/1", Name = "System", Group = "Motherboard" },
            new() { Id = "/lpc/nct6687dr/0/temperature/2", Name = "VRM MOS", Group = "Motherboard" },
            new() { Id = "/lpc/nct6687dr/0/temperature/3", Name = "Chipset", Group = "Motherboard" },
            new() { Id = "/amdcpu/0/temperature/2", Name = "Core (Tctl/Tdie)", Group = "CPU" },
            new() { Id = "/ram/0/temperature/0", Name = "DIMM #1", Group = "Memory" }
        ];
        CustomSensor[] custom =
        [
            new TimeAverageSensor { Id = "cpu-avg", Name = "CPU Tctl 5 s average", SourceId = "/amdcpu/0/temperature/2", Seconds = 5 },
            new OffsetSensor { Id = "cpu-offset", Name = "CPU offset", SourceId = "/amdcpu/0/temperature/2", Offset = 5 }
        ];
        Curve On(string id, string sourceId) => Linear with { Id = id, SourceId = sourceId };
        var doc = new Document
        {
            Fans =
            [
                BoardFan(0, "CPU Fan") with { CurveId = "tctl" },
                BoardFan(1, "Pump Fan") with { CurveId = "board-cpu" },
                BoardFan(3, "System Fan #1") with { CurveId = "system" },
                BoardFan(4, "System Fan #2") with { CurveId = "mos" },
                BoardFan(5, "System Fan #3") with { CurveId = "average" },
                BoardFan(6, "System Fan #4") with { CurveId = "dimm" },
                BoardFan(9, "EZ-Connect Fan") with { CurveId = "chipset" }
            ],
            Curves =
            [
                On("tctl", "/amdcpu/0/temperature/2"), On("board-cpu", "/lpc/nct6687dr/0/temperature/0"),
                On("system", "/lpc/nct6687dr/0/temperature/1"), On("mos", "/lpc/nct6687dr/0/temperature/2"),
                On("average", "cpu-avg"), On("dimm", "/ram/0/temperature/0"), On("chipset", "/lpc/nct6687dr/0/temperature/3")
            ],
            CustomSensors = custom
        };
        var plans = HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null, sensors).Headers
            .ToDictionary(header => header.HeaderId);
        foreach (var (header, source) in new[]
        {
            ("cpu-fan-1", "CPU Core"), ("pump-fan-1", "CPU Core"), ("system-fan-1", "System"),
            ("system-fan-2", "MOS"), ("system-fan-3", "CPU Core"), ("ez-conn-fan", "Chipset A")
        })
        {
            Assert.Null(plans[header].Refusal);
            Assert.Equal(source, plans[header].Source);
            Assert.Equal(4, plans[header].Points.Count);
        }
        Assert.Null(plans["system-fan-4"].Refusal);
        Assert.Contains(plans["system-fan-4"].Warnings, w => w.Contains("'DIMM #1' has no BIOS temperature source", StringComparison.Ordinal));

        // A repeated name carries its device prefix; only a time average is followed to its source.
        sensors[3] = sensors[3] with { Name = "Nuvoton NCT6687D-R: Chipset" };
        doc = doc with { Curves = [.. doc.Curves.Where(c => c.Id != "average"), On("average", "cpu-offset")] };
        plans = HwmSetupData.Plan(HwmSetupData.TargetId, doc, null, null, sensors).Headers.ToDictionary(header => header.HeaderId);
        Assert.Equal("Chipset A", plans["ez-conn-fan"].Source);
        Assert.Null(plans["ez-conn-fan"].Refusal);
        Assert.Null(plans["system-fan-3"].Refusal);
        Assert.Contains(plans["system-fan-3"].Warnings, w => w.Contains("'CPU offset' has no BIOS temperature source", StringComparison.Ordinal));
    }

    private static Fan BoardFan(int index, string systemName) => new()
    {
        Id = $"/lpc/nct6687dr/0/control/{index}", Name = "", SystemName = systemName, Enabled = true, CurveId = "curve"
    };

    private static byte ByteAt(long field, int index) => (byte)(field >> (index * 8));

    private static IEnumerable<string> LeftOut(BiosHeaderPlan header) =>
        header.Warnings.Where(warning => warning.Contains(" is left out: ", StringComparison.Ordinal));

    private static BiosAssignment CpuAssignment() => new("cpu-fan-1", "fan", "CPU Core");

    private static Document DocumentWith(Curve curve, params Curve[] dependencies) => new()
    {
        Fans = [new Fan { Id = "fan", Name = "Fan", CurveId = curve.Id }],
        Curves = [curve, .. dependencies]
    };

    private static BiosHeaderPlan Plan(Curve curve, params Curve[] dependencies) =>
        Assert.Single(HwmSetupData.Plan(HwmSetupData.TargetId, DocumentWith(curve, dependencies), [CpuAssignment()], null).Headers);

    private static byte[] Base(byte mode)
    {
        var buffer = new byte[HwmSetupData.Size];
        buffer[17] = mode;
        buffer[19] = 4;
        buffer[28] = 100;
        return buffer;
    }

    private static double Interpolate(IReadOnlyList<CurvePoint> points, double temperature)
    {
        if (temperature <= points[0].Temperature)
            return points[0].Value;
        for (var i = 1; i < points.Count; i++)
        {
            if (temperature > points[i].Temperature)
                continue;
            var (x1, y1) = points[i - 1];
            var (x2, y2) = points[i];
            return y1 + (y2 - y1) * (temperature - x1) / (x2 - x1);
        }
        return points[^1].Value;
    }
}
