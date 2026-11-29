using System.Buffers.Binary;
using Fantec.Contracts;
using Xunit;

namespace Fantec.Bios.Tests;

public sealed class HwmSetupDataTests
{
    private static readonly LinearCurve Linear = new()
    {
        Id = "curve", Name = "CPU", SourceId = "temp.cpu.package",
        MinTemperature = 30, MaxTemperature = 80, MinValue = 20, MaxValue = 90
    };

    [Fact]
    public void ExposesOneOfflineTargetAndEightHeaders()
    {
        var target = Assert.Single(HwmSetupData.GetTargets());
        Assert.Equal("1.A33", target.BiosVersion);
        Assert.False(target.WriteAvailable);
        Assert.Equal(8, target.Headers.Count);
        Assert.All(target.Headers, header => Assert.Equal(["CPU Core", "System", "MOS", "Chipset A"], header.Sources));
        var plan = HwmSetupData.Plan(target.Id, DocumentWith(Linear), [new(target.Headers[0].Id, "fan", "CPU Core")], null);
        Assert.Null(plan.PatchedBase64);
        var header = Assert.Single(plan.Headers);
        Assert.Null(header.Refusal);
        Assert.Equal(4, header.Points.Count);
        Assert.InRange(header.MaxError, 0, 0.01);
        Assert.All(header.Changes, change => Assert.Null(change.OldValue));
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
            var target = Assert.Single(HwmSetupData.GetTargets());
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
                Assert.InRange(Math.Abs(value - patched[duty + point]), 0, 3);
                if (point > 0)
                    Assert.True(patched[duty + point] > patched[duty + point - 1]);
                if (mode == 1)
                    Assert.Equal(patched[duty + point] * 12,
                        BinaryPrimitives.ReadUInt16LittleEndian(patched.AsSpan(voltage + point * 2, 2)));
            }
        }
    }

    [Fact]
    public void ReportsWorstErrorAtSubDegreeGraphBreaks()
    {
        double[] temperatures = [0, 29.5, 42.25, 50.75, 64.5, 83.25, 100];
        double[] values = [20, 20, 30, 62, 71, 100, 100];
        var points = temperatures.Zip(values, (t, v) => new CurvePoint(t, v)).ToArray();
        var graph = new GraphCurve { Id = "curve", Name = "Graph", SourceId = "CPU Core", Points = points };
        var header = Plan(graph);
        Assert.Null(header.Refusal);
        Assert.InRange(header.MaxError, 0.1, 15);
        var temperaturesToCheck = temperatures.Concat(header.Points.Select(point => point.Temperature));
        var error = temperaturesToCheck.Max(t => Math.Abs(Interpolate(header.Points, t) - Interpolate(points, t)));
        Assert.Equal(error, header.MaxError, 7);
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
