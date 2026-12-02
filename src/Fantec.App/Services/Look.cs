using Fantec.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Fantec.App.Services;

/// <summary>Colours of the cards, used from x:Bind.</summary>
public static class Look
{
    private static Brush Get(string key) => (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Light"])[key];

    public static Brush CardBorder(bool alert, bool highlighted) => Get(alert ? "FHot" : highlighted ? "FAccent" : "FLine");
    public static Thickness CardBorderWidth(bool alert) => new(alert ? 1.5 : 1);
    public static Brush StateDot(FanState state) => Get(state switch { FanState.Alert => "FHot", FanState.Firmware => "FSub", _ => "FAccent" });
    public static Brush StateFill(FanState state) => state == FanState.Manual ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : StateDot(state);
    public static Brush StateText(FanState state) => Get(state switch { FanState.Alert => "FHot", FanState.Firmware => "FSub", _ => "FInk" });
    public static Brush BarFill(FanState state) => Get(state == FanState.Firmware ? "FSub" : "FAccent");

    /// <summary>For scroll viewers and rows: a null background is not hit by the pointer, so the wheel over a gap would miss the list.</summary>
    public static Brush Clear => new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>Loaded handler for combo boxes: hides the accent pill the template shows on keyboard focus (its colour cannot be overridden by key).</summary>
    public static void HidePill(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject root && Find(root, "Pill") is UIElement pill) pill.Visibility = Visibility.Collapsed;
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
        area.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (area.XamlRoot is null || FocusManager.GetFocusedElement(area.XamlRoot) is not TextBox box) return;
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
                if (ReferenceEquals(node, box)) return;
            sink()?.Focus(FocusState.Pointer);
        }), true);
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
