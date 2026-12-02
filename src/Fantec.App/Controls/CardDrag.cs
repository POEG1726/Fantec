using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Fantec.App.Controls;

/// <summary>
/// Drags the cards of an ItemsControl whose panel is a <see cref="CardGrid"/> into a new order. A press that a control on
/// the card takes never starts a drag, and the card lifts only after the pointer has moved a few pixels.
/// Near the top or bottom of the page the page scrolls on its own.
/// </summary>
internal static class CardDrag
{
    private const double Threshold = 6;
    private const double Edge = 48;
    private const double Speed = 14;        // pixels per frame right at the edge

    // One press or drag at a time, in whichever list it started.
    private static ItemsControl? _list;
    private static ScrollView? _scroll;
    private static Action<int, int>? _dropped;
    private static UIElement? _root;
    private static UIElement? _card;
    private static uint _pointer;
    private static Point _start, _at;       // relative to _root
    private static CardGrid? _grid;         // set once the card is lifted
    private static object? _lifted;

    private static readonly KeyEventHandler Escape = (_, e) =>
    {
        if (e.Key != VirtualKey.Escape || _grid is null) return;
        e.Handled = true;
        _grid.CancelDrag();
        Stop();
    };

    public static bool Active => _grid is not null;

    /// <summary>True for the card lifted by the last drag, until the next press, so its release is not a click.</summary>
    public static bool JustDropped(object card) => _lifted is not null && ReferenceEquals((card as FrameworkElement)?.DataContext, _lifted);

    /// <summary><paramref name="dropped"/> gets the old and new index in the list's items.</summary>
    public static void Attach(ItemsControl list, ScrollView scroll, Action<int, int> dropped)
    {
        // Not for handled presses: those belong to a control on the card.
        list.PointerPressed += (_, e) =>
        {
            _lifted = null;
            if (_grid is not null || list.XamlRoot?.Content is not UIElement root) return;
            var point = e.GetCurrentPoint(root);
            if (!point.Properties.IsLeftButtonPressed || Card(list, e.OriginalSource as DependencyObject) is not { } card) return;
            (_list, _scroll, _dropped, _root, _card, _pointer, _start, _at) = (list, scroll, dropped, root, card, e.Pointer.PointerId, point.Position, point.Position);
        };
        list.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Moved), true);
        list.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Released), true);
        list.PointerCaptureLost += (sender, _) =>
        {
            if (_grid is null || !ReferenceEquals(sender, _list)) return;
            _grid.CancelDrag();
            Stop();
        };
    }

    private static void Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_list is not { } list || !ReferenceEquals(sender, list) || e.Pointer.PointerId != _pointer) return;
        var point = e.GetCurrentPoint(_root);
        if (!point.Properties.IsLeftButtonPressed)
        {
            if (_grid is null) _list = null;     // released somewhere else
            return;
        }
        _at = point.Position;
        if (_grid is null)
        {
            if (Math.Abs(_at.X - _start.X) <= Threshold && Math.Abs(_at.Y - _start.Y) <= Threshold) return;
            if (list.ItemsPanelRoot is not CardGrid grid || !list.CapturePointer(e.Pointer))
            {
                _list = null;
                return;
            }
            grid.BeginDrag(_card!, ToGrid(grid, _start));
            _grid = grid;
            _lifted = (_card as FrameworkElement)?.DataContext;
            _root!.AddHandler(UIElement.KeyDownEvent, Escape, true);
            CompositionTarget.Rendering += Frame;
        }
        _grid.MoveDrag(ToGrid(_grid, _at));
    }

    private static void Released(object sender, PointerRoutedEventArgs e)
    {
        if (_list is not { } list || !ReferenceEquals(sender, list) || e.Pointer.PointerId != _pointer) return;
        if (_grid is null)
        {
            _list = null;
            return;
        }
        var from = list.IndexFromContainer(_card);
        var to = _grid.EndDrag();
        var dropped = _dropped!;
        Stop();
        if (to is { } index) dropped(from, index);
    }

    private static void Stop()
    {
        var list = _list!;
        _root!.RemoveHandler(UIElement.KeyDownEvent, Escape);
        CompositionTarget.Rendering -= Frame;
        (_list, _scroll, _dropped, _root, _card, _grid) = (null, null, null, null, null, null);
        list.ReleasePointerCaptures();
    }

    // Scrolls when the pointer is near the top or bottom of the page, and keeps the card under the pointer as the page moves.
    private static void Frame(object? sender, object e)
    {
        if (_grid is null) return;
        var y = _at.Y - _scroll!.TransformToVisual(_root).TransformPoint(default).Y;
        var step = y < Edge ? -Math.Min(1, (Edge - y) / Edge)
            : y > _scroll.ActualHeight - Edge ? Math.Min(1, (y - _scroll.ActualHeight + Edge) / Edge) : 0;
        if (step != 0) _scroll.ScrollBy(0, step * Speed, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
        _grid.MoveDrag(ToGrid(_grid, _at));
    }

    private static Point ToGrid(UIElement grid, Point point)
    {
        var origin = grid.TransformToVisual(_root).TransformPoint(default);
        return new Point(point.X - origin.X, point.Y - origin.Y);
    }

    // The card under the pointer: the child of the list's panel that holds the pressed element.
    private static UIElement? Card(ItemsControl list, DependencyObject? node)
    {
        var panel = list.ItemsPanelRoot;
        for (; node is not null && panel is not null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(VisualTreeHelper.GetParent(node), panel)) return node as UIElement;
        return null;
    }
}
