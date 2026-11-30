using Fantec.Contracts;

namespace Fantec.Core;

public sealed record SimulatedFanSpec(
    string Id, string Name, FanRole Role, string? SpeedSensorId,
    double StartDuty, double StopDuty, double MinRpm, double MaxRpm, double Exponent, double Inertia,
    double OutputDelaySeconds = 0, double? OutputRampPercentPerSecond = null, double? PulseFromDuty = null)
{
    public double SteadyRpm(double duty, bool rising) =>
        duty < (rising ? StartDuty : StopDuty) ? 0 : RunningRpm(duty);

    internal double RunningRpm(double duty)
    {
        var progress = Math.Clamp((duty - StopDuty) / (100 - StopDuty), 0, 1);
        return MinRpm + (MaxRpm - MinRpm) * Math.Pow(progress, Exponent);
    }
}

public sealed class SimulatorBackend : IControlBackend
{
    private sealed class FanState(SimulatedFanSpec spec)
    {
        public SimulatedFanSpec Spec { get; } = spec;
        public double? Duty { get; set; }
        public double? ActuatorTarget { get; set; }
        public double ActualDuty { get; set; }
        public Queue<(double When, double Duty)>? Pending { get; } = spec.OutputDelaySeconds > 0 ? new() : null;
        public double Rpm { get; set; }
        public bool Spinning { get; set; }
        public bool Stalled { get; set; }
        public double PulsePhase { get; set; }
        public double LastPulse { get; set; } = double.NegativeInfinity;
        public double PriorPulse { get; set; } = double.NegativeInfinity;
        public int TachRpm { get; set; }
    }

    private sealed record TemperatureSpec(string Id, string Name, string Group, int Node, double Offset);

    private static readonly TemperatureSpec[] TemperatureSensors =
    [
        new("temp.cpu.package", "CPU Package", "CPU", 0, 0),
        new("temp.cpu.ccd1", "CPU CCD #1", "CPU", 0, 1.2),
        new("temp.cpu.ccd2", "CPU CCD #2", "CPU", 0, -1.8),
        new("temp.cpu.core0", "CPU Core #0", "CPU", 0, -2.5),
        new("temp.cpu.core1", "CPU Core #1", "CPU", 0, -3.3),
        new("temp.cpu.core2", "CPU Core #2", "CPU", 0, -1.7),
        new("temp.cpu.iod", "CPU I/O Die", "CPU", 2, 8.5),
        new("temp.gpu.core", "GPU Core", "GPU", 1, 0),
        new("temp.gpu.hotspot", "GPU Hot Spot", "GPU", 1, 8.5),
        new("temp.gpu.memory", "GPU Memory Junction", "GPU", 1, 3.7),
        new("temp.gpu.vrm", "GPU VRM", "GPU", 1, -4.5),
        new("temp.gpu.edge", "GPU Edge", "GPU", 1, -6.3),
        new("temp.board.system", "System", "Motherboard", 2, 0),
        new("temp.board.mos", "MOS", "Motherboard", 2, 10.5),
        new("temp.board.chipset", "Chipset A", "Motherboard", 2, 12.2),
        new("temp.board.socket", "CPU Socket", "Motherboard", 2, 4.8),
        new("temp.board.pcie", "PCIe Slot", "Motherboard", 2, 3.1),
        new("temp.board.ambient", "Case Air", "Motherboard", 2, -3.5),
        new("temp.memory.a2", "DIMM A2", "Memory", 4, 0),
        new("temp.memory.b2", "DIMM B2", "Memory", 4, 1.1),
        new("temp.memory.pmic", "Memory PMIC", "Memory", 4, 4.2),
        new("temp.storage.nvme", "NVMe Composite", "Storage", 5, 0),
        new("temp.storage.controller", "NVMe Controller", "Storage", 5, 5.7),
        new("temp.storage.sata", "SATA SSD", "Storage", 5, -4.9),
        new("temp.liquid.coolant", "Coolant", "Liquid cooling", 3, 0)
    ];

    public static IReadOnlyList<SimulatedFanSpec> FanSpecifications { get; } = Array.AsReadOnly<SimulatedFanSpec>(
    [
        new("cpu", "CPU Fan", FanRole.CpuCooler, "rpm.cpu", 27, 18, 520, 1900, .81, .25),
        new("pump", "Pump", FanRole.Pump, "rpm.pump", 59, 58, 1150, 3100, .92, .35),
        new("gpu1", "GPU Fan 1", FanRole.Gpu, "rpm.gpu1", 29, 20, 550, 2400, 1.15, .27),
        new("gpu2", "GPU Fan 2", FanRole.Gpu, "rpm.gpu2", 31, 22, 560, 2350, 1.12, .28),
        new("front1", "Front Intake 1", FanRole.Case, "rpm.front1", 25, 17, 330, 1450, .72, .25),
        new("front2", "Front Intake 2", FanRole.Case, "rpm.front2", 28, 19, 390, 1500, .80, .29),
        new("rear", "Rear Exhaust", FanRole.Case, "rpm.rear", 32, 23, 430, 1650, 1.04, .25, 4.5, 5),
        new("top", "Top Exhaust", FanRole.Case, "rpm.top", 33, 24, 450, 1700, .90, .31, 4.5, 5),
        new("bottom", "Bottom Intake", FanRole.Case, "rpm.bottom", 23, 15, 320, 1350, .88, .26),
        new("aux1", "Aux Header 1", FanRole.Case, null, 0, 0, 0, 0, 1, .25),
        new("aux2", "Aux Header 2", FanRole.Case, null, 0, 0, 0, 0, 1, .25)
    ]);

    private readonly TimeProvider _clock;
    private readonly FanState[] _fans;
    private readonly Random _tachNoise;
    private readonly double[] _temperature = [40, 41, 31, 30, 35, 39];
    private readonly HashSet<string> _dropouts = new(StringComparer.Ordinal);
    private bool _cpuSpike;
    private double _seconds;

    public SimulatorBackend(TimeProvider? clock = null, int seed = 0, Func<SimulatedFanSpec, SimulatedFanSpec>? configureFan = null)
    {
        _clock = clock ?? TimeProvider.System;
        _tachNoise = new Random(seed);
        _fans = FanSpecifications.Select(spec => new FanState(configureFan?.Invoke(spec) ?? spec)).ToArray();
        Fans = Array.AsReadOnly(_fans.Select(fan => fan.Spec).Select(spec =>
            new BackendFan(spec.Id, spec.Name, spec.Role, spec.SpeedSensorId is null ? null : spec.MaxRpm,
                spec.SpeedSensorId, spec.OutputDelaySeconds, spec.OutputRampPercentPerSecond)).ToArray());
        foreach (var fan in _fans)
        {
            if (!double.IsFinite(fan.Spec.OutputDelaySeconds) || fan.Spec.OutputDelaySeconds < 0 ||
                fan.Spec.OutputRampPercentPerSecond is double slew && (!double.IsFinite(slew) || slew <= 0))
                throw new ArgumentException("The simulator needs a nonnegative delay and a positive output ramp.", nameof(configureFan));

            var duty = fan.ActualDuty = FirmwareDuty(fan);
            fan.Spinning = fan.Spec.SpeedSensorId is not null && duty >= fan.Spec.StartDuty;
            fan.Rpm = fan.Spinning ? fan.Spec.RunningRpm(duty) : 0;
            if (fan.Rpm > 0)
            {
                var period = 30 / fan.Rpm;
                fan.PulsePhase = .5;
                fan.LastPulse = -.5 * period;
                fan.PriorPulse = -1.5 * period;
            }
        }

        RefreshTachometers();
    }

    public bool Simulated => true;
    public IReadOnlyList<BackendFan> Fans { get; }
    public long? TachometerSequence { get; private set; } = 0;
    public double? GetDuty(string fanId) => FindFan(fanId).Duty;
    public double? GetActualDuty(string fanId) => FindFan(fanId).ActualDuty;
    public double GetEffectiveDuty(string fanId) => FindFan(fanId).ActualDuty;

    public void SetDuty(string fanId, double? duty)
    {
        if (duty is double value && (!double.IsFinite(value) || value < 0 || value > 100))
            throw new ArgumentOutOfRangeException(nameof(duty));
        SetDuty(FindFan(fanId), duty);
    }

    public void Restore()
    {
        foreach (var fan in _fans)
            SetDuty(fan, null);
    }

    private void SetDuty(FanState fan, double? duty)
    {
        if (fan.Duty == duty)
            return;
        fan.Duty = duty;

        if (duty is double requested && fan.Pending is { } pending)
        {
            pending.Enqueue((_seconds + fan.Spec.OutputDelaySeconds, requested));
            return;
        }

        fan.Pending?.Clear();
        fan.ActuatorTarget = duty;
        if (fan.Spec.OutputRampPercentPerSecond is null)
            fan.ActualDuty = duty ?? FirmwareDuty(fan);
    }

    public void SetCpuSpike(bool active) => _cpuSpike = active;
    public void SetFanStalled(string fanId, bool active) => FindFan(fanId).Stalled = active;

    public void SetSensorDropout(string sensorId, bool active)
    {
        if (!TemperatureSensors.Any(s => s.Id == sensorId) && !_fans.Any(fan => fan.Spec.SpeedSensorId == sensorId))
            throw new ArgumentException("Unknown simulated sensor.", nameof(sensorId));
        if (active)
            _dropouts.Add(sensorId);
        else
            _dropouts.Remove(sensorId);
    }

    public IReadOnlyList<SensorReading> ReadSensors()
    {
        var sensors = new List<SensorReading>(TemperatureSensors.Length + _fans.Length);
        for (var index = 0; index < TemperatureSensors.Length; index++)
        {
            var sensor = TemperatureSensors[index];
            sensors.Add(new SensorReading
            {
                Id = sensor.Id, Name = sensor.Name, Group = sensor.Group, Kind = SensorKind.Temperature,
                Value = _dropouts.Contains(sensor.Id) ? null :
                    Math.Round(_temperature[sensor.Node] + sensor.Offset + .16 * Math.Sin(_seconds * .73 + index), 2)
            });
        }

        foreach (var fan in _fans)
        {
            if (fan.Spec.SpeedSensorId is not { } id)
                continue;

            sensors.Add(new SensorReading
            {
                Id = id, Name = $"{fan.Spec.Name} RPM", Group = fan.Spec.Role == FanRole.Gpu ? "GPU" : "Motherboard",
                Kind = SensorKind.FanSpeed, Value = _dropouts.Contains(id) ? null : fan.TachRpm
            });
        }

        return sensors;
    }

    public void Advance(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(elapsed));

        var target = _seconds + elapsed.TotalSeconds;
        while (_seconds < target)
        {
            var nextTach = TachometerSequence!.Value + 1;
            var end = Math.Min(target, Math.Min(_seconds + .05, nextTach));
            var step = end - _seconds;
            _seconds = end;
            AdvanceFans(step);
            AdvanceTemperatures(step);
            if (_seconds == nextTach)
            {
                TachometerSequence = nextTach;
                RefreshTachometers();
            }
        }
    }

    public Document CreateDocument(bool demo = false)
    {
        var fanCurves = new[] { "demo.cpu", "demo.pump", "demo.gpu", "demo.gpu", "demo.case", "demo.case", "demo.rear", "demo.top", "demo.case" };
        var fans = _fans.Select(fan => fan.Spec).Select((spec, index) =>
        {
            var paired = demo && spec.SpeedSensorId is not null;
            return new Fan
            {
                Id = spec.Id, Name = "", SystemName = spec.Name, Role = spec.Role, Order = index, Enabled = paired,
                SpeedSensorId = paired ? spec.SpeedSensorId : null,
                CurveId = paired ? fanCurves[index] : null,
                StartDuty = paired ? spec.StartDuty : 0, StopDuty = paired ? spec.StopDuty : 0,
                Calibration = paired ? DemoCalibration(spec) : null
            };
        }).ToArray();

        return new Document
        {
            Fans = fans,
            Curves = demo ? DemoCurves() : [],
            Settings = new Settings
            {
                SetupCompleted = demo,
                PinnedSensors = demo ? ["temp.cpu.package", "temp.gpu.core", "temp.liquid.coolant"] : []
            },
            Slots = Enumerable.Range(0, 4).Select(i => new ProfileSlot { Index = i, Name = $"Profile {i + 1}" }).ToArray()
        };
    }

    private static IReadOnlyList<Curve> DemoCurves() =>
    [
        new LinearCurve { Id = "demo.cpu", Name = "CPU cooling", SourceId = "temp.cpu.package", MinValue = 31, MaxTemperature = 78 },
        new FlatCurve { Id = "demo.pump", Name = "Coolant pump", Value = 76 },
        new GraphCurve
        {
            Id = "demo.gpu", Name = "GPU cooling", SourceId = "temp.gpu.core",
            Points = [new(30, 0), new(42, 32), new(58, 48), new(72, 72), new(82, 100)]
        },
        new MixCurve { Id = "demo.case", Name = "Case airflow", Function = MixFunction.Max, CurveIds = ["demo.cpu", "demo.gpu"] },
        new TriggerCurve { Id = "demo.rear", Name = "Rear exhaust", SourceId = "temp.board.system", IdleTemperature = 32, LoadTemperature = 42, IdleValue = 36, LoadValue = 70 },
        new SyncCurve { Id = "demo.top", Name = "Top exhaust", FanId = "rear", Offset = -5 }
    ];

    private Calibration DemoCalibration(SimulatedFanSpec spec)
    {
        var points = new SortedSet<double>(Enumerable.Range(0, 11).Select(i => i * 10d)) { spec.StartDuty, spec.StopDuty };
        return new Calibration
        {
            StartDuty = spec.StartDuty, StopDuty = spec.StopDuty, MinRpm = spec.MinRpm, MaxRpm = spec.MaxRpm,
            Rising = points.Select(d => new CalibrationPoint(d, spec.SteadyRpm(d, true))).ToArray(),
            Falling = points.Reverse().Select(d => new CalibrationPoint(d, spec.SteadyRpm(d, false))).ToArray(),
            When = _clock.GetUtcNow()
        };
    }

    private FanState FindFan(string id) => _fans.FirstOrDefault(fan => fan.Spec.Id == id) ??
        throw new ArgumentException($"Unknown simulated fan '{id}'.", nameof(id));

    private double FirmwareDuty(FanState fan) => fan.Spec.Role switch
    {
        FanRole.Pump => 76,
        FanRole.CpuCooler => Math.Clamp(40 + (_temperature[0] - 38) * 1.4, 40, 100),
        FanRole.Gpu => Math.Clamp(35 + (_temperature[1] - 43) * 1.6, 35, 100),
        _ => Math.Clamp(36 + (_temperature[2] - 31) * 2, 36, 100)
    };

    private void AdvanceFans(double step)
    {
        foreach (var fan in _fans)
        {
            AdvanceDuty(fan, step);
            var duty = fan.ActualDuty;
            var runs = fan.Spec.PulseFromDuty is { } from && duty >= from && duty < fan.Spec.StartDuty
                ? _seconds % 2 < 1 : duty >= (fan.Spinning ? fan.Spec.StopDuty : fan.Spec.StartDuty);
            fan.Spinning = !fan.Stalled && fan.Spec.SpeedSensorId is not null && runs;
            var target = fan.Spinning ? fan.Spec.RunningRpm(duty) : 0;
            var priorRpm = fan.Rpm;
            fan.Rpm = Approach(fan.Rpm, target, fan.Spec.Inertia, step);
            AddTachPulses(fan, step, (priorRpm + fan.Rpm) / 2);
        }
    }

    private void AdvanceDuty(FanState fan, double step)
    {
        var from = _seconds - step;
        while (fan.Pending?.TryPeek(out var pending) == true && pending.When <= _seconds)
        {
            MoveDuty(fan, Math.Max(0, pending.When - from));
            from = Math.Max(from, pending.When);
            fan.ActuatorTarget = pending.Duty;
            fan.Pending.Dequeue();
        }

        MoveDuty(fan, Math.Max(0, _seconds - from));
    }

    private void MoveDuty(FanState fan, double seconds)
    {
        var target = fan.ActuatorTarget ?? (fan.Duty is not null ? fan.ActualDuty : FirmwareDuty(fan));
        if (fan.Spec.OutputRampPercentPerSecond is not double rate)
            fan.ActualDuty = target;
        else
        {
            var change = rate * seconds;
            fan.ActualDuty = Math.Abs(target - fan.ActualDuty) <= change + 1e-10
                ? target : fan.ActualDuty + Math.Clamp(target - fan.ActualDuty, -change, change);
        }
    }

    private void AddTachPulses(FanState fan, double step, double averageRpm)
    {
        var pulses = averageRpm * step / 30;
        var total = fan.PulsePhase + pulses;
        var count = (int)total;
        for (var pulse = 1; pulse <= count; pulse++)
        {
            fan.PriorPulse = fan.LastPulse;
            fan.LastPulse = _seconds - step + step * (pulse - fan.PulsePhase) / pulses;
        }

        fan.PulsePhase = total - count;
    }

    private void RefreshTachometers()
    {
        // A two-pulse tachometer reports RPM from the measured period between edges.
        // Use a 1 MHz timer, a seeded ±0.2% period jitter, and a one-second reading cadence.
        const double ticksPerSecond = 1_000_000;
        foreach (var fan in _fans)
        {
            var period = fan.LastPulse - fan.PriorPulse;
            if (_seconds - fan.LastPulse > 1 || !double.IsFinite(period) || period <= 0)
            {
                fan.TachRpm = 0;
                continue;
            }

            var ticks = Math.Max(1, Math.Round(period * ticksPerSecond * (1 + .004 * (_tachNoise.NextDouble() - .5))));
            fan.TachRpm = (int)Math.Round(30 * ticksPerSecond / ticks);
        }
    }

    private double CpuLoad => _cpuSpike ? 1.95 : .24 + .10 * Math.Sin(_seconds / 39);
    private double GpuLoad => .25 + .10 * Math.Sin(_seconds / 53 + .8);

    public IReadOnlyList<SensorReading> ReadWithTelemetry(bool forSnapshot, out IReadOnlyList<TelemetryReading> telemetry)
    {
        var cpu = Math.Min(1, CpuLoad);
        var gpu = GpuLoad;
        var noise = Math.Sin(_seconds * 1.17);
        var clock = 2900 + 2100 * cpu;
        telemetry =
        [
            new("power.cpu.package", "CPU Package", "CPU", TelemetryKind.Power, Math.Round(11 + 53 * CpuLoad + .25 * noise, 2)),
            new("clock.cpu.core1", "CPU Core #1", "CPU", TelemetryKind.Clock, Math.Round(clock + 7 * noise)),
            new("clock.cpu.core2", "CPU Core #2", "CPU", TelemetryKind.Clock, Math.Round(clock - 17 - 7 * noise)),
            new("clock.cpu.core1.effective", "CPU Core #1 (Effective)", "CPU", TelemetryKind.Clock, Math.Round(clock * (.15 + .8 * cpu) + 3 * noise)),
            new("clock.cpu.core2.effective", "CPU Core #2 (Effective)", "CPU", TelemetryKind.Clock, Math.Round(clock * (.13 + .8 * cpu) - 3 * noise)),
            new("load.cpu.total", "CPU Total", "CPU", TelemetryKind.Load, Math.Round(100 * cpu, 2)),
            new("power.gpu.board", "GPU Board", "GPU", TelemetryKind.Power, Math.Round(15 + 135 * gpu + .35 * noise, 2)),
            new("clock.gpu.core", "GPU Core", "GPU", TelemetryKind.Clock, Math.Round(550 + 2400 * gpu + 5 * noise)),
            new("clock.gpu.memory", "GPU Memory", "GPU", TelemetryKind.Clock, Math.Round(875 + 1350 * gpu + 3 * noise)),
            new("load.gpu.core", "GPU Core Load", "GPU", TelemetryKind.Load, Math.Round(100 * gpu, 2))
        ];
        return ReadSensors();
    }

    private void AdvanceTemperatures(double step)
    {
        const double ambient = 24;
        var cpuFlow = Flow(0);
        var pumpFlow = Flow(1);
        var gpuFlow = (Flow(2) + Flow(3)) / 2;
        var caseFlow = (Flow(4) + Flow(5) + Flow(6) + Flow(7) + Flow(8)) / 5;
        var cpuLoad = CpuLoad;
        var gpuLoad = GpuLoad;
        var board = ambient + (8 + 5 * gpuLoad + 2 * cpuLoad) / (.8 + .85 * caseFlow);
        var coolant = ambient + (4 + 13 * cpuLoad) / (.8 + .65 * pumpFlow + .25 * cpuFlow);
        var cpu = _temperature[3] + (5 + 49 * cpuLoad) / (.82 + .60 * cpuFlow + .42 * pumpFlow);
        var gpu = _temperature[2] + (4 + 27 * gpuLoad) / (.75 + .65 * gpuFlow);
        _temperature[0] = Approach(_temperature[0], cpu, _cpuSpike ? 2.6 : 5.8, step);
        _temperature[1] = Approach(_temperature[1], gpu, 12, step);
        _temperature[2] = Approach(_temperature[2], board, 28, step);
        _temperature[3] = Approach(_temperature[3], coolant, 30, step);
        _temperature[4] = Approach(_temperature[4], _temperature[2] + 5 / (.65 + caseFlow), 22, step);
        _temperature[5] = Approach(_temperature[5], _temperature[2] + 9 / (.70 + caseFlow), 26, step);
    }

    private double Flow(int index) => _fans[index].Rpm / _fans[index].Spec.MaxRpm;
    private static double Approach(double current, double target, double timeConstant, double step) =>
        target + (current - target) * Math.Exp(-step / timeConstant);
}
