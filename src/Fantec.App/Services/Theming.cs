using System.Globalization;
using System.Runtime.InteropServices;
using Fantec.Contracts;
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
    private static string _accent = "";
    private static ElementTheme? _caption;

    public static Brush Brush(FrameworkElement element, string key)
    {
        var theme = element.ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        return (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme])[key];
    }

    public static void Apply(FrameworkElement root, AppWindow window, Settings settings)
    {
        var theme = settings.Theme switch { ThemeMode.Light => ElementTheme.Light, ThemeMode.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
        if (root.RequestedTheme != theme) root.RequestedTheme = theme;
        ApplyCaption(window, root.ActualTheme);
        if (_accent == settings.AccentColor || !TryParse(settings.AccentColor, out var color)) return;
        _accent = settings.AccentColor;
        SetColors("Light", color, Color.FromArgb(255, 0x00, 0x67, 0xC0), Colors.White);
        SetColors("Dark", Lighten(color, 0.55), Color.FromArgb(255, 0x4C, 0xC2, 0xFF), Colors.Black);
    }

    public static void ApplyCaption(AppWindow window, ElementTheme theme)
    {
        if (_caption == theme) return;          // these setters take several ms; every edit calls Apply
        _caption = theme;
        window.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        window.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        window.TitleBar.ButtonForegroundColor = theme == ElementTheme.Dark ? Colors.White : Colors.Black;
    }

    // Two colours on purpose: the chosen accent marks curves and selections, controls stay blue on every PC.
    private static void SetColors(string theme, Color accent, Color control, Color text)
    {
        var values = new Dictionary<string, Color>
        {
            ["FAccent"] = accent,
            ["FWash"] = Color.FromArgb(0x26, accent.R, accent.G, accent.B),
            ["AccentFillColorDefaultBrush"] = control,
            ["AccentFillColorSecondaryBrush"] = Color.FromArgb(0xE6, control.R, control.G, control.B),
            ["AccentFillColorTertiaryBrush"] = Color.FromArgb(0xCC, control.R, control.G, control.B),
            ["TextOnAccentFillColorPrimaryBrush"] = text,
            ["TextOnAccentFillColorSecondaryBrush"] = Color.FromArgb(0xC0, text.R, text.G, text.B),
        };
        Recolor(Application.Current.Resources, theme, values);
    }

    // The control styles alias these brushes, so the brush objects are recoloured in place wherever they are defined.
    private static void Recolor(ResourceDictionary dictionary, string theme, Dictionary<string, Color> values)
    {
        foreach (var key in theme == "Dark" ? new[] { "Dark", "Default" } : ["Light"])
            if (dictionary.ThemeDictionaries.TryGetValue(key, out var found) && found is ResourceDictionary themed)
                foreach (var (name, color) in values)
                    if (themed.TryGetValue(name, out var value) && value is SolidColorBrush brush) brush.Color = color;
        foreach (var merged in dictionary.MergedDictionaries) Recolor(merged, theme, values);
    }

    private static Color Lighten(Color c, double amount)
    {
        byte Mix(byte v) => (byte)(v + (255 - v) * amount);
        return Color.FromArgb(255, Mix(c.R), Mix(c.G), Mix(c.B));
    }

    private static bool TryParse(string text, out Color color)
    {
        color = default;
        if (text.Length != 7 || text[0] != '#' || !int.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return false;
        color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }
}
