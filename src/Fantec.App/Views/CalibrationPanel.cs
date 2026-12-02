using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Fantec.App.Views;

/// <summary>Select several fans, run the staged calibration and follow it. Used by the dialog and by assisted setup.</summary>
public sealed partial class CalibrationPanel : UserControl
{
    private readonly Session _session;
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly ProgressBar _bar = new() { Maximum = 100 };
    private readonly TextBlock _summary = FormRow.Note("");
    private readonly CheckBox _all = new() { Content = "Select all", FontSize = 13 };
    private readonly Button _start = new() { Content = "Start calibration", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
    private readonly Button _cancel = new() { Content = "Stop and restore", Visibility = Visibility.Collapsed };
    private readonly Dictionary<string, (CheckBox Box, TextBlock State, ProgressBar Bar, Button NotPump)> _rows = [];

    public CalibrationPanel(Session session)
    {
        _session = session;
        _all.Click += (_, _) => { foreach (var row in _rows.Values) if (row.Box.IsEnabled) row.Box.IsChecked = _all.IsChecked; UpdateStart(); };
        var stack = new StackPanel { Spacing = 8, Width = 560 };
        stack.Children.Add(_all);
        stack.Children.Add(Wheel.Scroll(new ScrollView { Content = _list, MaxHeight = 320, Padding = new(0, 0, 14, 0), Background = Look.Clear }));
        stack.Children.Add(_bar);
        stack.Children.Add(_summary);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_start);
        buttons.Children.Add(_cancel);
        stack.Children.Add(buttons);
        Content = stack;

        _start.Click += async (_, _) =>
        {
            var ids = _rows.Where(r => r.Value.Box.IsChecked == true).Select(r => r.Key).ToList();
            await _session.RunAsync(() => _session.Client.StartCalibrationAsync(ids));
        };
        _cancel.Click += async (_, _) => await _session.RunAsync(() => _session.Client.CancelCalibrationAsync());
        Loaded += (_, _) => { Unsubscribe(); _session.SnapshotChanged += Update; _session.DocumentChanged += Build; Build(); };
        Unloaded += (_, _) => { if (!IsLoaded) Unsubscribe(); };     // a dialog reparents its content, so Unloaded can follow Loaded
    }

    private void Unsubscribe() { _session.SnapshotChanged -= Update; _session.DocumentChanged -= Build; }

    private void Build()
    {
        var first = _rows.Count == 0;
        foreach (var fan in _session.Document.Fans.OrderBy(f => f.Order))
        {
            if (!_rows.TryGetValue(fan.Id, out var row))
            {
                row = (new CheckBox { FontSize = 13, MinWidth = 0 }, FormRow.Note(""), new ProgressBar { Maximum = 100, Width = 90 }, new Button { Content = "It is a fan", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Padding = new(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = Theming.Brush(null!, "FAccent"), BorderBrush = Theming.Brush(null!, "FAccent"), BorderThickness = new(1), CornerRadius = new(4),
                    Resources = new ResourceDictionary   // a plain button with an even accent outline that keeps its colour on hover
                    {
                        ["ButtonForegroundPointerOver"] = Theming.Brush(null!, "FAccent"), ["ButtonForegroundPressed"] = Theming.Brush(null!, "FAccent"),
                        ["ButtonBorderBrushPointerOver"] = Theming.Brush(null!, "FAccent"), ["ButtonBorderBrushPressed"] = Theming.Brush(null!, "FAccent"),
                    } });
                var fanId = fan.Id;
                row.NotPump.Click += async (_, _) =>
                {
                    if (_session.Fan(fanId) is { } f) await _session.EditAsync(c => c.UpsertFanAsync(f with { Role = FanRole.Case, Calibration = null, StartDuty = 0, StopDuty = 0 }));
                };
                row.Box.Click += (_, _) => UpdateStart();
                var grid = new Grid { ColumnSpacing = 10 };
                grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new() { Width = new(230) });
                grid.ColumnDefinitions.Add(new() { Width = new(90) });
                row.State.VerticalAlignment = VerticalAlignment.Center;
                row.Bar.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(row.State, 1);
                Grid.SetColumn(row.Bar, 2);
                Grid.SetColumn(row.NotPump, 2);
                grid.Children.Add(row.Box);
                grid.Children.Add(row.State);
                grid.Children.Add(row.Bar);
                grid.Children.Add(row.NotPump);
                _list.Children.Add(grid);
                _rows[fan.Id] = row;
            }
            row.Box.Content = fan.DisplayName;
            row.Box.IsEnabled = fan.SpeedSensorId is not null;
            if (first) row.Box.IsChecked = fan.SpeedSensorId is not null && fan.Calibration is null && !fan.Hidden;
            if (fan.SpeedSensorId is null) row.Box.IsChecked = false;
        }
        Update();
    }

    private void Update()
    {
        var progress = _session.Snapshot.Calibration;
        foreach (var (id, row) in _rows)
        {
            var fan = _session.Fan(id);
            var p = progress.Fans.FirstOrDefault(f => f.FanId == id);
            row.Bar.Visibility = p is null ? Visibility.Collapsed : Visibility.Visible;
            row.Bar.Value = p?.Percent ?? 0;
            row.NotPump.Visibility = fan?.Role == FanRole.Pump && !progress.Running ? Visibility.Visible : Visibility.Collapsed;
            if (row.NotPump.Visibility == Visibility.Visible) row.Bar.Visibility = Visibility.Collapsed;
            row.State.Text = p switch
            {
                { Phase: CalibrationPhase.Failed } => p.Error ?? "Failed",
                { Phase: CalibrationPhase.Done } => Result(fan),
                { Phase: CalibrationPhase.Cancelled } => "Cancelled",
                { Phase: CalibrationPhase.Queued } => "Waiting",
                not null => $"{p.Phase}: {p.Duty:0} %, {p.Rpm?.ToString("0") ?? "–"} RPM",
                _ when fan is { Role: FanRole.Pump, Calibration: null, SpeedSensorId: not null } => $"Water pump, {_session.Document.Settings.PumpMinimumDuty:0} % minimum",
                _ when fan?.SpeedSensorId is null => "Pair it first",
                _ => Result(fan),
            };
        }
        _bar.Visibility = _cancel.Visibility = progress.Running ? Visibility.Visible : Visibility.Collapsed;
        _bar.Value = progress.Percent;
        _summary.Text = progress.Running
            ? $"{progress.Percent:0} %" + (progress.SecondsRemaining is { } s ? $", about {TimeSpan.FromSeconds(s):m\\:ss} left" : "")
            : "";
        UpdateStart();
    }

    private static string Result(Fan? fan) => fan?.Calibration is { } c
        ? $"Start {c.StartDuty:0} %, stop {c.StopDuty:0} %, {c.MaxRpm:0} RPM" : "Not calibrated";

    private void UpdateStart()
    {
        _all.IsChecked = _rows.Values.Any(r => r.Box.IsEnabled) && _rows.Values.Where(r => r.Box.IsEnabled).All(r => r.Box.IsChecked == true);
        _start.IsEnabled = !_session.Snapshot.Calibration.Running && !_session.Snapshot.Pairing.Running && _rows.Values.Any(r => r.Box.IsChecked == true);
    }

    public static async Task ShowAsync(Session session, XamlRoot root) =>
        await Dialogs.Create(root, "Calibrate fans", new CalibrationPanel(session), null, "Close", 600).OpenAsync();
}
