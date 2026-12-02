using System.Diagnostics;
using Fantec.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Fantec.App.Controls;

/// <summary>
/// Wrapping grid of equal-width cards; each row is as tall as its tallest card and cards keep their own height.
/// A dragged card follows the pointer while the others make room for it at the slot nearest the pointer and slide there.
/// </summary>
public sealed partial class CardGrid : Panel
{
    public double MinItemWidth { get; set; } = 214;
    public double Spacing { get; set; } = 12;

    private UIElement? _dragged;
    private int _from, _to;
    private Point _pointer, _grab;
    // Set when the order changes; only then do moved cards slide. Other moves, such as a card above growing, stay instant.
    private bool _reordered;
    private Rect[] _slots = [];
    private int _columns = 1;
    private Dictionary<UIElement, Point> _origins = [];
    private readonly Dictionary<UIElement, (Point From, long Started)> _sliding = [];
    private bool _hooked;

    public bool Dragging => _dragged is not null;

    private static bool On => Motion.Enabled && Motion.Milliseconds > 0;

    private int Columns(double width) =>
        double.IsInfinity(width) ? Math.Max(1, Children.Count) : Math.Max(1, (int)((width + Spacing) / (MinItemWidth + Spacing)));

    private double ItemWidth(double width, int columns) =>
        double.IsInfinity(width) ? MinItemWidth : Math.Max(0, (width - Spacing * (columns - 1)) / columns);

    // The cards in layout order: while dragging, the dragged one sits at the drop index.
    private List<UIElement> Sequence()
    {
        var cards = Children.ToList();
        if (_dragged is not null && cards.Remove(_dragged)) cards.Insert(Math.Min(_to, cards.Count), _dragged);
        return cards;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = Columns(availableSize.Width);
        var itemWidth = ItemWidth(availableSize.Width, columns);
        var cards = Sequence();
        double height = 0, row = 0;
        for (var i = 0; i < cards.Count; i++)
        {
            var child = cards[i];
            child.Measure(new Size(itemWidth, double.PositiveInfinity));
            row = Math.Max(row, child.DesiredSize.Height);
            if (i % columns == columns - 1 || i == cards.Count - 1)
            {
                height += row + (height > 0 ? Spacing : 0);
                row = 0;
            }
        }
        var width = double.IsInfinity(availableSize.Width) ? columns * itemWidth + (columns - 1) * Spacing : availableSize.Width;
        return new Size(cards.Count == 0 ? 0 : width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var itemWidth = ItemWidth(finalSize.Width, columns);
        var cards = Sequence();
        var slots = new Rect[cards.Count];
        double y = 0;
        for (var start = 0; start < cards.Count; start += columns)
        {
            var end = Math.Min(start + columns, cards.Count);
            double row = 0;
            for (var i = start; i < end; i++) row = Math.Max(row, cards[i].DesiredSize.Height);
            for (var i = start; i < end; i++)
            {
                slots[i] = new Rect((i - start) * (itemWidth + Spacing), y, itemWidth, cards[i].DesiredSize.Height);
                cards[i].Arrange(slots[i]);
            }
            y += row + Spacing;
        }

        var origins = new Dictionary<UIElement, Point>();
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var origin = new Point(slots[i].X, slots[i].Y);
            origins[card] = origin;
            // Slide from where the card is shown now, so a card already sliding turns without a jump.
            if (card != _dragged && _reordered && On && _origins.TryGetValue(card, out var old) && old != origin)
            {
                var shown = Offset(card);
                Slide(card, new Point(old.X + shown.X - origin.X, old.Y + shown.Y - origin.Y));
            }
        }
        foreach (var gone in _sliding.Keys.Where(card => !origins.ContainsKey(card)).ToList()) _sliding.Remove(gone);
        Hook();
        _slots = slots;
        _columns = columns;
        _origins = origins;
        _reordered = false;
        if (_dragged is not null) Follow();
        return finalSize;
    }

    /// <summary>Lifts <paramref name="child"/>; <paramref name="pointer"/> is relative to the grid.</summary>
    public void BeginDrag(UIElement child, Point pointer)
    {
        var index = Children.IndexOf(child);
        if (index < 0) return;
        _sliding.Remove(child);
        Hook();
        var origin = _origins.GetValueOrDefault(child);
        var shown = Offset(child);
        _grab = new Point(pointer.X - origin.X - shown.X, pointer.Y - origin.Y - shown.Y);
        _pointer = pointer;
        _dragged = child;
        _from = _to = index;
        Canvas.SetZIndex(child, 2);      // above a card still landing from the last drop
        child.Opacity = 0.8;
    }

    public void MoveDrag(Point pointer)
    {
        if (_dragged is null) return;
        _pointer = pointer;
        Follow();
        var to = Nearest(pointer);
        if (to == _to) return;
        _to = to;
        _reordered = true;
        InvalidateMeasure();
    }

    /// <summary>Puts the card down and returns where it was dropped, or null where it started.</summary>
    public int? EndDrag()
    {
        if (_dragged is null) return null;
        var (from, to) = (_from, _to);
        PutDown();
        return to == from ? null : to;
    }

    public void CancelDrag()
    {
        if (_dragged is not null) PutDown();
    }

    private void PutDown()
    {
        var card = _dragged!;
        _dragged = null;
        _reordered = true;
        card.ClearValue(UIElement.OpacityProperty);
        Slide(card, On ? Offset(card) : default);
        // It stays on top until it lands.
        if (_sliding.ContainsKey(card)) Canvas.SetZIndex(card, 1);
        else card.ClearValue(Canvas.ZIndexProperty);
        InvalidateMeasure();
    }

    private void Follow()
    {
        var origin = _origins.GetValueOrDefault(_dragged!);
        Move(_dragged!, new Point(_pointer.X - _grab.X - origin.X, _pointer.Y - _grab.Y - origin.Y));
    }

    // Columns never move, so the nearest one is taken. Rows move with the cards in them: the card enters another row once
    // the pointer crosses that row's middle less half the card, which is the same point on the way back, so a resting
    // pointer never flips between two slots. With equal heights this is the slot nearest the pointer.
    private int Nearest(Point pointer)
    {
        if (_slots.Length == 0) return _to;
        var width = _slots[0].Width;
        var column = Math.Clamp((int)Math.Round((pointer.X - width / 2) / (width + Spacing)), 0, _columns - 1);
        var half = (_dragged!.DesiredSize.Height + Spacing) / 2;
        var rows = (_slots.Length + _columns - 1) / _columns;
        var row = Math.Min(_to, _slots.Length - 1) / _columns;
        var target = row;
        for (var r = row + 1; r < rows && pointer.Y > Middle(r) - half; r++) target = r;
        if (target == row)
            for (var r = row - 1; r >= 0 && pointer.Y < Middle(r) + half; r--) target = r;
        return Math.Min(target * _columns + column, _slots.Length - 1);
    }

    private double Middle(int row)
    {
        var start = row * _columns;
        double height = 0;
        for (var i = start; i < Math.Min(start + _columns, _slots.Length); i++) height = Math.Max(height, _slots[i].Height);
        return _slots[start].Y + height / 2;
    }

    private void Slide(UIElement card, Point from)
    {
        Move(card, from);
        if (from.X == 0 && from.Y == 0) _sliding.Remove(card);
        else _sliding[card] = (from, Stopwatch.GetTimestamp());
        Hook();
    }

    // Listens to frames only while a card is sliding.
    private void Hook()
    {
        if (_sliding.Count > 0 == _hooked) return;
        _hooked = !_hooked;
        if (_hooked) CompositionTarget.Rendering += Frame;
        else CompositionTarget.Rendering -= Frame;
    }

    private void Frame(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var (card, slide) in _sliding.ToArray())
        {
            var t = Math.Min(1, Stopwatch.GetElapsedTime(slide.Started, now).TotalMilliseconds / Math.Max(1, Motion.Milliseconds));
            var left = 1 - Math.Sin(t * Math.PI / 2);     // the same ease-out as Motion
            Move(card, new Point(slide.From.X * left, slide.From.Y * left));
            if (t < 1) continue;
            _sliding.Remove(card);
            card.ClearValue(Canvas.ZIndexProperty);
        }
        Hook();
    }

    private static Point Offset(UIElement card) =>
        card.RenderTransform is TranslateTransform translate ? new Point(translate.X, translate.Y) : default;

    private static void Move(UIElement card, Point offset)
    {
        if (card.RenderTransform is not TranslateTransform translate) card.RenderTransform = translate = new TranslateTransform();
        translate.X = offset.X;
        translate.Y = offset.Y;
    }
}
