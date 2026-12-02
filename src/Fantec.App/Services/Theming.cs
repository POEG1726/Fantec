using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Fantec.App.Services;

public static partial class Native
{
    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint hwnd);
}

public static class Theming
{
    private static bool _recolored;

    public static Brush Brush(FrameworkElement element, string key) =>
        (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Light"])[key];

    public static void Apply(FrameworkElement root, AppWindow window)
    {
        if (root.RequestedTheme != ElementTheme.Light) root.RequestedTheme = ElementTheme.Light;
        ApplyCaption(window);
        if (_recolored) return;
        _recolored = true;
        var sky = Color.FromArgb(255, 0x0E, 0xA5, 0xE9);
        Recolor(Application.Current.Resources, new Dictionary<string, Color>
        {
            ["AccentFillColorDefaultBrush"] = sky,
            ["AccentFillColorSecondaryBrush"] = Color.FromArgb(0xE6, sky.R, sky.G, sky.B),
            ["AccentFillColorTertiaryBrush"] = Color.FromArgb(0xCC, sky.R, sky.G, sky.B),
            ["TextOnAccentFillColorPrimaryBrush"] = Colors.White,
        });
    }

    public static void ApplyCaption(AppWindow window)
    {
        var bar = window.TitleBar;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = Color.FromArgb(255, 0x14, 0x14, 0x14);
        bar.ButtonHoverBackgroundColor = Color.FromArgb(0x1A, 0, 0, 0);
        bar.ButtonHoverForegroundColor = Color.FromArgb(255, 0x14, 0x14, 0x14);
        bar.ButtonPressedBackgroundColor = Color.FromArgb(0x33, 0, 0, 0);
        bar.ButtonPressedForegroundColor = Color.FromArgb(255, 0x14, 0x14, 0x14);
    }

    // The stock control styles alias the accent brushes, so overriding the keys is not enough: the brush objects are recoloured in place.
    private static void Recolor(ResourceDictionary dictionary, Dictionary<string, Color> values)
    {
        foreach (var key in new[] { "Light", "Default" })
            if (dictionary.ThemeDictionaries.TryGetValue(key, out var found) && found is ResourceDictionary themed)
                foreach (var (name, color) in values)
                    if (themed.TryGetValue(name, out var value) && value is SolidColorBrush brush) brush.Color = color;
        foreach (var merged in dictionary.MergedDictionaries) Recolor(merged, values);
    }
}
