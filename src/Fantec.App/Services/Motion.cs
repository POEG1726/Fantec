using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    private sealed record Grow(double From, double To, double Full, Thickness Margin, bool Keep);
    private sealed record Run(double From, double To, long Started, double Duration, bool Collapse, Grow? Grow);
    private static readonly Dictionary<UIElement, Run> Running = [];
    private static readonly ConditionalWeakTable<UIElement, object> Tracked = [];
    private static readonly ConditionalWeakTable<FrameworkElement, object> Folds = [];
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
        element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) =>
        {
            if (!_ownChange) Expanded((FrameworkElement)sender, margin, sender.GetValue(UIElement.VisibilityProperty) is Visibility.Visible, keep: false);
        });
    }

    /// <summary>
    /// Starts the element folded: it stays in the layout at no height instead of being collapsed, so its content is built
    /// once and <see cref="Unfold"/> moves it from the first frame. Use it for a section with heavy content.
    /// </summary>
    public static void Fold(FrameworkElement element)
    {
        Folds.AddOrUpdate(element, element.Margin);
        Rest(element, element.Margin);
    }

    /// <summary>Unfolds an element started with <see cref="Fold"/> to its height, or folds it away again.</summary>
    public static void Unfold(FrameworkElement element, bool open)
    {
        if (Folds.TryGetValue(element, out var margin)) Expanded(element, (Thickness)margin, open, keep: true);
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
        else element.Opacity = 1;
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

    // keep: a folded element stays in the layout at no height (Fold) instead of being collapsed.
    private static void Expanded(FrameworkElement element, Thickness margin, bool shown, bool keep)
    {
        Running.TryGetValue(element, out var running);
        if (!On)
        {
            Running.Remove(element);
            if (shown || !keep) Settle(element, margin); else Rest(element, margin);
            return;
        }
        if (shown)
        {
            if (element is Control control) control.IsEnabled = true;
            // The height it will have: measured without the fixed height, at the width its parent gives it.
            var opacity = running is null ? 0 : element.Opacity;
            var from = running?.Grow is { } g ? Height(g, running) : 0;
            element.Height = double.NaN;
            element.Margin = margin;
            var width = (element.Parent as FrameworkElement)?.ActualWidth is > 0 and var w ? w : double.PositiveInfinity;
            element.Measure(new Size(width, double.PositiveInfinity));
            var full = Math.Max(0, element.DesiredSize.Height - margin.Top - margin.Bottom);
            var grow = new Grow(from, full, full, margin, keep);
            Start(element, opacity, 1, Milliseconds, collapse: false, grow);
            Apply(element, opacity, grow, 0);
            return;
        }
        // Keep it on screen while it folds away, then collapse it for real.
        if (!keep) Own(() => element.Visibility = Visibility.Visible);
        var height = running?.Grow is { } r ? Height(r, running) : element.ActualHeight;
        var whole = running?.Grow?.Full ?? element.ActualHeight;
        Start(element, element.Opacity, 0, Milliseconds * 0.8, collapse: !keep, new Grow(height, 0, whole, margin, keep));
    }

    private static double Height(Grow grow, Run run) =>
        grow.From + (grow.To - grow.From) * EaseOut(Progress(run, Stopwatch.GetTimestamp()));

    private static void Start(UIElement element, double from, double to, double milliseconds, bool collapse, Grow? grow = null)
    {
        element.Opacity = from;
        if (Running.Count == 0) CompositionTarget.Rendering += Frame;
        Running[element] = new Run(from, to, Stopwatch.GetTimestamp(), milliseconds, collapse, grow);
    }

    private static double Progress(Run run, long now) =>
        Math.Min(1, Stopwatch.GetElapsedTime(run.Started, now).TotalMilliseconds / run.Duration);

    // Moves from the first frame and slows into place. A curve that also starts slowly looked like a delay after the click.
    private static double EaseOut(double t) => Math.Sin(t * Math.PI / 2);

    private static void Frame(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var (element, run) in Running.ToArray())
        {
            var t = Progress(run, now);
            if (run.Grow is { } grow)
            {
                var p = EaseOut(t);
                Apply((FrameworkElement)element, run.From + (run.To - run.From) * p, grow, p);
            }
            else element.Opacity = run.From + (run.To - run.From) * (1 - (1 - t) * (1 - t));   // ease-out
            if (t < 1) continue;
            Running.Remove(element);
            if (run.Collapse) Own(() => element.Visibility = Visibility.Collapsed);
            if (run.Grow is { Keep: true, To: 0 } folded) Rest((FrameworkElement)element, folded.Margin);
            else if (run.Grow is { } done) Settle((FrameworkElement)element, done.Margin);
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

    // Folded: in the layout at no height, unseen, and its controls out of the tab order.
    private static void Rest(FrameworkElement element, Thickness margin)
    {
        Apply(element, 0, new Grow(0, 0, 0, margin, Keep: true), 0);
        if (element is Control control) control.IsEnabled = false;
    }

    private static void Own(Action change)
    {
        _ownChange = true;
        try { change(); }
        finally { _ownChange = false; }
    }
}
