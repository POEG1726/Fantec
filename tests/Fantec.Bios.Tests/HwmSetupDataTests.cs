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
        Assert.All(targets, target => Assert.False(target.WriteAvailable));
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
    [InlineData("MS-7E92", "1.0", "1.A33", HwmSetupData.TargetId)]
    [InlineData("MPG B850M EDGE TI MAX WIFI (MS-7E92)", "5.0", "5.A12", HwmSetupData.TargetId5A12)]
    [InlineData("MS-7E92", "5.0", "5.A12", HwmSetupData.TargetId5A12)]
    [InlineData("MS-7E92", null, "5.A12", null)]
    [InlineData("MS-7E92", "1.0", "5.A12", null)]
    [InlineData("MS-7E92", "5.0", "5.A13", null)]
    [InlineData("MS-7E92", "5.0", "5.A12A", null)]
    [InlineData("MS-7E92", "1.0", "E7E92AMSI.1A33", null)]
    [InlineData("MS-7E93", "5.0", "5.A12", null)]
    public void RequiresAnExactSupportedSmbiosIdentity(string board, string? version, string bios, string? targetId) =>
        Assert.Equal(targetId, HwmSetupData.IdentifyFirmwareTarget(board, version, bios));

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
            Assert.True(HwmSetupData.IsPermittedPatch(original, patched));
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
    public void MixRequiresAllTemperatureCurvesToShareTheSelectedSource()
    {
        var flat = new FlatCurve { Id = "flat", Name = "Floor", Value = 45 };
        var source = Linear with { Id = "source" };
        var nested = new MixCurve { Id = "nested", Name = "Nested", Function = MixFunction.Min, CurveIds = ["source", "flat"] };
        var mix = new MixCurve { Id = "curve", Name = "Mixed", Function = MixFunction.Max, CurveIds = ["nested", "source"] };
        Assert.Null(Plan(mix, source, flat, nested).Refusal);
        var refusal = Plan(mix, source with { SourceId = "temp.board.system" }, flat, nested).Refusal;
        Assert.Contains("does not map", refusal);
        Assert.Contains("cycle", Plan(mix with { CurveIds = ["curve"] }).Refusal);
    }

    [Fact]
    public void RefusesUnsupportedCurvesAndSource()
    {
        Assert.Contains("RPM", Plan(Linear with { Unit = CurveUnit.Rpm }).Refusal);
        Assert.Contains("cannot represent", Plan(new AutoCurve { Id = "curve", Name = "Auto" }).Refusal);
        Assert.Contains("cannot represent", Plan(new TriggerCurve { Id = "curve", Name = "Trigger" }).Refusal);
        Assert.Contains("cannot represent", Plan(new SyncCurve { Id = "curve", Name = "Sync" }).Refusal);
        Assert.Contains("does not map", Plan(Linear with { SourceId = "temp.gpu.core" }).Refusal);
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
    public void FirmwareWriteBoundaryRejectsTamperingWithAnyUnrelatedByteOrDcVoltage()
    {
        var original = Base(mode: 1);
        var patched = Patch(original);
        Assert.True(HwmSetupData.IsPermittedPatch(original, patched));
        foreach (var offset in new[] { 0, 10, 16, 17, 18, 19, 24, 28, 33, 45, 53, 54, 947 })
        {
            patched[offset] ^= 1;
            Assert.False(HwmSetupData.IsPermittedPatch(original, patched));
            patched[offset] ^= 1;
        }
        patched[37] ^= 1;
        Assert.False(HwmSetupData.IsPermittedPatch(original, patched));
    }

    [Fact]
    public void MemoryStoreWritesVerifiedBackupBeforeConfirmationAndPreservesAttributes()
    {
        var original = new FirmwareVariable(Base(mode: 1), 7);
        var replacement = original with { Data = Patch(original.Data) };
        var store = new MemoryFirmwareVariableStore(original);
        var directory = Directory.CreateTempSubdirectory("fantec-bios-");
        try
        {
            var path = Path.Combine(directory.FullName, "confirmed.bin");
            store.Apply(original, replacement, path, review =>
            {
                Assert.Equal(path, review.VerifiedBackupPath);
                Assert.Equal(original.Data, FirmwarePatch.ReadBackup(path).Data);
                Assert.Equal(original.Data, store.Read().Data);
                review.After.Data[0] = 255;
                return true;
            });
            Assert.Equal(replacement.Data, store.Read().Data);
            Assert.Equal(original.Attributes, store.Read().Attributes);
            Assert.Equal(original.Attributes, FirmwarePatch.ReadBackup(path).Attributes);
            Assert.Throws<IOException>(() => store.Apply(original, replacement, path, _ => true));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FileStoreKeepsVerifiedBackupForADeclinedPatchAndAppliesAConfirmedPatch()
    {
        var original = new FirmwareVariable(Base(mode: 0), 7);
        var replacement = original with { Data = Patch(original.Data) };
        var directory = Directory.CreateTempSubdirectory("fantec-bios-");
        try
        {
            var hostPath = Path.Combine(directory.FullName, "image.bin");
            File.WriteAllBytes(hostPath, original.Data);
            var store = new FileFirmwareVariableStore(hostPath);
            var declined = Path.Combine(directory.FullName, "declined.bin");
            Assert.Throws<OperationCanceledException>(() => store.Apply(original, replacement, declined, _ => false));
            Assert.Equal(original.Data, FirmwarePatch.ReadBackup(declined).Data);
            Assert.Equal(original.Data, File.ReadAllBytes(hostPath));
            var confirmed = Path.Combine(directory.FullName, "confirmed.bin");
            store.Apply(original, replacement, confirmed, _ => true);
            Assert.Equal(replacement.Data, File.ReadAllBytes(hostPath));
            Assert.Equal(original.Data, FirmwarePatch.ReadBackup(confirmed).Data);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static byte ByteAt(long field, int index) => (byte)(field >> (index * 8));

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

    private static byte[] Patch(byte[] before)
    {
        var plan = HwmSetupData.Plan(HwmSetupData.TargetId, DocumentWith(Linear), [CpuAssignment()],
            Convert.ToBase64String(before));
        Assert.Null(Assert.Single(plan.Headers).Refusal);
        return Convert.FromBase64String(plan.PatchedBase64!);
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
