using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.App.ViewModels;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Fantec.App.Views;

/// <summary>Edits one curve. Changes commit live, so the dialog only has Close; undo works while it is open.</summary>
public sealed class CurveDialog
{
    private readonly Session _session;
    private readonly Action<string> _pickSource;
    private readonly TextBox _name = new() { MinWidth = 120, MaxWidth = 260, Height = 32, HorizontalAlignment = HorizontalAlignment.Left, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly TextBlock _type = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly CurveEditor _editor = new();
    private readonly StackPanel _noPlot = new() { VerticalAlignment = VerticalAlignment.Center, Spacing = 8 };
    private readonly StackPanel _parameters = new() { Spacing = 6, Padding = new Thickness(0, 0, 12, 0) };
    private ContentDialog _dialog = null!;
    private string _curveId;
    private Curve? _parametersFor;
    private int _saving;                       // own saves in flight; the service may push them back before the reply
    private CurveDialog(Session session, string curveId, Action<string> pickSource)
    {
        _session = session;
        _curveId = curveId;
        _pickSource = pickSource;
    }

    public static async Task ShowAsync(Session session, string curveId, XamlRoot root, Action<string> pickSource)
    {
        if (session.Curve(curveId) is null) return;
        var dialog = new CurveDialog(session, curveId, pickSource);
        await dialog.RunAsync(root);
    }

    private Curve? Selected => _session.Curve(_curveId);

    private async Task RunAsync(XamlRoot root)
    {
        _type.Style = (Style)Application.Current.Resources["SubText"];
        AutomationName(_name, "Curve name");
        _name.LostFocus += (_, _) => Rename();
        _name.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) Rename(); };
        _editor.Committed += curve => _ = _session.EditAsync(c => c.UpsertCurveAsync(curve));

        var duplicate = IconButton("", "Duplicate");
        duplicate.Click += async (_, _) => await DuplicateAsync();
        var delete = IconButton("", "Delete");
        delete.Click += async (_, _) => await DeleteAsync();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(_type);
        actions.Children.Add(duplicate);
        actions.Children.Add(delete);

        var left = new Grid { RowSpacing = 4 };
        left.RowDefinitions.Add(new() { Height = new(32) });
        left.RowDefinitions.Add(new() { Height = new(380) });
        left.RowDefinitions.Add(new() { Height = new(36) });
        left.Children.Add(_name);
        left.Children.Add(actions);
        Grid.SetRow(_editor, 1);
        Grid.SetRow(_noPlot, 1);
        Grid.SetRow(_editor.PointRow, 2);
        _editor.PointRow.Margin = new Thickness(44, 4, 0, 0);      // under the plot, past its value labels
        left.Children.Add(_editor);
        left.Children.Add(_noPlot);
        left.Children.Add(_editor.PointRow);

        var right = new ScrollViewer { Content = _parameters, Height = 456, Background = Look.Clear };
        var content = new Grid { ColumnSpacing = 20, Width = 900 };
        content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new() { Width = new(260) });
        Grid.SetColumn(right, 1);
        content.Children.Add(left);
        content.Children.Add(right);

        _dialog = Dialogs.Create(root, "Edit curve", content, null, "Close", 900);
        _dialog.DefaultButton = ContentDialogButton.None;   // Enter commits a number box instead of closing the dialog
        _dialog.PreviewKeyDown += OnKey;
        Show();
        _session.DocumentChanged += OnDocument;
        _session.SnapshotChanged += OnSnapshot;
        try { await _dialog.OpenAsync(); }
        finally
        {
            _session.DocumentChanged -= OnDocument;
            _session.SnapshotChanged -= OnSnapshot;
        }
    }

    // The dialog sits in a popup outside the window's tree, where neither the window's nor its own accelerators fire.
    private async void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Z or VirtualKey.Y) || FocusManager.GetFocusedElement(_dialog.XamlRoot) is TextBox) return;   // a text box keeps its own undo
        if (!Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        e.Handled = true;
        var undo = e.Key == VirtualKey.Z;
        await _session.EditAsync(c => undo ? c.UndoAsync() : c.RedoAsync());
    }

    private static Button IconButton(string glyph, string name)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Height = 32, Padding = new Thickness(8, 0, 8, 0),
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
        };
        AutomationName(button, name + " curve");
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private static void AutomationName(DependencyObject element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    // Undo of a create, a delete elsewhere or a profile load can remove the curve while the dialog is open.
    private void OnDocument()
    {
        if (Selected is null) _dialog.Hide();
        else Show();
    }

    private void OnSnapshot() => _editor.SetInput(_session.Snapshot.Curves.FirstOrDefault(c => c.Id == _curveId)?.Input);

    private void Show()
    {
        if (Selected is not { } curve) return;
        if (_name.FocusState == FocusState.Unfocused) _name.Text = curve.Name;
        _type.Text = CurveShape.TypeName(curve) + (curve.Unit == CurveUnit.Rpm ? ", RPM" : "");
        var plotted = curve is not (MixCurve or SyncCurve);
        _editor.Visibility = _editor.PointRow.Visibility = plotted ? Visibility.Visible : Visibility.Collapsed;
        _noPlot.Visibility = plotted ? Visibility.Collapsed : Visibility.Visible;
        if (plotted)
        {
            var input = _session.Snapshot.Curves.FirstOrDefault(c => c.Id == curve.Id)?.Input;
            _editor.Show(curve, [], input, MaxValue(curve), t => _session.Temperature(t));
        }
        if (_saving == 0 && !ReferenceEquals(_parametersFor, curve)) BuildParameters(curve);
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
        _parametersFor = next;                 // keep focus in the edited box; our own edit coming back must not rebuild the panel
        _saving++;
        _ = _session.EditAsync(async c =>
        {
            try
            {
                var document = await c.UpsertCurveAsync(next);
                _parametersFor = document.Curves.FirstOrDefault(x => x.Id == next.Id);
                return document;
            }
            finally { _saving--; }
        });
    }

    private void Rename()
    {
        var name = _name.Text.Trim();
        if (Selected is { } curve && name.Length > 0 && name != curve.Name) Save(x => x with { Name = name });
    }

    private async Task DuplicateAsync()
    {
        if (Selected is not { } curve) return;
        var copy = curve with { Id = Guid.NewGuid().ToString("N"), Name = UniqueName(_session, curve.Name + " copy") };
        if (!await _session.EditAsync(c => c.UpsertCurveAsync(copy)) || _session.Curve(copy.Id) is null) return;
        _curveId = copy.Id;
        _name.Text = copy.Name;
        Show();
    }

    private async Task DeleteAsync()
    {
        if (Selected is not { } curve) return;
        _dialog.Hide();
        await _session.EditAsync(c => c.DeleteCurveAsync(curve.Id));   // undo brings it back
    }

    public static string UniqueName(Session session, string stem)
    {
        var names = session.Document.Curves.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(stem)) return stem;
        for (var i = 2; ; i++) if (!names.Contains($"{stem} {i}")) return $"{stem} {i}";
    }

    private void BuildParameters(Curve curve)
    {
        _parametersFor = curve;
        _parameters.Children.Clear();
        _noPlot.Children.Clear();
        void Add(UIElement e) => _parameters.Children.Add(e);
        var max = MaxValue(curve);
        var unit = curve.Unit == CurveUnit.Rpm ? "RPM" : "%";

        if (CurveShape.HasSource(curve))
        {
            var button = new Button
            {
                Content = _session.SensorName(CurveShape.SourceOf(curve)),
                HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 13, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            var id = curve.Id;
            button.Click += (_, _) =>
            {
                _dialog.Hide();        // the sensor panel cannot open above a dialog
                _pickSource(id);
            };
            Add(FormRow.Note("Temperature source"));
            Add(button);
        }

        switch (curve)
        {
            case GraphCurve g:
                Add(FormRow.Number("Range from °C", g.RangeMin, -20, 119, 1, v => Save(x => ((GraphCurve)x) with { RangeMin = v })));
                Add(FormRow.Number("Range to °C", g.RangeMax, 1, 150, 1, v => Save(x => ((GraphCurve)x) with { RangeMax = v })));
                AddDamping(g.Damping, f => Save(x => ((GraphCurve)x) with { Damping = f(((GraphCurve)x).Damping) }));
                Add(FormRow.Note("Double-click adds a point, right-click removes one. Point at a point to type its exact values under the plot."));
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
                _noPlot.Children.Add(FormRow.Combo("Follow", fans, s.FanId, v => Save(x => ((SyncCurve)x) with { FanId = v }), width: 200));
                _noPlot.Children.Add(FormRow.Number("Offset %", s.Offset, -100, 100, 1, v => Save(x => ((SyncCurve)x) with { Offset = v })));
                _noPlot.Children.Add(FormRow.Toggle("Proportional offset", s.OffsetMode == OffsetMode.Proportional,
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
        _parameters.Children.Add(FormRow.Number("Hysteresis up °C", d.HysteresisUp, 0, 50, 0.5, v => save(x => x with { HysteresisUp = v })));
        _parameters.Children.Add(FormRow.Number("Hysteresis down °C", d.HysteresisDown, 0, 50, 0.5, v => save(x => x with { HysteresisDown = v })));
        _parameters.Children.Add(FormRow.Number("Response up s", d.ResponseUp, 0, 600, 0.5, v => save(x => x with { ResponseUp = v })));
        _parameters.Children.Add(FormRow.Number("Response down s", d.ResponseDown, 0, 600, 0.5, v => save(x => x with { ResponseDown = v })));
        _parameters.Children.Add(FormRow.Toggle("Ignore at limits", d.IgnoreAtLimits, v => save(x => x with { IgnoreAtLimits = v }),
            "Skip hysteresis and response time at the lowest and highest temperature of the curve."));
    }

    private void BuildMix(MixCurve mix)
    {
        _noPlot.Children.Add(FormRow.Combo("Function", Enum.GetValues<MixFunction>().Select(f => (f, f.ToString())).ToList(), mix.Function,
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
            _noPlot.Children.Add(box);
        }
    }
}
