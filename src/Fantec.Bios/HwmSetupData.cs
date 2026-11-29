using System.Buffers.Binary;
using System.Text.Json;
using Fantec.Contracts;

namespace Fantec.Bios;

public static class HwmSetupData
{
    public const string TargetId = "msi-7e92-1a33";
    public const string TargetId5A12 = "msi-7e92-5a12";
    public const string Board = "MS-7E92";
    public const string FirmwareVersion = "E7E92AMSI.1A33";
    public const string VariableName = "HwmSetupData";
    public const string VariableGuid = "B4B6D1E7-039D-4CEF-8742-BA34DA443ECE";
    public const int Size = 0x3B4;
    private const int PointsPerHeader = 4;
    private const string BoardProduct = "MPG B850M EDGE TI MAX WIFI (MS-7E92)";
    private const string ModelName = "MSI " + BoardProduct;
    private const string BiosVersion1A33 = "1.A33";
    private const string BiosVersion5A12 = "5.A12";
    private const string BoardVersion5A12 = "5.0";
    private const string WriteUnavailableReason =
        "Fantec exports an offline patch. Firmware writes are unavailable through the service.";

    private static readonly HeaderSchema[] Headers = ReadSchema();
    private static readonly IReadOnlyList<BiosHeader> PublicHeaders =
        Array.AsReadOnly(Headers.Select(header => header.Public).ToArray());
    private static readonly IReadOnlyList<BiosTarget> Targets = Array.AsReadOnly(
        new[]
        {
            new BiosTarget(TargetId, ModelName, BiosVersion1A33, PublicHeaders, false, WriteUnavailableReason),
            new BiosTarget(TargetId5A12, ModelName, BiosVersion5A12, PublicHeaders, false, WriteUnavailableReason)
                { BoardVersion = BoardVersion5A12 }
        });

    public static IReadOnlyList<BiosTarget> GetTargets() => Targets;

    public static string? IdentifyFirmwareTarget(string? board, string? boardVersion, string? biosVersion)
    {
        if (board is not (Board or BoardProduct))
            return null;
        return biosVersion switch
        {
            BiosVersion1A33 => TargetId,
            BiosVersion5A12 when boardVersion == BoardVersion5A12 => TargetId5A12,
            _ => null
        };
    }

    public static BiosPlan Plan(string targetId, Document document, IReadOnlyList<BiosAssignment> assignments,
        string? baseImageBase64, IReadOnlyList<SensorReading>? sensors = null)
    {
        var target = Targets.FirstOrDefault(candidate => string.Equals(targetId, candidate.Id, StringComparison.OrdinalIgnoreCase))
            ?? throw new FantecException(ErrorCode.NotFound, $"Unknown BIOS target '{targetId}'.");

        byte[]? baseImage = null;
        if (baseImageBase64 is not null)
        {
            try
            {
                baseImage = Convert.FromBase64String(baseImageBase64);
            }
            catch (FormatException)
            {
                throw new FantecException(ErrorCode.Invalid, "The HwmSetupData buffer must be Base64.");
            }
            if (baseImage.Length != Size)
                throw new FantecException(ErrorCode.Invalid, $"HwmSetupData must be exactly {Size} bytes.");
        }

        var patched = baseImage?.ToArray();
        var plans = new List<BiosHeaderPlan>(assignments.Count);
        var counts = assignments.GroupBy(a => a.HeaderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in assignments)
        {
            var fan = document.Fans.FirstOrDefault(f => f.Id == assignment.FanId);
            try
            {
                if (counts[assignment.HeaderId] > 1)
                    throw new ExportRefusal("Assign each BIOS header only once.");
                var header = Headers.FirstOrDefault(h =>
                    string.Equals(h.Public.Id, assignment.HeaderId, StringComparison.OrdinalIgnoreCase));
                if (header is null)
                    throw new ExportRefusal("Unknown BIOS header.");
                if (fan is null)
                    throw new ExportRefusal("The assigned fan does not exist.");
                var plan = PlanHeader(header, document, fan, assignment.Source, baseImage, sensors);
                plans.Add(plan);
                if (patched is not null)
                    foreach (var change in plan.Changes)
                        WriteField(patched, change.Offset, change.Size, change.NewValue);
            }
            catch (ExportRefusal refusal)
            {
                var message = fan is null ? refusal.Message : $"Fan '{fan.DisplayName}'. {refusal.Message}";
                plans.Add(new BiosHeaderPlan { HeaderId = assignment.HeaderId, Refusal = message });
            }
        }

        return new BiosPlan(target.Id, plans, patched is null ? null : Convert.ToBase64String(patched));
    }

    private static BiosHeaderPlan PlanHeader(HeaderSchema header, Document document, Fan fan, string sourceName,
        byte[]? baseImage, IReadOnlyList<SensorReading>? sensors)
    {
        var source = header.Source.Options.FirstOrDefault(option =>
            string.Equals(option.Name, sourceName, StringComparison.OrdinalIgnoreCase));
        if (source.Name is null)
            throw new ExportRefusal($"Unsupported BIOS temperature source '{sourceName}'.");

        var mode = header.Mode.ReadOrDefault(baseImage);
        var level = header.Level.ReadOrDefault(baseImage);
        var critical = header.Critical.ReadOrDefault(baseImage);
        if (level != PointsPerHeader)
            throw new ExportRefusal($"The header has a level select value of {level}. This target supports four active points.");
        if (mode is not (0 or 1))
            throw new ExportRefusal($"The header has an invalid PWM/DC mode value ({mode}).");
        if (critical is < PointsPerHeader - 1 or > 100)
            throw new ExportRefusal("The header has an invalid critical temperature for a four-point curve.");

        var desired = CurveShape.FromFan(fan, document, source.Name, sensors);
        var fitted = FourPointFit.Fit(desired, (int)critical);
        var warnings = new List<string>
        {
            $"For '{fan.DisplayName}', the firmware retains its critical temperature ({critical} °C), PWM/DC mode and step times.",
            $"For '{fan.DisplayName}', MaxError is the largest static duty overshoot. Firmware safety responses, software hysteresis and timing are separate."
        };
        if (baseImage is null)
            warnings.Add($"The '{fan.DisplayName}' preview uses the firmware defaults for mode and critical temperature. Supply a base buffer to generate a patch.");
        if (fan.StartDuty != 0 || fan.StopDuty != 0 || fan.AvoidRegions.Count != 0)
            warnings.Add($"The BIOS curve for '{fan.DisplayName}' cannot encode software start/stop behavior or avoid regions.");
        if (mode == 1)
            warnings.Add($"For '{fan.DisplayName}', DC voltage uses 0.12 V per integer duty percent, up to 12.00 V.");
        foreach (var shortfall in fitted.Shortfalls)
            warnings.Add(FormattableString.Invariant(
                $"For '{fan.DisplayName}', the maximum shortfall from the rounded request is {shortfall.Size:0.###} percentage points over {shortfall.From:0.###}–{shortfall.Through:0.###} °C."));

        var changes = new List<BiosFieldChange>();
        Add(header.Smart, 1);
        Add(header.Source, source.Value);
        for (var i = 0; i < PointsPerHeader; i++)
        {
            var point = fitted.Points[i];
            Add(header.Temperatures[i], (long)point.Temperature);
            Add(header.Duties[i], (long)point.Value);
            if (mode == 1)
                Add(header.Voltages[i], (long)point.Value * 12);
        }
        return new BiosHeaderPlan
        {
            HeaderId = header.Public.Id, Points = fitted.Points, MaxError = fitted.Overshoot,
            Warnings = warnings, Changes = changes
        };

        void Add(Field field, long value)
        {
            long? old = baseImage is null ? null : field.ReadOrDefault(baseImage);
            if (old != value)
                changes.Add(new BiosFieldChange(field.Offset, field.Size, field.Name, old, value));
        }
    }

    // Validate again at the firmware-write boundary, even for a payload supplied outside the exporter.
    public static bool IsPermittedPatch(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        if (before.Length != Size || after.Length != Size)
            return false;
        Span<bool> permitted = stackalloc bool[Size];
        permitted.Clear();
        foreach (var header in Headers)
        {
            var mode = header.Mode.Read(before);
            var fields = header.PatchFields(mode == 1);
            var changed = false;
            foreach (var field in fields)
            {
                permitted.Slice(field.Offset, field.Size).Fill(true);
                changed |= field.Read(before) != field.Read(after);
            }
            if (!changed)
                continue;
            if (header.Level.Read(before) != PointsPerHeader || mode is not (0 or 1) ||
                header.Smart.Read(after) != 1 || !header.Source.IsValid(header.Source.Read(after)))
                return false;
            var critical = header.Critical.Read(before);
            if (critical is < PointsPerHeader - 1 or > 100)
                return false;
            var previous = -1L;
            var previousDuty = -1L;
            for (var i = 0; i < PointsPerHeader; i++)
            {
                var temperature = header.Temperatures[i].Read(after);
                var duty = header.Duties[i].Read(after);
                if (temperature <= previous || temperature > critical || duty <= previousDuty ||
                    !header.Duties[i].IsValid(duty))
                    return false;
                if (mode == 1 && header.Voltages[i].Read(after) != duty * 12)
                    return false;
                previous = temperature;
                previousDuty = duty;
            }
        }
        for (var i = 0; i < Size; i++)
            if (!permitted[i] && before[i] != after[i])
                return false;
        return true;
    }

    private static HeaderSchema[] ReadSchema()
    {
        using var json = ReadSchemaResource("Fantec.Bios.HwmSetupData.json");
        using var shared = ReadSchemaResource("Fantec.Bios.HwmSetupData.5A12.json");
        var root = json.RootElement;
        ValidateSchemaIdentity(root, FirmwareVersion);
        ValidateSchemaIdentity(shared.RootElement, "E7E92AMSI.5A12");
        if (shared.RootElement.GetProperty("sameFieldsAs").GetString() != "msi-7e92-1a33-hwmsetupdata.json")
            throw new InvalidOperationException("The 5.A12 metadata must refer to the shared HwmSetupData field table.");

        var fields = root.GetProperty("fields").EnumerateArray().Select(f =>
        {
            var options = f.GetProperty("options").EnumerateArray()
                .Select(o => new Option(o[0].GetString()!, o[1].GetInt64())).ToArray();
            return new Field(f.GetProperty("prompt").GetString()!, f.GetProperty("offset").GetInt32(),
                f.GetProperty("bits").GetInt32() / 8, f.GetProperty("default").ValueKind == JsonValueKind.Null
                    ? 0 : f.GetProperty("default").GetInt64(),
                f.GetProperty("min").GetInt64(), f.GetProperty("max").GetInt64(), options);
        }).ToLookup(field => field.Name, StringComparer.Ordinal);
        (string Id, string Name)[] headers =
        [
            ("cpu-fan-1", "CPU Fan 1"), ("pump-fan-1", "PUMP Fan 1"), ("pump-sys-fan-1", "PUMP_SYS Fan 1"),
            ("system-fan-1", "System Fan 1"), ("system-fan-2", "System Fan 2"), ("system-fan-3", "System Fan 3"),
            ("system-fan-4", "System Fan 4"), ("ez-conn-fan", "EZ Conn Fan")
        ];
        return headers.Select(header =>
        {
            Field Get(string suffix)
            {
                var field = fields[$"{header.Name} {suffix}"].Single();
                if (field.Offset < 0 || field.Offset + field.Size > Size || field.Size is not (1 or 2 or 4))
                    throw new InvalidOperationException($"Invalid offset or size for {field.Name}.");
                return field;
            }
            Field[] Levels(string suffix) => Enumerable.Range(1, PointsPerHeader)
                .Select(i => Get($"level {i} {suffix}")).ToArray();
            var source = Get("temperature source select");
            return new HeaderSchema(new BiosHeader(header.Id, header.Name,
                    Array.AsReadOnly(source.Options.Select(o => o.Name).ToArray())),
                Get("Smart Fan Control"), source, Get("current fan control mode"), Get("level select"),
                Get("critical temperature"), Levels("Temperature"), Levels("Fan Speed"), Levels("Fan Speed (V)"));
        }).ToArray();
    }

    private static JsonDocument ReadSchemaResource(string name)
    {
        using var stream = typeof(HwmSetupData).Assembly.GetManifestResourceStream(name) ??
            throw new InvalidOperationException($"The HwmSetupData schema resource '{name}' is missing.");
        return JsonDocument.Parse(stream);
    }

    private static void ValidateSchemaIdentity(JsonElement root, string firmwareVersion)
    {
        if (root.GetProperty("board").GetString() != Board || root.GetProperty("bios").GetString() != firmwareVersion ||
            root.GetProperty("varName").GetString() != VariableName ||
            root.GetProperty("varGuid").GetString() != VariableGuid || root.GetProperty("varSize").GetInt32() != Size)
            throw new InvalidOperationException($"Unexpected HwmSetupData schema identity for {firmwareVersion}.");
    }

    private static void WriteField(Span<byte> data, int offset, int size, long value)
    {
        switch (size)
        {
            case 1: data[offset] = checked((byte)value); break;
            case 2: BinaryPrimitives.WriteUInt16LittleEndian(data[offset..], checked((ushort)value)); break;
            case 4: BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], checked((uint)value)); break;
            default: throw new ArgumentOutOfRangeException(nameof(size));
        }
    }

    private readonly record struct Option(string Name, long Value);

    private sealed record Field(string Name, int Offset, int Size, long Default, long Min, long Max, Option[] Options)
    {
        public long ReadOrDefault(byte[]? data) => data is null ? Default : Read(data);

        public long Read(ReadOnlySpan<byte> data) => Size switch
        {
            1 => data[Offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data[Offset..]),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(data[Offset..]),
            _ => throw new InvalidOperationException("Invalid HwmSetupData field width.")
        };

        public bool IsValid(long value) => value >= Min && value <= Max &&
            (Options.Length == 0 || Options.Any(o => o.Value == value));
    }

    private sealed record HeaderSchema(BiosHeader Public, Field Smart, Field Source, Field Mode, Field Level,
        Field Critical, Field[] Temperatures, Field[] Duties, Field[] Voltages)
    {
        public IEnumerable<Field> PatchFields(bool dc) => new[] { Smart, Source }.Concat(Temperatures)
            .Concat(Duties).Concat(dc ? Voltages : []);
    }
}

internal sealed class ExportRefusal(string message) : Exception(message);
