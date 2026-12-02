using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Fantec.App.Services;

/// <summary>
/// Mouse-wheel scrolling for a ScrollView: every notch moves the same distance. A notch moves the target and the view
/// eases toward it each frame, then stops, with no glide. Quick notches only move the target further, so nothing restarts.
/// The ScrollView ignores the wheel itself, so this is the only thing moving it.
/// </summary>
internal static class Wheel
{
    private const double PixelsPerNotch = 150;
    private const double Settle = 0.08;           // seconds: how quickly the view catches up with the target
    // An idle window takes a few frames to start drawing again. A late frame moves one frame's worth, not the whole wait.
    private const double LongestStep = 1 / 60.0;

    private sealed class State
    {
        public double Target, Current;
        public long Last;
        public bool Running;
    }

    private static readonly Dictionary<ScrollView, State> Running = [];

    public static ScrollView Scroll(ScrollView view)
    {
        var state = new State();
        view.IgnoredInputKinds |= ScrollingInputKinds.MouseWheel;
        view.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            var properties = e.GetCurrentPoint(view).Properties;
            if (properties.IsHorizontalMouseWheel || e.KeyModifiers != VirtualKeyModifiers.None) return;
            if (!state.Running) state.Target = state.Current = view.VerticalOffset;
            var target = Math.Clamp(state.Target - properties.MouseWheelDelta / 120.0 * PixelsPerNotch, 0, view.ScrollableHeight);
            if (target == state.Target && !state.Running) return;     // at the end: let an outer list scroll instead
            e.Handled = true;
            state.Target = target;
            if (!Motion.Enabled)
            {
                state.Current = target;
                view.ScrollTo(0, target, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                return;
            }
            if (state.Running) return;
            state.Running = true;
            if (Running.Count == 0) CompositionTarget.Rendering += Frame;
            Running[view] = state;
            Step(view, state, LongestStep);      // move at once, without waiting for the first frame
            state.Last = Stopwatch.GetTimestamp();
        }), false);
        return view;
    }

    private static void Frame(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var (view, state) in Running.ToArray())
        {
            var seconds = Math.Min(Stopwatch.GetElapsedTime(state.Last, now).TotalSeconds, LongestStep);
            state.Last = now;
            Step(view, state, seconds);
        }
        if (Running.Count == 0) CompositionTarget.Rendering -= Frame;
    }

    private static void Step(ScrollView view, State state, double seconds)
    {
        state.Target = Math.Min(state.Target, view.ScrollableHeight);
        state.Current += (state.Target - state.Current) * (1 - Math.Exp(-seconds / Settle));
        if (Math.Abs(state.Target - state.Current) < 0.5)
        {
            state.Current = state.Target;
            state.Running = false;
            Running.Remove(view);
        }
        view.ScrollTo(0, state.Current, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
    }
}
