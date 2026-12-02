using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Fantec.App.ViewModels;

public sealed partial class SensorTile(string id) : Observable
{
    private string _name = "", _value = "–", _range = "";
    public string Id { get; } = id;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Value { get => _value; set => Set(ref _value, value); }
    public string Range { get => _range; set => Set(ref _range, value); }

    public void Update(Session session)
    {
        var sensor = session.Sensor(Id);
        Name = session.SensorName(Id);
        Value = session.Temperature(sensor?.Value);
        Range = sensor is null ? "" : $"{session.TemperatureShort(sensor.Min)} – {session.TemperatureShort(sensor.Max)}";
    }
}

public sealed record Choice(string? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class FanRow(string id, Session session) : Observable
{
    public const string ManualId = "\u0001manual";

    private string _name = "", _duty = "–", _rpm = "–", _offset = "", _stepUp = "", _stepDown = "", _minimum = "", _status = "";
    private bool _enabled, _highlighted, _isManual, _alert;
    private double _dutyValue, _manualDuty;
    private IReadOnlyList<Choice> _choices = [];
    private Choice? _choice;
    private bool _loading;
    private bool? _wantEnabled;
    private bool _sendingEnabled;

    public string Id { get; } = id;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Duty { get => _duty; private set => Set(ref _duty, value); }
    public string Rpm { get => _rpm; private set => Set(ref _rpm, value); }
    public string Offset { get => _offset; private set => Set(ref _offset, value); }
    public string StepUp { get => _stepUp; private set => Set(ref _stepUp, value); }
    public string StepDown { get => _stepDown; private set => Set(ref _stepDown, value); }
    public string Minimum { get => _minimum; private set => Set(ref _minimum, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public double DutyValue { get => _dutyValue; private set => Set(ref _dutyValue, value); }
    public bool IsManual { get => _isManual; private set { if (Set(ref _isManual, value)) { Raise(nameof(ManualVisibility)); Raise(nameof(BarVisibility)); } } }
    public Visibility ManualVisibility => IsManual ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => IsManual ? Visibility.Collapsed : Visibility.Visible;
    public double RowOpacity => Highlighted ? 1 : 0;
    public bool Alert { get => _alert; private set { if (Set(ref _alert, value)) Raise(nameof(AlertVisibility)); } }
    public Visibility AlertVisibility => Alert ? Visibility.Visible : Visibility.Collapsed;
    public bool Highlighted { get => _highlighted; set { if (Set(ref _highlighted, value)) Raise(nameof(RowOpacity)); } }
    public IReadOnlyList<Choice> Choices { get => _choices; private set => Set(ref _choices, value); }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!Set(ref _enabled, value) || _loading) return;
            _wantEnabled = value;
            if (!_sendingEnabled) _ = SendEnabledAsync();
        }
    }

    // Clicks made while a change is on its way fold into one follow-up, so the switch ends on the last click.
    private async Task SendEnabledAsync()
    {
        _sendingEnabled = true;
        while (_wantEnabled is { } want)
        {
            _wantEnabled = null;
            if (session.Fan(Id) is { } fan && fan.Enabled != want)
                await session.EditAsync(c => c.UpsertFanAsync(fan with { Enabled = want }));
        }
        _sendingEnabled = false;
        if (session.Fan(Id) is { } current)
        {
            _loading = true;
            Enabled = current.Enabled;
            _loading = false;
        }
    }

    public Choice? Choice
    {
        get => _choice;
        set
        {
            if (value is null || !Set(ref _choice, value) || _loading || session.Fan(Id) is not { } fan) return;
            var next = value.Id == ManualId
                ? fan with { ManualDuty = fan.ManualDuty ?? 50, Enabled = true }
                : fan with { ManualDuty = null, CurveId = value.Id, Enabled = fan.Enabled || value.Id is not null };
            _ = session.EditAsync(c => c.UpsertFanAsync(next));
        }
    }

    public double ManualDuty { get => _manualDuty; set => Set(ref _manualDuty, value); }

    public void CommitManual()
    {
        if (session.Fan(Id) is { ManualDuty: not null } fan && Math.Abs(fan.ManualDuty.Value - ManualDuty) >= 0.5)
            _ = session.EditAsync(c => c.UpsertFanAsync(fan with { ManualDuty = Math.Round(ManualDuty) }));
    }

    public void Load(Fan fan, IReadOnlyList<Choice> choices)
    {
        _loading = true;
        Name = fan.DisplayName;
        if (!_sendingEnabled) Enabled = fan.Enabled;
        IsManual = fan.ManualDuty is not null;
        if (fan.ManualDuty is { } manual) ManualDuty = manual;
        // A new list resets the combo box, so replace it only when the curves changed.
        if (!Choices.SequenceEqual(choices)) Choices = choices;
        var wanted = fan.ManualDuty is not null ? ManualId : fan.CurveId;
        Choice = Choices.FirstOrDefault(c => c.Id == wanted) ?? Choices[0];
        Raise(nameof(Choice));
        Offset = fan.Offset == 0 ? "0" : $"{fan.Offset:+0.#;−0.#}{(fan.OffsetMode == OffsetMode.Proportional ? " % rel" : " %")}";
        StepUp = $"{fan.StepUp:0.#} %/s";
        StepDown = $"{fan.StepDown:0.#} %/s";
        Minimum = $"{(fan.Role == FanRole.Pump ? Math.Max(fan.MinDuty, session.Document.Settings.PumpMinimumDuty) : fan.MinDuty):0.#} %";
        _loading = false;
    }

    public void Update(FanReading? reading)
    {
        Duty = reading?.Status == FanStatus.Firmware ? reading.Actual is { } a ? $"{a:0} %" : "Auto" : reading?.Duty is { } d ? $"{d:0} %" : "–";
        DutyValue = reading?.Duty ?? reading?.Actual ?? 0;
        Rpm = reading?.Rpm is { } rpm ? $"{rpm:0} RPM" : "–";
        Alert = reading?.Status is FanStatus.SensorMissing or FanStatus.Critical;
        Status = reading?.Status switch
        {
            FanStatus.SensorMissing => "Temperature source is missing, running at 100 %",
            FanStatus.Critical => "Critical temperature, running at 100 %",
            _ => "",
        };
    }
}

public sealed partial class CurveRow(string id) : Observable
{
    private string _name = "", _source = "", _output = "–";
    private bool _selected;
    private PointCollection _points = [];
    public string Id { get; } = id;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Source { get => _source; private set => Set(ref _source, value); }
    public string Output { get => _output; private set => Set(ref _output, value); }
    public PointCollection Points { get => _points; private set => Set(ref _points, value); }
    public bool Selected { get => _selected; set { if (Set(ref _selected, value)) Raise(nameof(SelectedOpacity)); } }
    public double SelectedOpacity => Selected ? 1 : 0;

    public void Load(Curve curve)
    {
        Name = curve.Name;
        var shape = CurveShape.Of(curve);
        var max = curve.Unit == CurveUnit.Percent ? 100 : Math.Max(1, shape.Line.Count == 0 ? 1 : shape.Line.Max(p => p.Value));
        var points = new PointCollection();
        foreach (var p in shape.Line)
            points.Add(new Point((p.Temperature - shape.RangeMin) / Math.Max(1, shape.RangeMax - shape.RangeMin) * 52, (1 - p.Value / max) * 24));
        Points = points;
    }

    public void Update(Session session, Curve curve, CurveReading? reading)
    {
        Source = curve switch
        {
            MixCurve m => $"{m.Function} of {m.CurveIds.Count}",
            FlatCurve => "Fixed speed",
            SyncCurve s => "Follows " + (session.Fan(s.FanId)?.DisplayName ?? "nothing"),
            _ => session.SensorName(CurveShape.SourceOf(curve)) + " · " + session.Temperature(reading?.Input),
        };
        Output = reading?.Output is { } v ? curve.Unit == CurveUnit.Rpm ? $"{v:0} RPM" : $"{v:0} %" : "–";
    }
}

public sealed partial class SlotRow : Observable
{
    public const int LastUnsavedIndex = -1;
    public required int Index { get; init; }
    public required string Name { get; init; }
    public required string Status { get; init; }
    public required bool HasData { get; init; }
    public required bool Active { get; init; }
    public bool IsLastUnsaved => Index == LastUnsavedIndex;
    public Visibility SaveVisibility => IsLastUnsaved ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MenuVisibility => IsLastUnsaved ? Visibility.Collapsed : Visibility.Visible;
    public double ActiveOpacity => Active ? 1 : 0;
    public string LoadLabel => "Load " + Name;
    public string SaveLabel => "Save current setup to " + Name;
}
