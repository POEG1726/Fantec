using Fantec.App.ViewModels;
using Microsoft.UI.Xaml;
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

    /// <summary>Loaded handler for combo boxes: hides the accent pill the template shows on keyboard focus (its colour cannot be overridden by key).</summary>
    public static void HidePill(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject root && Find(root, "Pill") is UIElement pill) pill.Visibility = Visibility.Collapsed;
    }

    /// <summary>GotFocus handler for input boxes: removes the clear button (X). It exists only once the box has its template.</summary>
    public static void HideClearButton(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject root && Find(root, "DeleteButton") is { } button) button.MinWidth = button.MaxWidth = 0;
    }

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
