using Fantec.App.Services;
using Fantec.App.ViewModels;
using Fantec.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace Fantec.App.Controls;

/// <summary>
/// Draws one curve and lets the user drag its points. Double-click adds a graph point, right-click removes one.
/// The point under the pointer is selected, and <see cref="PointRow"/> edits it with exact numbers.
/// </summary>
public sealed partial class CurveEditor : UserControl
{
    private const double Left = 44, Bottom = 22, Top = 8, Right = 12;
    private const string Crowded = "Two points can't share a temperature: a point stays between its neighbours.";

    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Path _grid = new() { StrokeThickness = 1 };
    private readonly Path _area = new();
    private readonly Path _line = new() { StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
    private readonly Path _ghost = new() { StrokeThickness = 2, StrokeDashArray = [3, 3] };
    private readonly Line _marker = new() { StrokeThickness = 1.5, StrokeDashArray = [2, 2] };
    // The selected point is drawn as a solid dot over its handle; it lets the pointer through to the handle.
    private readonly Ellipse _dot = new() { Width = 16, Height = 16, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly List<Thumb> _thumbs = [];
    private readonly List<TextBlock> _labels = [];

    private readonly Border _notice = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 0, 0),
        Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xFD, 0xE7, 0xE9)),
        Child = new TextBlock { Text = Crowded, FontSize = 13, Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xA4, 0x26, 0x2C)) },
    };
    private readonly DispatcherQueueTimer _noticeTimer;

    private readonly TextBlock _pointName = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 86 };
    private readonly TextBlock _hint = new() { Text = "This curve has no points.", VerticalAlignment = VerticalAlignment.Center };
    private readonly NumberBox _pointTemperature = new() { Width = 84, Minimum = -20, Maximum = 150 };
    private readonly NumberBox _pointValue = new() { Width = 84, Minimum = 0 };
    private readonly TextBlock _valueUnit = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _pointFields = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private bool _syncing;

    private Curve? _curve;
    private CurveShape _shape = CurveShape.Empty;
    private IReadOnlyList<CurveShape> _ghosts = [];
    private double? _input;
    private double _maxValue = 100;
    private Func<double, string> _temperature = t => $"{t:0} °C";
    private int _dragIndex = -1;
    private int _selected;
    private int _rowPoint = -1;             // the point the number boxes show
    private Point _dragPosition;

    public event Action<Curve>? Previewed;
    public event Action<Curve>? Committed;

    public bool IsDragging => _dragIndex >= 0;

    /// <summary>The selected point's temperature and value as number boxes; the owner places it under the plot.</summary>
    public StackPanel PointRow { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8, Height = 32 };

    public CurveEditor()
    {
        _canvas.Children.Add(_grid);
        _canvas.Children.Add(_area);
        _canvas.Children.Add(_ghost);
        _canvas.Children.Add(_line);
        _canvas.Children.Add(_marker);
        _canvas.Children.Add(_dot);
        Canvas.SetZIndex(_dot, 1);
        var root = new Grid();
        root.Children.Add(_canvas);
        root.Children.Add(_notice);
        Content = root;
        Motion.Fade(_notice);
        _noticeTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(3);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => _notice.Visibility = Visibility.Collapsed;

        _pointFields.Children.Add(Label("Temperature"));
        _pointFields.Children.Add(_pointTemperature);
        _pointFields.Children.Add(Label("°C"));
        _pointFields.Children.Add(Label("Speed", 8));
        _pointFields.Children.Add(_pointValue);
        _pointFields.Children.Add(_valueUnit);
        PointRow.Children.Add(_pointName);
        PointRow.Children.Add(_pointFields);
        PointRow.Children.Add(_hint);
        AutomationProperties.SetName(_pointTemperature, "Point temperature");
        AutomationProperties.SetName(_pointValue, "Point speed");
        _pointTemperature.ValueChanged += (_, e) => Typed(e.NewValue, null);
        _pointValue.ValueChanged += (_, e) => Typed(null, e.NewValue);

        _canvas.SizeChanged += (_, _) => Redraw();
        _canvas.DoubleTapped += OnAddPoint;
        ActualThemeChanged += (_, _) => ApplyBrushes();
        Loaded += (_, _) => { ApplyBrushes(); Redraw(); };
        SyncRow();
    }

    private static TextBlock Label(string text, double before = 0) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(before, 0, 0, 0) };

    public void Show(Curve? curve, IReadOnlyList<CurveShape> ghosts, double? input, double maxValue, Func<double, string> temperature)
    {
        if (IsDragging) return;
        if (curve?.Id != _curve?.Id) _selected = 0;      // a new curve starts on its first point
        _curve = curve;
        _shape = CurveShape.Of(curve);
        _ghosts = ghosts;
        _input = input;
        _maxValue = Math.Max(1, maxValue);
        _temperature = temperature;
        Redraw();
    }

    public void SetInput(double? input)
    {
        _input = input;
        PlaceMarker();
    }

    private double RangeMin => _shape.RangeMin;
    private double RangeMax => Math.Max(_shape.RangeMax, _shape.RangeMin + 1);
    private double PlotWidth => Math.Max(1, _canvas.ActualWidth - Left - Right);
    private double PlotHeight => Math.Max(1, _canvas.ActualHeight - Top - Bottom);
    private double X(double t) => Left + (Math.Clamp(t, RangeMin, RangeMax) - RangeMin) / (RangeMax - RangeMin) * PlotWidth;
    private double Y(double v) => Top + (1 - Math.Clamp(v, 0, _maxValue) / _maxValue) * PlotHeight;
    private double Temperature(double x) => RangeMin + (x - Left) / PlotWidth * (RangeMax - RangeMin);
    private double Value(double y) => (1 - (y - Top) / PlotHeight) * _maxValue;
    private string ValueLabel(double v) => _curve?.Unit == CurveUnit.Rpm ? $"{v:0}" : $"{v:0} %";

    private Brush Brush(string key) => Theming.Brush(this, key);

    private void ApplyBrushes()
    {
        _grid.Stroke = Brush("FLine");
        _area.Fill = Brush("FWash");
        _line.Stroke = Brush("FAccent");
        _ghost.Stroke = Brush("FHot");
        _marker.Stroke = Brush("FHot");
        _dot.Fill = Brush("FAccent");
        foreach (var label in _labels) label.Foreground = Brush("FSub");
        _hint.Foreground = Brush("FSub");
    }

    private void Redraw()
    {
        if (_canvas.ActualWidth < 60 || _canvas.ActualHeight < 60) return;
        var grid = new GeometryGroup();
        foreach (var label in _labels) _canvas.Children.Remove(label);
        _labels.Clear();
        for (var i = 0; i <= 4; i++)
        {
            var y = Top + PlotHeight * i / 4;
            grid.Children.Add(new LineGeometry { StartPoint = new(Left, y), EndPoint = new(Left + PlotWidth, y) });
            AddLabel(ValueLabel(_maxValue * (4 - i) / 4), 0, y - 8, Left - 8, TextAlignment.Right);
            var x = Left + PlotWidth * i / 4;
            grid.Children.Add(new LineGeometry { StartPoint = new(x, Top), EndPoint = new(x, Top + PlotHeight) });
            AddLabel(_temperature(RangeMin + (RangeMax - RangeMin) * i / 4), x - 30, Top + PlotHeight + 4, 60, TextAlignment.Center);
        }
        _grid.Data = grid;
        _line.Data = Geometry(_shape.Line, false);
        _area.Data = Geometry(_shape.Line, true);
        var ghosts = new GeometryGroup();
        foreach (var ghost in _ghosts)
            if (ghost.Line.Count > 1) ghosts.Children.Add(Geometry(ghost.Line, false));
        _ghost.Data = ghosts;
        PlaceThumbs();
        PlaceMarker();
    }

    private void AddLabel(string text, double x, double y, double width, TextAlignment alignment)
    {
        var label = new TextBlock { Text = text, FontSize = 11, Width = width, TextAlignment = alignment, Foreground = Brush("FSub") };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        AutomationProperties.SetAccessibilityView(label, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _labels.Add(label);
        _canvas.Children.Add(label);
    }

    private PathGeometry Geometry(IReadOnlyList<CurvePoint> points, bool closed)
    {
        var geometry = new PathGeometry();
        if (points.Count < 2) return geometry;
        var figure = new PathFigure { StartPoint = new(X(points[0].Temperature), Y(points[0].Value)), IsClosed = closed };
        foreach (var p in points.Skip(1)) figure.Segments.Add(new LineSegment { Point = new(X(p.Temperature), Y(p.Value)) });
        if (closed)
        {
            figure.Segments.Add(new LineSegment { Point = new(X(points[^1].Temperature), Top + PlotHeight) });
            figure.Segments.Add(new LineSegment { Point = new(X(points[0].Temperature), Top + PlotHeight) });
        }
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void PlaceThumbs()
    {
        while (_thumbs.Count > _shape.Handles.Count)
        {
            _canvas.Children.Remove(_thumbs[^1]);
            _thumbs.RemoveAt(_thumbs.Count - 1);
        }
        while (_thumbs.Count < _shape.Handles.Count) _thumbs.Add(CreateThumb(_thumbs.Count));
        for (var i = 0; i < _thumbs.Count; i++)
        {
            var p = _shape.Handles[i];
            Canvas.SetLeft(_thumbs[i], X(p.Temperature) - 14);
            Canvas.SetTop(_thumbs[i], Y(p.Value) - 14);
            var text = $"{_temperature(p.Temperature)}, {ValueLabel(p.Value)}";
            AutomationProperties.SetName(_thumbs[i], text);
            ToolTipService.SetToolTip(_thumbs[i], text);
        }
        _selected = Math.Clamp(_selected, 0, _shape.Handles.Count - 1);      // -1 only without points
        _dot.Visibility = _selected >= 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_selected >= 0)
        {
            Canvas.SetLeft(_dot, X(_shape.Handles[_selected].Temperature) - 8);
            Canvas.SetTop(_dot, Y(_shape.Handles[_selected].Value) - 8);
        }
        SyncRow();
    }

    private Thumb CreateThumb(int index)
    {
        var thumb = new Thumb { Style = (Style)Application.Current.Resources["CurveHandleStyle"] };
        thumb.PointerEntered += (_, _) => { if (!IsDragging) Select(index); };
        thumb.DragStarted += (_, _) =>
        {
            Select(index);
            _dragIndex = index;
            _dragPosition = new(X(_shape.Handles[index].Temperature), Y(_shape.Handles[index].Value));
        };
        thumb.DragDelta += (_, e) =>
        {
            if (_dragIndex != index) return;
            _dragPosition = new(_dragPosition.X + e.HorizontalChange, _dragPosition.Y + e.VerticalChange);
            MoveTo(index, Temperature(_dragPosition.X), Value(_dragPosition.Y));
        };
        thumb.DragCompleted += (_, _) =>
        {
            _dragIndex = -1;
            if (_curve is not null) Committed?.Invoke(_curve);
        };
        thumb.RightTapped += (_, e) => { RemovePoint(index); e.Handled = true; };
        _canvas.Children.Add(thumb);
        return thumb;
    }

    private void Select(int index)
    {
        if (_selected == index) return;
        _selected = index;
        PlaceThumbs();
    }

    // Shows the selected point in the number boxes. While either box has focus the row stays on the point it shows, so
    // typed values land on that point even if the pointer selects another one meanwhile.
    private void SyncRow(bool force = false)
    {
        if (!force && (Typing(_pointTemperature) || Typing(_pointValue)) && _rowPoint < _shape.Handles.Count) return;
        _rowPoint = _selected;
        var selected = _rowPoint >= 0 && _rowPoint < _shape.Handles.Count;
        _pointName.Visibility = _pointFields.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        _hint.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        if (!selected) return;
        var p = _shape.Handles[_rowPoint];
        _pointName.Text = $"Point {_rowPoint + 1} of {_shape.Handles.Count}";
        _pointTemperature.IsEnabled = _curve is not FlatCurve;
        _valueUnit.Text = _curve?.Unit == CurveUnit.Rpm ? "RPM" : "%";
        _syncing = true;
        _pointValue.Maximum = _maxValue;
        _pointTemperature.Value = Math.Round(p.Temperature, 1);
        _pointValue.Value = Math.Round(p.Value, 1);
        _syncing = false;
    }

    private bool Typing(NumberBox box) =>
        XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && IsInside(focused, box);

    private static bool IsInside(DependencyObject node, DependencyObject parent)
    {
        for (DependencyObject? n = node; n is not null; n = VisualTreeHelper.GetParent(n))
            if (ReferenceEquals(n, parent)) return true;
        return false;
    }

    private void Typed(double? temperature, double? value)
    {
        if (_syncing || _curve is null || _rowPoint < 0 || _rowPoint >= _shape.Handles.Count) return;
        _selected = _rowPoint;              // the typed point is the selected one again
        if (double.IsNaN(temperature ?? 0) || double.IsNaN(value ?? 0)) { SyncRow(force: true); return; }
        var p = _shape.Handles[_rowPoint];
        MoveTo(_rowPoint, temperature ?? p.Temperature, value ?? p.Value);
        SyncRow(force: true);
        Committed?.Invoke(_curve);
    }

    private void MoveTo(int index, double temperature, double value)
    {
        if (_curve is null || index >= _shape.Handles.Count) return;
        if (RunsIntoNeighbour(index, Math.Round(temperature))) Notify();
        Preview(CurveShape.Move(_curve, index, temperature, value, _maxValue));
    }

    // True when the temperature would reach or pass a neighbouring point; the move then stops a degree before it.
    private bool RunsIntoNeighbour(int index, double t) => _curve switch
    {
        GraphCurve g => (index > 0 && t < CurveShape.Limits(g, index).Low) || (index < g.Points.Count - 1 && t > CurveShape.Limits(g, index).High),
        LinearCurve or AutoCurve or TriggerCurve when _shape.Handles.Count == 2 =>
            index == 0 ? t > _shape.Handles[1].Temperature - 1 : t < _shape.Handles[0].Temperature + 1,
        _ => false,
    };

    private void Notify()
    {
        _notice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void Preview(Curve curve)
    {
        _curve = curve;
        _shape = CurveShape.Of(curve);
        Redraw();
        Previewed?.Invoke(curve);
    }

    private void OnAddPoint(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_curve is not GraphCurve graph) return;
        if (e.OriginalSource is DependencyObject source && _thumbs.Any(t => IsInside(source, t))) return;     // a double-click on a point
        var position = e.GetPosition(_canvas);
        var point = new CurvePoint(
            Math.Round(Math.Clamp(Temperature(position.X), RangeMin, RangeMax)),
            Math.Round(Math.Clamp(Value(position.Y), 0, _maxValue)));
        if (graph.Points.Any(p => Math.Abs(p.Temperature - point.Temperature) < 1)) { Notify(); return; }
        var points = graph.Points.Append(point).OrderBy(p => p.Temperature).ToList();
        _selected = points.IndexOf(point);
        Preview(graph with { Points = points });
        Committed?.Invoke(_curve);
    }

    private void RemovePoint(int index)
    {
        if (_curve is not GraphCurve graph || graph.Points.Count <= 2 || index >= graph.Points.Count) return;
        if (_selected >= index) _selected--;
        Preview(graph with { Points = [.. graph.Points.Where((_, i) => i != index)] });
        Committed?.Invoke(_curve);
    }

    private void PlaceMarker()
    {
        _marker.Visibility = _input is null || _shape.Line.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_input is not { } input) return;
        _marker.X1 = _marker.X2 = X(input);
        _marker.Y1 = Top;
        _marker.Y2 = Top + PlotHeight;
    }
}
