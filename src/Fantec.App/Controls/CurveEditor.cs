using Fantec.App.ViewModels;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace Fantec.App.Controls;

/// <summary>Draws one curve and lets the user drag its points. Double-click adds a graph point, right-click removes one.</summary>
public sealed partial class CurveEditor : UserControl
{
    private const double Left = 44, Bottom = 22, Top = 8, Right = 12;

    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Path _grid = new() { StrokeThickness = 1 };
    private readonly Path _area = new();
    private readonly Path _line = new() { StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
    private readonly Path _ghost = new() { StrokeThickness = 2, StrokeDashArray = [3, 3] };
    private readonly Line _marker = new() { StrokeThickness = 1.5, StrokeDashArray = [2, 2] };
    private readonly List<Thumb> _thumbs = [];
    private readonly List<TextBlock> _labels = [];

    private Curve? _curve;
    private CurveShape _shape = CurveShape.Empty;
    private IReadOnlyList<CurveShape> _ghosts = [];
    private double? _input;
    private double _maxValue = 100;
    private Func<double, string> _temperature = t => $"{t:0} °C";
    private int _dragIndex = -1;
    private Point _dragPosition;

    public event Action<Curve>? Previewed;
    public event Action<Curve>? Committed;

    public bool IsDragging => _dragIndex >= 0;

    public CurveEditor()
    {
        _canvas.Children.Add(_grid);
        _canvas.Children.Add(_area);
        _canvas.Children.Add(_ghost);
        _canvas.Children.Add(_line);
        _canvas.Children.Add(_marker);
        Content = _canvas;
        _canvas.SizeChanged += (_, _) => Redraw();
        _canvas.DoubleTapped += OnAddPoint;
        ActualThemeChanged += (_, _) => ApplyBrushes();
        Loaded += (_, _) => { ApplyBrushes(); Redraw(); };
    }

    public void Show(Curve? curve, IReadOnlyList<CurveShape> ghosts, double? input, double maxValue, Func<double, string> temperature)
    {
        if (IsDragging) return;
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

    private Brush Brush(string key)
    {
        var theme = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        return (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme])[key];
    }

    private void ApplyBrushes()
    {
        _grid.Stroke = Brush("FLine");
        _area.Fill = Brush("FWash");
        _line.Stroke = Brush("FAccent");
        _ghost.Stroke = Brush("FHot");
        _marker.Stroke = Brush("FHot");
        foreach (var label in _labels) label.Foreground = Brush("FSub");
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
    }

    private Thumb CreateThumb(int index)
    {
        var thumb = new Thumb { Style = (Style)Application.Current.Resources["CurveHandleStyle"] };
        thumb.DragStarted += (_, _) =>
        {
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
        thumb.KeyDown += (_, e) =>
        {
            var stepValue = _maxValue / 100;
            var p = _shape.Handles[index];
            switch (e.Key)
            {
                case VirtualKey.Up: MoveTo(index, p.Temperature, p.Value + stepValue); break;
                case VirtualKey.Down: MoveTo(index, p.Temperature, p.Value - stepValue); break;
                case VirtualKey.Left: MoveTo(index, p.Temperature - 1, p.Value); break;
                case VirtualKey.Right: MoveTo(index, p.Temperature + 1, p.Value); break;
                case VirtualKey.Delete: RemovePoint(index); break;
                default: return;
            }
            e.Handled = true;
            if (e.Key != VirtualKey.Delete && _curve is not null) Committed?.Invoke(_curve);
        };
        thumb.RightTapped += (_, e) => { RemovePoint(index); e.Handled = true; };
        _canvas.Children.Add(thumb);
        return thumb;
    }

    private void MoveTo(int index, double temperature, double value)
    {
        if (_curve is null || index >= _shape.Handles.Count) return;
        Preview(CurveShape.Move(_curve, index, temperature, value, _maxValue));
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
        var position = e.GetPosition(_canvas);
        var point = new CurvePoint(
            Math.Round(Math.Clamp(Temperature(position.X), RangeMin, RangeMax)),
            Math.Round(Math.Clamp(Value(position.Y), 0, _maxValue)));
        Preview(graph with { Points = [.. graph.Points.Append(point).OrderBy(p => p.Temperature)] });
        Committed?.Invoke(_curve);
    }

    private void RemovePoint(int index)
    {
        if (_curve is not GraphCurve graph || graph.Points.Count <= 2 || index >= graph.Points.Count) return;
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
