using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Fantec.App.ViewModels;

public sealed record Choice(string? Id, string Name)
{
    public override string ToString() => Name;
}

public enum FanState { Ok, Manual, Firmware, Alert }

public sealed partial class FanRow(string id, Session session) : Observable
{
    public const string ManualId = "\u0001manual";

    private string _name = "", _duty = "–", _rpm = "–", _stateText = "–";
    private string? _status;
    private bool _enabled, _highlighted, _isManual, _expanded, _proportional;
    private double _dutyValue, _manualDuty, _stepUp, _stepDown, _start, _stop, _offset, _minimum, _maximum;
    private FanState _state = FanState.Firmware;
    private IReadOnlyList<Choice> _choices = [];
    private Choice? _choice;
    private bool _loading;
    private bool? _wantEnabled;
    private bool _sendingEnabled;

    public string Id { get; } = id;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Duty { get => _duty; private set => Set(ref _duty, value); }
    public string Rpm { get => _rpm; private set => Set(ref _rpm, value); }
    public string? Status { get => _status; private set => Set(ref _status, value); }
    public string StateText { get => _stateText; private set => Set(ref _stateText, value); }
    public FanState State { get => _state; private set { if (Set(ref _state, value)) Raise(nameof(Alert)); } }
    public bool Alert => State == FanState.Alert;
    public double DutyValue { get => _dutyValue; private set => Set(ref _dutyValue, value); }
    public bool IsManual { get => _isManual; private set { if (Set(ref _isManual, value)) { Raise(nameof(ManualVisibility)); Raise(nameof(BarVisibility)); } } }
    public Visibility ManualVisibility => IsManual ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => IsManual ? Visibility.Collapsed : Visibility.Visible;
    public bool Highlighted { get => _highlighted; set => Set(ref _highlighted, value); }
    public IReadOnlyList<Choice> Choices { get => _choices; private set => Set(ref _choices, value); }

    public bool Expanded
    {
        get => _expanded;
        set { if (Set(ref _expanded, value)) { Raise(nameof(DetailsVisibility)); Raise(nameof(ChevronGlyph)); } }
    }
    public Visibility DetailsVisibility => Expanded ? Visibility.Visible : Visibility.Collapsed;
    public string ChevronGlyph => Expanded ? "" : "";

    public double StepUpValue { get => _stepUp; set { if (Set(ref _stepUp, value)) Commit(value, f => f.StepUp, f => f with { StepUp = value }, v => _stepUp = v); } }
    public double StepDownValue { get => _stepDown; set { if (Set(ref _stepDown, value)) Commit(value, f => f.StepDown, f => f with { StepDown = value }, v => _stepDown = v); } }
    public double StartValue { get => _start; set { if (Set(ref _start, value)) Commit(value, f => f.StartDuty, f => f with { StartDuty = value }, v => _start = v); } }
    public double StopValue { get => _stop; set { if (Set(ref _stop, value)) Commit(value, f => f.StopDuty, f => f with { StopDuty = value }, v => _stop = v); } }
    public double OffsetValue { get => _offset; set { if (Set(ref _offset, value)) Commit(value, f => f.Offset, f => f with { Offset = value }, v => _offset = v); } }
    public double MinimumValue { get => _minimum; set { if (Set(ref _minimum, value)) Commit(value, f => f.MinDuty, f => f with { MinDuty = value }, v => _minimum = v); } }
    public double MaximumValue { get => _maximum; set { if (Set(ref _maximum, value)) Commit(value, f => f.MaxDuty, f => f with { MaxDuty = value }, v => _maximum = v); } }

    public bool ProportionalOffset
    {
        get => _proportional;
        set
        {
            if (!Set(ref _proportional, value) || _loading || session.Fan(Id) is not { } fan) return;
            var mode = value ? OffsetMode.Proportional : OffsetMode.Absolute;
            if (fan.OffsetMode != mode) _ = session.EditAsync(c => c.UpsertFanAsync(fan with { OffsetMode = mode }));
        }
    }

    // A reload sets the same value again, which is ignored, so loading never writes back.
    private void Commit(double value, Func<Fan, double> current, Func<Fan, Fan> change, Action<double> field,
        [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        if (_loading || session.Fan(Id) is not { } fan) return;
        if (double.IsNaN(value))
        {
            // A cleared box shows the fan's value again. Later, so the box does not ignore a change made inside its own event.
            var saved = current(fan);
            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() => { field(saved); Raise(property); });
            return;
        }
        if (current(fan) == value) return;
        _ = session.EditAsync(c => c.UpsertFanAsync(change(fan)));
    }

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
    public bool Dragging { get; set; }                 // the manual slider is held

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
        if (fan.ManualDuty is { } manual && !Dragging) ManualDuty = manual;
        if (!_choices.SequenceEqual(choices)) Choices = choices;   // resetting a ComboBox's items on every edit is costly and closes an open list
        var wanted = fan.ManualDuty is not null ? ManualId : fan.CurveId;
        Choice = Choices.FirstOrDefault(c => c.Id == wanted) ?? Choices[0];
        Raise(nameof(Choice));
        StepUpValue = fan.StepUp;
        StepDownValue = fan.StepDown;
        StartValue = fan.StartDuty;
        StopValue = fan.StopDuty;
        OffsetValue = fan.Offset;
        MinimumValue = fan.MinDuty;
        MaximumValue = fan.MaxDuty;
        ProportionalOffset = fan.OffsetMode == OffsetMode.Proportional;
        _loading = false;
    }

    public void Update(FanReading? reading)
    {
        Duty = reading?.Status == FanStatus.Firmware ? reading.Actual is { } a ? $"{a:0} %" : "Auto" : reading?.Duty is { } d ? $"{d:0} %" : "–";
        DutyValue = reading?.Duty ?? reading?.Actual ?? 0;
        Rpm = reading?.Rpm is { } rpm ? $"{rpm:0} RPM" : "–";
        (StateText, State) = reading?.Status switch
        {
            FanStatus.Following => ("Following", FanState.Ok),
            FanStatus.Manual => ("Manual", FanState.Manual),
            FanStatus.Firmware => ("Motherboard", FanState.Firmware),
            FanStatus.Override => ("Override", FanState.Ok),
            FanStatus.Boost => ("Boost", FanState.Ok),
            FanStatus.Calibrating => ("Calibrating", FanState.Ok),
            FanStatus.SensorMissing => ("Sensor missing", FanState.Alert),
            FanStatus.Critical => ("Critical", FanState.Alert),
            _ => ("–", FanState.Firmware),
        };
        Status = reading?.Status switch
        {
            FanStatus.SensorMissing => "Temperature source is missing, running at 100 %",
            FanStatus.Critical => "Critical temperature, running at 100 %",
            _ => null,
        };
    }
}

public sealed record CurvePlot(CurveShape Shape, double MaxValue);

public sealed record CurveReadingPoint(double? Input, double? Output);

public sealed partial class CurveRow(string id) : Observable
{
    public static IReadOnlyList<MixFunction> Functions { get; } = Enum.GetValues<MixFunction>();

    private string _name = "", _typeGlyph = "\uE9D2", _sourceText = "", _members = "", _output = "–";
    private bool _hasSource, _isMix, _isPlotted;
    private int _functionIndex;
    private CurvePlot? _plot;
    private CurveReadingPoint? _reading;
    public string Id { get; } = id;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string TypeGlyph { get => _typeGlyph; private set => Set(ref _typeGlyph, value); }
    public string SourceText { get => _sourceText; private set => Set(ref _sourceText, value); }
    public string Members { get => _members; private set => Set(ref _members, value); }
    public string Output { get => _output; private set => Set(ref _output, value); }
    public bool HasSource { get => _hasSource; private set { if (Set(ref _hasSource, value)) { Raise(nameof(SourceButtonVisibility)); Raise(nameof(SourceTextVisibility)); } } }
    public bool IsMix { get => _isMix; private set { if (Set(ref _isMix, value)) { Raise(nameof(MixVisibility)); Raise(nameof(SourceTextVisibility)); Raise(nameof(SpacerVisibility)); } } }
    public bool IsPlotted { get => _isPlotted; private set { if (Set(ref _isPlotted, value)) { Raise(nameof(PlotVisibility)); Raise(nameof(SpacerVisibility)); } } }
    public MixFunction Function => Functions[_functionIndex];
    public int FunctionIndex { get => _functionIndex; private set => Set(ref _functionIndex, value); }
    public CurvePlot? Plot { get => _plot; private set => Set(ref _plot, value); }
    public CurveReadingPoint? Reading { get => _reading; private set => Set(ref _reading, value); }
    public Visibility SourceButtonVisibility => HasSource ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MixVisibility => IsMix ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SourceTextVisibility => HasSource || IsMix ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlotVisibility => IsPlotted ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SpacerVisibility => IsPlotted || IsMix ? Visibility.Collapsed : Visibility.Visible;

    public void Load(Session session, Curve curve)
    {
        Name = curve.Name;
        HasSource = CurveShape.HasSource(curve);
        IsMix = curve is MixCurve;
        IsPlotted = curve is not (MixCurve or SyncCurve);
        TypeGlyph = curve switch { MixCurve => "\uE8CB", SyncCurve => "\uE895", _ => "\uE9D2" };
        if (curve is MixCurve m)
        {
            FunctionIndex = Math.Max(0, Functions.ToList().IndexOf(m.Function));
            Members = string.Join(Environment.NewLine, m.CurveIds.Select(id => session.Curve(id)?.Name).OfType<string>());
        }
        var shape = CurveShape.Of(curve);
        var max = curve.Unit == CurveUnit.Percent ? 100 : Math.Max(1, shape.Line.Count == 0 ? 1 : shape.Line.Max(p => p.Value));
        // Redraw the mini graph only when its line changed: the lists inside CurveShape compare by reference.
        if (Plot is not { } old || old.MaxValue != max || old.Shape.RangeMin != shape.RangeMin || old.Shape.RangeMax != shape.RangeMax || !old.Shape.Line.SequenceEqual(shape.Line))
            Plot = new CurvePlot(shape, max);
    }

    public void Update(Session session, Curve curve, CurveReading? reading)
    {
        SourceText = curve switch
        {
            MixCurve m => $"{m.Function} of {m.CurveIds.Count}",
            FlatCurve => "Fixed speed",
            SyncCurve s => "Follows " + (session.Fan(s.FanId)?.DisplayName ?? "nothing"),
            _ => session.Temperature(reading?.Input) + " · " + session.SensorName(CurveShape.SourceOf(curve)),
        };
        Output = reading?.Output is { } v ? curve.Unit == CurveUnit.Rpm ? $"{v:0} RPM" : $"{v:0} %" : "–";
        Reading = new CurveReadingPoint(reading?.Input, reading?.Output);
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
