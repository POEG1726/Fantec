using Fantec.App.Services;
using Fantec.App.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Fantec.App.Controls;

/// <summary>The small graph at the bottom of a curve card: line, area under it and a dot at the current reading.</summary>
public sealed partial class MiniCurve : UserControl
{
    private readonly Polygon _area = new();
    private readonly Polyline _line = new() { StrokeThickness = 2 };
    private readonly Ellipse _dot = new() { Width = 10, Height = 10, StrokeThickness = 2, Fill = new SolidColorBrush(Colors.White) };
    private readonly Canvas _canvas = new();
    private CurveShape _shape = CurveShape.Empty;
    private double _max = 100;
    private double? _input, _output;

    public MiniCurve()
    {
        Height = 64;
        var accent = (SolidColorBrush)Theming.Brush(this, "FAccent");
        _line.Stroke = accent;
        _dot.Stroke = accent;
        _area.Fill = new SolidColorBrush(accent.Color) { Opacity = 0.14 };
        _canvas.Children.Add(_area);
        _canvas.Children.Add(_line);
        _canvas.Children.Add(_dot);
        Content = _canvas;
        SizeChanged += (_, _) => Draw();
    }

    /// <summary>Set from x:Bind; calls <see cref="Show"/>.</summary>
    public CurvePlot? Plot { get => null; set { if (value is not null) Show(value.Shape, value.MaxValue); } }

    /// <summary>Set from x:Bind; calls <see cref="SetReading"/>.</summary>
    public CurveReadingPoint? Reading { get => null; set => SetReading(value?.Input, value?.Output); }

    public void Show(CurveShape shape, double maxValue)
    {
        _shape = shape;
        _max = Math.Max(1, maxValue);
        Draw();
    }

    public void SetReading(double? input, double? output)
    {
        _input = input;
        _output = output;
        PlaceDot();
    }

    private double X(double temperature) =>
        Math.Clamp((temperature - _shape.RangeMin) / Math.Max(1, _shape.RangeMax - _shape.RangeMin), 0, 1) * ActualWidth;

    // 6 DIP free above the top, 2 DIP below the bottom, as in the mockup.
    private double Y(double value) => 62 - Math.Clamp(value / _max, 0, 1) * 56;

    private void Draw()
    {
        // Fresh collections every time: a PointCollection may belong to one shape only.
        var line = new PointCollection();
        foreach (var p in _shape.Line) line.Add(new Point(X(p.Temperature), Y(p.Value)));
        var area = new PointCollection { new Point(0, 64) };
        foreach (var p in line) area.Add(p);
        area.Add(new Point(ActualWidth, 64));
        _line.Points = line;
        _area.Points = line.Count == 0 ? new PointCollection() : area;
        PlaceDot();
    }

    // The dot sits on the line at the current temperature. The fan's actual output lags behind the curve (damping,
    // steps), so placing the dot at that output would leave it off the line while the temperature moves.
    private void PlaceDot()
    {
        _dot.Visibility = _input is not null && _output is not null && _shape.Line.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_dot.Visibility == Visibility.Collapsed) return;
        var t = Math.Clamp(_input!.Value, _shape.RangeMin, _shape.RangeMax);
        Canvas.SetLeft(_dot, X(t) - 5);
        Canvas.SetTop(_dot, Y(ValueAt(t)) - 5);
    }

    private double ValueAt(double t)
    {
        var line = _shape.Line;
        if (t <= line[0].Temperature) return line[0].Value;
        for (var i = 1; i < line.Count; i++)
        {
            if (t > line[i].Temperature) continue;
            var (a, b) = (line[i - 1], line[i]);
            var span = b.Temperature - a.Temperature;
            return span <= 0 ? b.Value : a.Value + (t - a.Temperature) / span * (b.Value - a.Value);
        }
        return line[^1].Value;
    }
}
