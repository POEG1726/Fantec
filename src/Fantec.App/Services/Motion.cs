using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Fantec.App.Services;

/// <summary>
/// Short transitions for elements that appear and disappear through Visibility. Fantec drives them itself, frame by frame,
/// so they play whatever the Windows animation setting is; Settings turns them off or changes their length.
/// A fade changes only the opacity. An expansion also grows the element's height from nothing, so what is below it
/// moves along smoothly instead of jumping.
/// </summary>
internal static class Motion
{
    public static bool Enabled { get; set; } = true;
    public static int Milliseconds { get; set; } = 250;       // showing; hiding a fade takes 60 % of it, an expansion 80 %

    private sealed record Grow(double From, double To, double Full, Thickness Margin);
    private sealed record Run(double From, double To, long Started, double Duration, bool Collapse, Grow? Grow);
    private static readonly Dictionary<UIElement, Run> Running = [];
    private static readonly ConditionalWeakTable<UIElement, object> Tracked = [];
    private static bool _ownChange;

    /// <summary>
    /// From now on the element fades in when shown and fades out before it is collapsed. With <paramref name="hold"/> it only
    /// stays on screen while the element around it fades out, so the fading panel is not emptied first.
    /// </summary>
    public static void Fade(UIElement element, bool hold = false) =>
        element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) => Changed((UIElement)sender, hold));

    /// <summary>From now on the element unfolds to its height when shown and folds away before it is collapsed.</summary>
    public static void Expand(FrameworkElement element)
    {
        var margin = element.Margin;
        element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) => Expanded((FrameworkElement)sender, margin));
    }

    /// <summary>For elements inside templates: <c>Loaded="OnExpandLoaded"</c>.</summary>
    public static void ExpandLoaded(object sender, RoutedEventArgs e)
    {
        // A template element is loaded again after scrolling or regrouping; track it once.
        if (sender is FrameworkElement element && Tracked.TryAdd(element, Tracked)) Expand(element);
    }

    /// <summary>Fades in an element that is already visible, such as a popup's content.</summary>
    public static void FadeIn(UIElement element)
    {
        if (On) Start(element, 0, 1, Milliseconds, collapse: false);
    }

    private static bool On => Enabled && Milliseconds > 0;

    private static void Changed(UIElement element, bool hold)
    {
        if (_ownChange) return;
        var shown = element.Visibility == Visibility.Visible;
        if (!On || (hold && shown))
        {
            Running.Remove(element);
            element.Opacity = 1;
            return;
        }
        var running = Running.ContainsKey(element);
        if (shown)
        {
            Start(element, running ? element.Opacity : 0, 1, Milliseconds, collapse: false);
            return;
        }
        // Keep it on screen while it fades out, then collapse it for real.
        Own(() => element.Visibility = Visibility.Visible);
        Start(element, hold ? 1 : running ? element.Opacity : 1, hold ? 1 : 0, Milliseconds * 0.6, collapse: true);
    }

    private static void Expanded(FrameworkElement element, Thickness margin)
    {
        if (_ownChange) return;
        Running.TryGetValue(element, out var running);
        var shown = element.Visibility == Visibility.Visible;
        if (!On)
        {
            Running.Remove(element);
            Settle(element, margin);
            return;
        }
        if (shown)
        {
            // The height it will have: measured without the fixed height, at the width its parent gives it.
            element.Height = double.NaN;
            element.Margin = margin;
            var width = (element.Parent as FrameworkElement)?.ActualWidth is > 0 and var w ? w : double.PositiveInfinity;
            element.Measure(new Size(width, double.PositiveInfinity));
            var full = Math.Max(0, element.DesiredSize.Height - margin.Top - margin.Bottom);
            var from = running?.Grow is { } g ? Height(g, running) : 0;
            Start(element, running is null ? 0 : element.Opacity, 1, Milliseconds, collapse: false, new Grow(from, full, full, margin));
            Apply(element, running is null ? 0 : element.Opacity, new Grow(from, full, full, margin), 0);
            return;
        }
        // Keep it on screen while it folds away, then collapse it for real.
        Own(() => element.Visibility = Visibility.Visible);
        var height = running?.Grow is { } r ? Height(r, running) : element.ActualHeight;
        var whole = running?.Grow?.Full ?? element.ActualHeight;
        Start(element, element.Opacity, 0, Milliseconds * 0.8, collapse: true, new Grow(height, 0, whole, margin));
    }

    private static double Height(Grow grow, Run run) =>
        grow.From + (grow.To - grow.From) * EaseInOut(Progress(run, Stopwatch.GetTimestamp()));

    private static void Start(UIElement element, double from, double to, double milliseconds, bool collapse, Grow? grow = null)
    {
        element.Opacity = from;
        if (Running.Count == 0) CompositionTarget.Rendering += Frame;
        Running[element] = new Run(from, to, Stopwatch.GetTimestamp(), milliseconds, collapse, grow);
    }

    private static double Progress(Run run, long now) =>
        Math.Min(1, Stopwatch.GetElapsedTime(run.Started, now).TotalMilliseconds / run.Duration);

    // Starts and ends gently, so neither the first nor the last frame jumps.
    private static double EaseInOut(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static void Frame(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var (element, run) in Running.ToArray())
        {
            var t = Progress(run, now);
            if (run.Grow is { } grow)
            {
                var p = EaseInOut(t);
                Apply((FrameworkElement)element, run.From + (run.To - run.From) * p, grow, p);
            }
            else element.Opacity = run.From + (run.To - run.From) * (1 - (1 - t) * (1 - t));   // ease-out
            if (t < 1) continue;
            Running.Remove(element);
            if (run.Collapse) Own(() => element.Visibility = Visibility.Collapsed);
            if (run.Grow is { } done) Settle((FrameworkElement)element, done.Margin);
            else if (run.Collapse) element.Opacity = 1;
        }
        if (Running.Count == 0) CompositionTarget.Rendering -= Frame;
    }

    private static void Apply(FrameworkElement element, double opacity, Grow grow, double p)
    {
        var height = grow.From + (grow.To - grow.From) * p;
        var share = grow.Full > 0 ? height / grow.Full : 0;     // the vertical margin folds with it, so nothing jumps at the end
        element.Opacity = opacity;
        element.Height = height;
        element.Margin = new Thickness(grow.Margin.Left, grow.Margin.Top * share, grow.Margin.Right, grow.Margin.Bottom * share);
        element.Clip = new RectangleGeometry { Rect = new Rect(-10000, 0, 20000, height) };
    }

    private static void Settle(FrameworkElement element, Thickness margin)
    {
        element.Height = double.NaN;
        element.Margin = margin;
        element.Clip = null;
        element.Opacity = 1;
    }

    private static void Own(Action change)
    {
        _ownChange = true;
        try { change(); }
        finally { _ownChange = false; }
    }
}
