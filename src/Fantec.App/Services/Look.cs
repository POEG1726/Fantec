using Fantec.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Fantec.App.Services;

/// <summary>Colours of the cards, used from x:Bind.</summary>
public static class Look
{
    private static Brush Get(string key) => (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Light"])[key];

    public static Brush CardBorder(bool alert) => Get(alert ? "FHot" : "FLine");
    public static Thickness CardBorderWidth(bool alert) => new(alert ? 1.5 : 1);
    public static Brush StateDot(FanState state) => Get(state switch { FanState.Alert => "FHot", FanState.Firmware => "FSub", _ => "FAccent" });
    public static Brush StateFill(FanState state) => state == FanState.Manual ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : StateDot(state);
    public static Brush StateText(FanState state) => Get(state switch { FanState.Alert => "FHot", FanState.Firmware => "FSub", _ => "FInk" });
    public static Brush BarFill(FanState state) => Get(state == FanState.Firmware ? "FSub" : "FAccent");

    /// <summary>For scroll viewers and rows: a null background is not hit by the pointer, so the wheel over a gap would miss the list.</summary>
    public static Brush Clear => new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>
    /// Loaded handler for combo boxes: hides the accent pill the template shows on keyboard focus (its colour cannot be
    /// overridden by key), and makes the drop-down open below the box.
    /// </summary>
    public static void HidePill(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (Find(combo, "Pill") is UIElement pill) pill.Visibility = Visibility.Collapsed;
        if (Find(combo, "Popup") is Popup popup) popup.ShouldConstrainToRootBounds = true;     // inside the window, where it can be placed
        combo.DropDownOpened -= PlaceDropDown;           // Loaded comes again after the card is moved
        combo.DropDownOpened += PlaceDropDown;
        if (Find(combo, "ContentPresenter") is ContentPresenter presenter && Watched.TryAdd(presenter, presenter))
            presenter.RegisterPropertyChangedCallback(ContentPresenter.ContentProperty, (_, _) =>
            {
                // WinUI empties the box at a different moment in a dialog than on a page, so put the value back whenever it does.
                if (combo.IsDropDownOpen && presenter.Content is null or "")
                    combo.DispatcherQueue.TryEnqueue(() => KeepValue(combo));
            });
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContentPresenter, object> Watched = [];

    /// <summary>The title bar's height: drop-downs stay below it.</summary>
    public static double TopLimit { get; set; }

    // WinUI puts the selected item over the box, so a long list reaches up, over the title bar. Instead the list starts
    // below the box; without room there it moves up only as far as it must, never above the title bar.
    private static void PlaceDropDown(object? sender, object e)
    {
        if (sender is not ComboBox combo || Find(combo, "Popup") is not Popup { Child: FrameworkElement list } popup) return;
        list.Opacity = 0;                                // not seen in WinUI's place for a frame
        combo.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            PlaceDropDown(combo, popup, list);
            KeepValue(combo);
            Motion.FadeIn(list);
        });
    }

    // WinUI empties the box while the list is open, because its selected row normally covers the box. The list now
    // opens below, so the box keeps showing the value; WinUI puts it back itself when the list closes.
    private static void KeepValue(ComboBox combo)
    {
        if (!combo.IsDropDownOpen || Find(combo, "ContentPresenter") is not ContentPresenter presenter) return;
        var value = combo.SelectedItem is ComboBoxItem item ? item.Content : combo.SelectedItem;
        if (value is not UIElement) presenter.Content = value;
    }

    /// <summary>Opened handler for menus: the menu fades in like the other popups.</summary>
    public static void FadeMenu(object? sender, object e)
    {
        if (sender is not FlyoutBase { XamlRoot: { } root }) return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            if (popup.Child is MenuFlyoutPresenter presenter) Motion.FadeIn(presenter);
    }

    private static void PlaceDropDown(ComboBox combo, Popup popup, FrameworkElement list)
    {
        if (!combo.IsDropDownOpen || combo.XamlRoot is not { } root || list.ActualHeight <= 0) return;
        var box = combo.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, combo.ActualHeight)).Y;
        var shown = list.TransformToVisual(null).TransformPoint(default).Y;
        var bottom = root.Size.Height - 8;
        var top = box + list.ActualHeight <= bottom ? box : Math.Max(TopLimit, bottom - list.ActualHeight);
        popup.VerticalOffset += top - shown;
    }

    /// <summary>
    /// GotFocus handler for input boxes: removes the clear button (X), which exists only once the box has its template,
    /// and undoes the select-all a number box does on focus, leaving the caret at the end.
    /// </summary>
    public static void HideClearButton(object sender, RoutedEventArgs e)
    {
        if (sender is not DependencyObject root) return;
        if (Find(root, "DeleteButton") is { } button) button.MinWidth = button.MaxWidth = 0;
        if (sender is NumberBox && e.OriginalSource is TextBox box)
            box.DispatcherQueue.TryEnqueue(() => { if (box.SelectionLength == box.Text.Length) box.Select(box.Text.Length, 0); });
    }

    /// <summary>
    /// A click inside <paramref name="area"/> but outside the focused input box moves focus to <paramref name="sink"/>,
    /// so the box commits its value. A blank spot takes no focus by itself.
    /// </summary>
    public static void BlurOnOutsideClick(UIElement area, Func<Control?> sink)
    {
        var blurred = false;
        area.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            blurred = false;
            if (area.XamlRoot is null || FocusManager.GetFocusedElement(area.XamlRoot) is not TextBox box) return;
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
                if (ReferenceEquals(node, box)) return;
            blurred = true;
            sink()?.Focus(FocusState.Pointer);
        }), true);
        // Releasing on a blank spot of a scroll viewer hands focus to its first input box, so it is moved out again.
        area.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (!blurred) return;
            blurred = false;
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is TextBox) return;            // released on an input box: that focus is wanted
            area.DispatcherQueue.TryEnqueue(() =>
            {
                if (area.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox) sink()?.Focus(FocusState.Pointer);
            });
        }), true);
    }

    /// <summary>Removes the clear button (X) of an input box; the window calls it for every box that gets focus.</summary>
    public static void HideClearButton(TextBox box)
    {
        if (Find(box, "DeleteButton") is { } button) button.MinWidth = button.MaxWidth = 0;
    }

    /// <summary>In a dialog, focus goes to its primary button (Enter does the same there), or to Close when it has none.</summary>
    public static Control? DialogButton(DependencyObject dialog) =>
        Find(dialog, "PrimaryButton") is Control { Visibility: Visibility.Visible } primary ? primary : Find(dialog, "CloseButton") as Control;

    private static FrameworkElement? Find(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Name: var n } element && n == name) return element;
            if (Find(child, name) is { } found) return found;
        }
        return null;
    }
}
