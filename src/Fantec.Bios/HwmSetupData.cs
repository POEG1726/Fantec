using System.Buffers.Binary;
using System.Text.Json;
using Fantec.Contracts;

namespace Fantec.Bios;

public static class HwmSetupData
{
    public const string TargetId = "msi-7e92-1a33";
    public const string TargetId5A12 = "msi-7e92-5a12";
    public const int Size = 0x3B4;
    private const int PointsPerHeader = 4;
    private const string ModelName = "MSI MPG B850M EDGE TI MAX WIFI (MS-7E92)";
    private const string BiosVersion1A33 = "1.A33";
    private const string BiosVersion5A12 = "5.A12";
    private const string BoardVersion5A12 = "5.0";

    private static readonly HeaderSchema[] Headers = ReadSchema();
    // The fan names the NCT6687D-R reports on this board, matched to its BIOS headers. PUMP_SYS Fan 1 has no fan.
    private static readonly Dictionary<string, string> HeaderBySystemName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CPU Fan"] = "cpu-fan-1", ["Pump Fan"] = "pump-fan-1", ["System Fan #1"] = "system-fan-1",
        ["System Fan #2"] = "system-fan-2", ["System Fan #3"] = "system-fan-3", ["System Fan #4"] = "system-fan-4",
        ["EZ-Connect Fan"] = "ez-conn-fan"
    };
    private static readonly IReadOnlyList<BiosHeader> PublicHeaders =
        Array.AsReadOnly(Headers.Select(header => header.Public).ToArray());
    private static readonly IReadOnlyList<BiosTarget> Targets = Array.AsReadOnly(
        new[]
        {
            new BiosTarget(TargetId, ModelName, BiosVersion1A33, PublicHeaders),
            new BiosTarget(TargetId5A12, ModelName, BiosVersion5A12, PublicHeaders) { BoardVersion = BoardVersion5A12 }
        });

    public static IReadOnlyList<BiosTarget> GetTargets() => Targets;

    public static BiosPlan Plan(string targetId, Document document, IReadOnlyList<BiosAssignment>? assignments,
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
        // A null source is picked from the fan's curve below.
        var list = assignments?.Select(a => (a.HeaderId, a.FanId, Source: (string?)a.Source)).ToList() ?? Automatic(document);
        var plans = new List<BiosHeaderPlan>(list.Count);
        var counts = list.GroupBy(a => a.HeaderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in list)
        {
            var fan = document.Fans.FirstOrDefault(f => f.Id == assignment.FanId);
            var source = assignment.Source;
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
                source ??= CurveShape.SourceOf(fan, document, sensors) ?? header.Public.Sources[0];
                var plan = PlanHeader(header, document, fan, source, baseImage, sensors);
                plans.Add(plan);
                if (patched is not null)
                    foreach (var change in plan.Changes)
                        WriteField(patched, change.Offset, change.Size, change.NewValue);
            }
            catch (ExportRefusal refusal)
            {
                var message = fan is null ? refusal.Message : $"Fan '{fan.DisplayName}'. {refusal.Message}";
                plans.Add(new BiosHeaderPlan
                {
                    HeaderId = assignment.HeaderId, FanId = assignment.FanId, Source = source, Refusal = message
                });
            }
        }

        return new BiosPlan(target.Id, plans, patched is null ? null : Convert.ToBase64String(patched));
    }

    // Every controlled board fan with a curve or manual duty goes to the header of the same name, in BIOS order.
    private static List<(string HeaderId, string FanId, string? Source)> Automatic(Document document) =>
        document.Fans
            .Where(fan => fan.Id.StartsWith("/lpc/", StringComparison.Ordinal) && fan.Enabled &&
                (fan.CurveId is not null || fan.ManualDuty is not null) && HeaderBySystemName.ContainsKey(fan.SystemName))
            .Select(fan => (HeaderId: HeaderBySystemName[fan.SystemName], FanId: fan.Id, Source: (string?)null))
            .OrderBy(a => Array.FindIndex(Headers, header => header.Public.Id == a.HeaderId))
            .ToList();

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

        var leftOut = new List<string>();
        var desired = CurveShape.FromFan(fan, document, source.Name, sensors, leftOut);
        var fitted = FourPointFit.Fit(desired, (int)critical);
        var warnings = new List<string>(leftOut)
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
            HeaderId = header.Public.Id, FanId = fan.Id, Source = source.Name, Points = fitted.Points, MaxError = fitted.Overshoot,
            Warnings = warnings, Changes = changes
        };

        void Add(Field field, long value)
        {
            long? old = baseImage is null ? null : field.ReadOrDefault(baseImage);
            if (old != value)
                changes.Add(new BiosFieldChange(field.Offset, field.Size, field.Name, old, value));
        }
    }

    private static HeaderSchema[] ReadSchema()
    {
        // BIOS 5.A12 uses the same field table as 1.A33 (see docs/research).
        using var stream = typeof(HwmSetupData).Assembly.GetManifestResourceStream("Fantec.Bios.HwmSetupData.json")!;
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        var fields = root.GetProperty("fields").EnumerateArray().Select(f =>
        {
            var options = f.GetProperty("options").EnumerateArray()
                .Select(o => new Option(o[0].GetString()!, o[1].GetInt64())).ToArray();
            return new Field(f.GetProperty("prompt").GetString()!, f.GetProperty("offset").GetInt32(),
                f.GetProperty("bits").GetInt32() / 8, f.GetProperty("default").ValueKind == JsonValueKind.Null
                    ? 0 : f.GetProperty("default").GetInt64(), options);
        }).ToLookup(field => field.Name, StringComparer.Ordinal);
        (string Id, string Name)[] headers =
        [
            ("cpu-fan-1", "CPU Fan 1"), ("pump-fan-1", "PUMP Fan 1"), ("pump-sys-fan-1", "PUMP_SYS Fan 1"),
            ("system-fan-1", "System Fan 1"), ("system-fan-2", "System Fan 2"), ("system-fan-3", "System Fan 3"),
            ("system-fan-4", "System Fan 4"), ("ez-conn-fan", "EZ Conn Fan")
        ];
        return headers.Select(header =>
        {
            Field Get(string suffix) => fields[$"{header.Name} {suffix}"].Single();
            Field[] Levels(string suffix) => Enumerable.Range(1, PointsPerHeader)
                .Select(i => Get($"level {i} {suffix}")).ToArray();
            var source = Get("temperature source select");
            return new HeaderSchema(new BiosHeader(header.Id, header.Name,
                    Array.AsReadOnly(source.Options.Select(o => o.Name).ToArray())),
                Get("Smart Fan Control"), source, Get("current fan control mode"), Get("level select"),
                Get("critical temperature"), Levels("Temperature"), Levels("Fan Speed"), Levels("Fan Speed (V)"));
        }).ToArray();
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

    private sealed record Field(string Name, int Offset, int Size, long Default, Option[] Options)
    {
        public long ReadOrDefault(byte[]? data) => data is null ? Default : Read(data);

        public long Read(ReadOnlySpan<byte> data) => Size switch
        {
            1 => data[Offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data[Offset..]),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(data[Offset..])
        };
    }

    private sealed record HeaderSchema(BiosHeader Public, Field Smart, Field Source, Field Mode, Field Level,
        Field Critical, Field[] Temperatures, Field[] Duties, Field[] Voltages);
}

internal sealed class ExportRefusal(string message) : Exception(message);
