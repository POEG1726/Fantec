using System.Collections.ObjectModel;
using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.App.ViewModels;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Fantec.App.Views;

public sealed partial class HomeView : UserControl
{
    private Session _session = null!;
    private readonly ObservableCollection<FanRow> _mainFans = [];
    private readonly ObservableCollection<FanRow> _hiddenFans = [];
    private readonly ObservableCollection<CurveRow> _curves = [];
    private readonly Dictionary<string, FanRow> _rows = [];
    private string? _selectedId;
    private string? _pendingSelect;
    private Curve? _parametersFor;
    private bool _hiddenOpen;

    public HomeView()
    {
        InitializeComponent();
        MainFans.ItemsSource = _mainFans;
        HiddenFans.ItemsSource = _hiddenFans;
        CurveList.ItemsSource = _curves;
        Editor.Committed += curve => _ = _session.EditAsync(c => c.UpsertCurveAsync(curve));
    }

    /// <summary>Asks the window to open the sensor panel. The string is the curve that needs a source, or null to browse.</summary>
    public event Action<string?>? SensorsRequested;

    public void Attach(Session session)
    {
        _session = session;
        session.DocumentChanged += LoadDocument;
        session.SnapshotChanged += UpdateLive;
    }

    private Curve? Selected => _session.Curve(_selectedId);

    private void LoadDocument()
    {
        var document = _session.Document;
        var choices = new List<Choice> { new(null, "No curve"), new(FanRow.ManualId, "Manual") };
        choices.AddRange(document.Curves.Select(c => new Choice(c.Id, c.Name)));
        foreach (var fan in document.Fans)
        {
            if (!_rows.TryGetValue(fan.Id, out var row)) _rows[fan.Id] = row = new FanRow(fan.Id, _session);
            row.Load(fan, choices);
        }

        Sync(_curves, document.Curves.Select(c => c.Id), r => r.Id, id => new CurveRow(id));
        foreach (var row in _curves) row.Load(_session.Curve(row.Id)!);
        NoCurves.Visibility = _curves.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_pendingSelect is not null && document.Curves.Any(c => c.Id == _pendingSelect))
        {
            _selectedId = _pendingSelect;
            _pendingSelect = null;
        }
        if (Selected is null) _selectedId = document.Curves.Count > 0 ? document.Curves[0].Id : null;
        ShowSelected();
        UpdateLive();
    }

    private void UpdateLive()
    {
        var snapshot = _session.Snapshot;
        var readings = snapshot.Fans.ToDictionary(f => f.Id);
        var ordered = _session.Document.Fans.OrderBy(f => f.Order).ToList();
        bool Hidden(Fan f) => readings.TryGetValue(f.Id, out var r)
            ? r.InHiddenGroup : f.Hidden || (_session.Document.Settings.HideUnpaired && f.SpeedSensorId is null);
        Sync(_mainFans, ordered.Where(f => !Hidden(f)).Select(f => f.Id), r => r.Id, id => _rows[id]);
        Sync(_hiddenFans, ordered.Where(Hidden).Select(f => f.Id), r => r.Id, id => _rows[id]);
        foreach (var row in _mainFans.Concat(_hiddenFans)) row.Update(readings.GetValueOrDefault(row.Id));
        NoFans.Text = _hiddenFans.Count == 0
            ? "No controllable fans found. Motherboard and CPU access needs the PawnIO driver from pawnio.eu. Install it and restart the PC."
            : "No paired fans yet. Use Pair in the title bar to match fans with their speed sensors, or open the hidden group below.";
        NoFans.Visibility = _mainFans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenToggle.Visibility = _hiddenFans.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        HiddenLabel.Text = $"Hidden ({_hiddenFans.Count})";
        FanCount.Text = _mainFans.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

        var curveReadings = snapshot.Curves.ToDictionary(c => c.Id);
        foreach (var row in _curves)
            if (_session.Curve(row.Id) is { } curve) row.Update(_session, curve, curveReadings.GetValueOrDefault(row.Id));
        if (_selectedId is not null) Editor.SetInput(curveReadings.GetValueOrDefault(_selectedId)?.Input);
    }

    /// <summary>Makes the collection match the wanted ids in order without recreating unchanged rows.</summary>
    private static void Sync<T>(ObservableCollection<T> rows, IEnumerable<string> wanted, Func<T, string> key, Func<string, T> create)
    {
        var index = 0;
        foreach (var id in wanted)
        {
            var found = -1;
            for (var i = index; i < rows.Count; i++) if (key(rows[i]) == id) { found = i; break; }
            if (found < 0) rows.Insert(index, create(id));
            else if (found != index) rows.Move(found, index);
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }

    private void ShowSelected()
    {
        foreach (var row in _curves) row.Selected = row.Id == _selectedId;
        foreach (var fan in _session.Document.Fans)
            if (_rows.TryGetValue(fan.Id, out var row)) row.Highlighted = _selectedId is not null && fan.CurveId == _selectedId && fan.ManualDuty is null;

        var curve = Selected;
        EditorArea.Visibility = curve is null ? Visibility.Collapsed : Visibility.Visible;
        EditorHint.Visibility = EditorArea.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (curve is null) { _parametersFor = null; return; }
        if (CurveName.FocusState == FocusState.Unfocused) CurveName.Text = curve.Name;
        CurveType.Text = CurveShape.TypeName(curve) + (curve.Unit == CurveUnit.Rpm ? ", RPM" : "");
        var plotted = curve is not (MixCurve or SyncCurve);
        Editor.Visibility = plotted ? Visibility.Visible : Visibility.Collapsed;
        NoPlot.Visibility = plotted ? Visibility.Collapsed : Visibility.Visible;
        if (plotted)
        {
            var input = _session.Snapshot.Curves.FirstOrDefault(c => c.Id == curve.Id)?.Input;
            Editor.Show(curve, [], input, MaxValue(curve), t => _session.Temperature(t));
        }
        if (!ReferenceEquals(_parametersFor, curve)) BuildParameters(curve);
    }

    private double MaxValue(Curve curve)
    {
        if (curve.Unit == CurveUnit.Percent) return 100;
        var max = _session.Document.Fans.Where(f => f.CurveId == curve.Id && f.Calibration is not null)
            .Select(f => f.Calibration!.MaxRpm).DefaultIfEmpty(3000).Max();
        return Math.Ceiling(max / 100) * 100;
    }

    private void Save(Func<Curve, Curve> change)
    {
        if (Selected is not { } curve) return;
        var next = change(curve);
        _parametersFor = next;                 // keep focus in the edited box; the echo must not rebuild the panel
        _ = _session.EditAsync(async c =>
        {
            var document = await c.UpsertCurveAsync(next);
            _parametersFor = document.Curves.FirstOrDefault(x => x.Id == next.Id);
            return document;
        });
    }

    private void BuildParameters(Curve curve)
    {
        _parametersFor = curve;
        Parameters.Children.Clear();
        NoPlot.Children.Clear();
        void Add(UIElement e) => Parameters.Children.Add(e);
        var max = MaxValue(curve);
        var unit = curve.Unit == CurveUnit.Rpm ? "RPM" : "%";

        if (CurveShape.HasSource(curve))
        {
            var button = new Button
            {
                Content = _session.SensorName(CurveShape.SourceOf(curve)),
                HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 13, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            button.Click += (_, _) => SensorsRequested?.Invoke(curve.Id);
            Add(FormRow.Note("Temperature source"));
            Add(button);
        }

        switch (curve)
        {
            case GraphCurve g:
                Add(FormRow.Number("Range from °C", g.RangeMin, -20, 119, 1, v => Save(x => ((GraphCurve)x) with { RangeMin = v })));
                Add(FormRow.Number("Range to °C", g.RangeMax, 1, 150, 1, v => Save(x => ((GraphCurve)x) with { RangeMax = v })));
                AddDamping(g.Damping, f => Save(x => ((GraphCurve)x) with { Damping = f(((GraphCurve)x).Damping) }));
                Add(FormRow.Note("Double-click adds a point. Right-click or Delete removes one."));
                break;
            case LinearCurve l:
                Add(FormRow.Number("Min. temp. °C", l.MinTemperature, 0, 119, 1, v => Save(x => ((LinearCurve)x) with { MinTemperature = v })));
                Add(FormRow.Number("Max. temp. °C", l.MaxTemperature, 1, 120, 1, v => Save(x => ((LinearCurve)x) with { MaxTemperature = v })));
                Add(FormRow.Number("Min. speed " + unit, l.MinValue, 0, max, 1, v => Save(x => ((LinearCurve)x) with { MinValue = v })));
                Add(FormRow.Number("Max. speed " + unit, l.MaxValue, 0, max, 1, v => Save(x => ((LinearCurve)x) with { MaxValue = v })));
                AddDamping(l.Damping, f => Save(x => ((LinearCurve)x) with { Damping = f(((LinearCurve)x).Damping) }));
                break;
            case TriggerCurve t:
                Add(FormRow.Number("Idle temperature °C", t.IdleTemperature, 0, 119, 1, v => Save(x => ((TriggerCurve)x) with { IdleTemperature = v })));
                Add(FormRow.Number("Load temperature °C", t.LoadTemperature, 1, 120, 1, v => Save(x => ((TriggerCurve)x) with { LoadTemperature = v })));
                Add(FormRow.Number("Idle speed " + unit, t.IdleValue, 0, max, 1, v => Save(x => ((TriggerCurve)x) with { IdleValue = v })));
                Add(FormRow.Number("Load speed " + unit, t.LoadValue, 0, max, 1, v => Save(x => ((TriggerCurve)x) with { LoadValue = v })));
                Add(FormRow.Number("Response up s", t.ResponseUp, 0, 600, 0.5, v => Save(x => ((TriggerCurve)x) with { ResponseUp = v })));
                Add(FormRow.Number("Response down s", t.ResponseDown, 0, 600, 0.5, v => Save(x => ((TriggerCurve)x) with { ResponseDown = v })));
                break;
            case FlatCurve f:
                Add(FormRow.Number("Speed " + unit, f.Value, 0, max, 1, v => Save(x => ((FlatCurve)x) with { Value = v })));
                break;
            case AutoCurve a:
                Add(FormRow.Number("Idle temperature °C", a.IdleTemperature, 0, 119, 1, v => Save(x => ((AutoCurve)x) with { IdleTemperature = v })));
                Add(FormRow.Number("Load temperature °C", a.LoadTemperature, 1, 120, 1, v => Save(x => ((AutoCurve)x) with { LoadTemperature = v })));
                Add(FormRow.Number("Min. speed " + unit, a.MinValue, 0, max, 1, v => Save(x => ((AutoCurve)x) with { MinValue = v })));
                Add(FormRow.Number("Max. speed " + unit, a.MaxValue, 0, max, 1, v => Save(x => ((AutoCurve)x) with { MaxValue = v })));
                Add(FormRow.Number("Step " + unit, a.Step, 0.1, 50, 0.5, v => Save(x => ((AutoCurve)x) with { Step = v })));
                Add(FormRow.Number("Deadband °C", a.Deadband, 0.5, 30, 0.5, v => Save(x => ((AutoCurve)x) with { Deadband = v })));
                Add(FormRow.Number("Response time s", a.ResponseTime, 0.5, 600, 0.5, v => Save(x => ((AutoCurve)x) with { ResponseTime = v })));
                break;
            case MixCurve m:
                BuildMix(m);
                break;
            case SyncCurve s:
                var fans = new List<(string? Value, string Name)> { (null, "Choose a fan") };
                fans.AddRange(_session.Document.Fans.Select(x => ((string?)x.Id, x.DisplayName)));
                NoPlot.Children.Add(FormRow.Combo("Follow", fans, s.FanId, v => Save(x => ((SyncCurve)x) with { FanId = v }), width: 200));
                NoPlot.Children.Add(FormRow.Number("Offset %", s.Offset, -100, 100, 1, v => Save(x => ((SyncCurve)x) with { Offset = v })));
                NoPlot.Children.Add(FormRow.Toggle("Proportional offset", s.OffsetMode == OffsetMode.Proportional,
                    v => Save(x => ((SyncCurve)x) with { OffsetMode = v ? OffsetMode.Proportional : OffsetMode.Absolute })));
                break;
        }

        Add(FormRow.Toggle("RPM mode", curve.Unit == CurveUnit.Rpm,
            v => Save(x => x with { Unit = v ? CurveUnit.Rpm : CurveUnit.Percent }), "Needs calibrated fans."));
        var users = string.Join(", ", _session.Document.Fans.Where(f => f.CurveId == curve.Id && f.ManualDuty is null).Select(f => f.DisplayName));
        Add(FormRow.Note("Used by: " + (users.Length == 0 ? "none" : users)));
    }

    private void AddDamping(Damping d, Action<Func<Damping, Damping>> save)
    {
        Parameters.Children.Add(FormRow.Number("Hysteresis up °C", d.HysteresisUp, 0, 50, 0.5, v => save(x => x with { HysteresisUp = v })));
        Parameters.Children.Add(FormRow.Number("Hysteresis down °C", d.HysteresisDown, 0, 50, 0.5, v => save(x => x with { HysteresisDown = v })));
        Parameters.Children.Add(FormRow.Number("Response up s", d.ResponseUp, 0, 600, 0.5, v => save(x => x with { ResponseUp = v })));
        Parameters.Children.Add(FormRow.Number("Response down s", d.ResponseDown, 0, 600, 0.5, v => save(x => x with { ResponseDown = v })));
        Parameters.Children.Add(FormRow.Toggle("Ignore at limits", d.IgnoreAtLimits, v => save(x => x with { IgnoreAtLimits = v }),
            "Skip hysteresis and response time at the lowest and highest temperature of the curve."));
    }

    private void BuildMix(MixCurve mix)
    {
        NoPlot.Children.Add(FormRow.Combo("Function", Enum.GetValues<MixFunction>().Select(f => (f, f.ToString())).ToList(), mix.Function,
            v => Save(x => ((MixCurve)x) with { Function = v })));
        foreach (var other in _session.Document.Curves.Where(c => c.Id != mix.Id))
        {
            var box = new CheckBox { Content = other.Name, IsChecked = mix.CurveIds.Contains(other.Id), FontSize = 13 };
            var id = other.Id;
            box.Click += (_, _) => Save(x =>
            {
                var m = (MixCurve)x;
                return m with { CurveIds = box.IsChecked == true ? [.. m.CurveIds.Append(id).Distinct()] : [.. m.CurveIds.Where(c => c != id)] };
            });
            NoPlot.Children.Add(box);
        }
    }

    private void OnSelectCurve(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CurveRow row) return;
        _selectedId = row.Id;
        ShowSelected();
    }

    private async void OnNewCurve(object sender, RoutedEventArgs e)
    {
        var kind = (string)((MenuFlyoutItem)sender).Tag;
        var id = Guid.NewGuid().ToString("N");
        var source = _session.Document.Settings.PinnedSensors.FirstOrDefault()
            ?? _session.Snapshot.Sensors.FirstOrDefault(s => s.Kind == SensorKind.Temperature)?.Id;
        var name = UniqueName(char.ToUpperInvariant(kind[0]) + kind[1..]);
        Curve curve = kind switch
        {
            "linear" => new LinearCurve { Id = id, Name = name, SourceId = source },
            "mix" => new MixCurve { Id = id, Name = name },
            "trigger" => new TriggerCurve { Id = id, Name = name, SourceId = source },
            "flat" => new FlatCurve { Id = id, Name = name },
            "sync" => new SyncCurve { Id = id, Name = name },
            "auto" => new AutoCurve { Id = id, Name = name, SourceId = source },
            _ => new GraphCurve { Id = id, Name = name, SourceId = source, Points = [new(30, 25), new(50, 35), new(65, 55), new(80, 100)] },
        };
        _pendingSelect = id;
        await _session.EditAsync(c => c.UpsertCurveAsync(curve));
    }

    private string UniqueName(string stem)
    {
        var names = _session.Document.Curves.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(stem)) return stem;
        for (var i = 2; ; i++) if (!names.Contains($"{stem} {i}")) return $"{stem} {i}";
    }

    private async void OnDuplicateCurve(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } curve) return;
        var copy = curve with { Id = Guid.NewGuid().ToString("N"), Name = UniqueName(curve.Name + " copy") };
        _pendingSelect = copy.Id;
        await _session.EditAsync(c => c.UpsertCurveAsync(copy));
    }

    private async void OnDeleteCurve(object sender, RoutedEventArgs e)
    {
        if (Selected is { } curve) await _session.EditAsync(c => c.DeleteCurveAsync(curve.Id));   // undo brings it back
    }

    private void OnRenameCurve(object sender, RoutedEventArgs e)
    {
        var name = CurveName.Text.Trim();
        if (Selected is { } curve && name.Length > 0 && name != curve.Name) Save(x => x with { Name = name });
    }

    private void OnCurveNameKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) OnRenameCurve(sender, e);
    }

    private void OnCurveChosen(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: FanRow row, SelectedItem: Choice choice, IsDropDownOpen: var open } combo
            && (open || combo.FocusState == FocusState.Keyboard || combo.FocusState == FocusState.Pointer))
            row.Choice = choice;
    }

    private void OnComboLoaded(object sender, RoutedEventArgs e) => Look.HidePill(sender, e);

    private void OnManualReleased(object sender, PointerRoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as FanRow)?.CommitManual();
    private void OnManualKeyUp(object sender, KeyRoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as FanRow)?.CommitManual();

    // Menu items are not in the card's tree, so the opening menu hands each item its fan through Tag.
    private void OnFanMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        var row = (menu.Target as FrameworkElement)?.DataContext as FanRow;
        foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
        {
            item.Tag = row;
            if (item.Text is "Hide" or "Show") item.Text = _session.Fan(row?.Id)?.Hidden == true ? "Show" : "Hide";
        }
    }

    private static FanRow? MenuFan(object sender) => (sender as FrameworkElement)?.Tag as FanRow;

    private async void OnFanDetails(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is { } row) await FanDialog.ShowAsync(_session, row.Id, XamlRoot);
    }

    private async void OnRenameFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is not { } row || _session.Fan(row.Id) is not { } fan) return;
        var box = new TextBox { Text = fan.DisplayName, Width = 320, MaxLength = 40 };
        if (await Dialogs.Create(XamlRoot, "Rename fan", box, "Rename", "Cancel").OpenAsync() == ContentDialogResult.Primary && box.Text.Trim().Length > 0
            && _session.Fan(row.Id) is { } current)
            await _session.EditAsync(c => c.UpsertFanAsync(current with { Name = box.Text.Trim() }));
    }

    private async void OnHideFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is { } row && _session.Fan(row.Id) is { } fan) await _session.EditAsync(c => c.UpsertFanAsync(fan with { Hidden = !fan.Hidden }));
    }

    private async void OnIdentifyFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is { } row) await _session.RunAsync(() => _session.Client.OverrideFanAsync(row.Id, 100, 5));
    }

    private void OnToggleFanDetails(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FanRow row) row.Expanded = !row.Expanded;
    }

    private void OnToggleHidden(object sender, RoutedEventArgs e)
    {
        _hiddenOpen = !_hiddenOpen;
        HiddenFans.Visibility = _hiddenOpen ? Visibility.Visible : Visibility.Collapsed;
        HiddenChevron.Glyph = _hiddenOpen ? "" : "";
    }
}
