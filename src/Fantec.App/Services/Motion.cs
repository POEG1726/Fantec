using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Fantec.App.Services;

/// <summary>
/// Short fades for elements that appear and disappear through Visibility. Fantec drives the opacity itself, frame by frame,
/// so the fades play whatever the Windows animation setting is; Settings turns them off or changes their length.
/// </summary>
internal static class Motion
{
    public static bool Enabled { get; set; } = true;
    public static int Milliseconds { get; set; } = 250;       // fading in; fading out takes 60 % of it

    private sealed record Run(double From, double To, long Started, double Duration, bool Collapse);
    private static readonly Dictionary<UIElement, Run> Running = [];
    private static readonly ConditionalWeakTable<UIElement, object> Tracked = [];
    private static bool _ownChange;

    /// <summary>
    /// From now on the element fades in when shown and fades out before it is collapsed. With <paramref name="hold"/> it only
    /// stays on screen while the element around it fades out, so the fading panel is not emptied first.
    /// </summary>
    public static void Fade(UIElement element, bool hold = false) =>
        element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (sender, _) => Changed((UIElement)sender, hold));

    /// <summary>For elements inside templates: <c>Loaded="OnFadeLoaded"</c>.</summary>
    public static void FadeLoaded(object sender, RoutedEventArgs e)
    {
        // A template element is loaded again after scrolling or regrouping; track it once.
        if (sender is UIElement element && Tracked.TryAdd(element, Tracked)) Fade(element);
    }

    /// <summary>Fades in an element that is already visible, such as a popup's content.</summary>
    public static void FadeIn(UIElement element)
    {
        if (Enabled && Milliseconds > 0) Start(element, 0, 1, Milliseconds, collapse: false);
    }

    private static void Changed(UIElement element, bool hold)
    {
        if (_ownChange) return;
        var shown = element.Visibility == Visibility.Visible;
        if (!Enabled || Milliseconds <= 0 || (hold && shown))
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

    private static void Start(UIElement element, double from, double to, double milliseconds, bool collapse)
    {
        element.Opacity = from;
        if (Running.Count == 0) CompositionTarget.Rendering += Frame;
        Running[element] = new Run(from, to, Stopwatch.GetTimestamp(), milliseconds, collapse);
    }

    private static void Frame(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var (element, fade) in Running.ToArray())
        {
            var t = Math.Min(1, Stopwatch.GetElapsedTime(fade.Started, now).TotalMilliseconds / fade.Duration);
            var eased = 1 - (1 - t) * (1 - t);                   // ease-out
            element.Opacity = fade.From + (fade.To - fade.From) * eased;
            if (t < 1) continue;
            Running.Remove(element);
            if (fade.Collapse)
            {
                Own(() => element.Visibility = Visibility.Collapsed);
                element.Opacity = 1;
            }
        }
        if (Running.Count == 0) CompositionTarget.Rendering -= Frame;
    }

    private static void Own(Action change)
    {
        _ownChange = true;
        try { change(); }
        finally { _ownChange = false; }
    }
}
