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

    /// <summary>
    /// Flat borders, dark off toggles, thin sky-blue sliders, no focus frame on combo boxes. The stock control styles do not
    /// see these keys at app level, so they go into the resources of the window root and of every dialog.
    /// </summary>
    public static void ApplyControlLook(ResourceDictionary resources)
    {
        var line = Color.FromArgb(255, 0xDF, 0xE1, 0xE4);
        var off = Color.FromArgb(255, 0x4A, 0x4D, 0x52);
        var sky = Color.FromArgb(255, 0x0E, 0xA5, 0xE9);
        void Set(Color color, params string[] keys) { foreach (var key in keys) resources[key] = new SolidColorBrush(color); }
        Set(line, "ButtonBorderBrush", "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed",
            "ComboBoxBorderBrush", "ComboBoxBorderBrushPointerOver", "ComboBoxBorderBrushPressed",
            "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "SliderTrackFill", "SliderTrackFillPointerOver", "SliderTrackFillPressed");
        Set(Colors.White, "ComboBoxBackground", "TextControlBackground", "ComboBoxDropDownBackground");   // drop-downs open in the window: solid, not acrylic
        Set(line, "ComboBoxDropDownBorderBrush");
        // Toggle switches look the same under the pointer. The off frame, the off fill and the area behind are colour
        // animations in the template: those keys take a Color, and a brush there leaves the frame invisible on hover.
        Set(off, "ToggleSwitchStrokeOff", "ToggleSwitchKnobFillOff", "ToggleSwitchKnobFillOffPointerOver", "ToggleSwitchKnobFillOffPressed");
        Set(sky, "ToggleSwitchFillOn", "ToggleSwitchFillOnPointerOver", "ToggleSwitchFillOnPressed",
            "ToggleSwitchStrokeOn", "ToggleSwitchStrokeOnPointerOver", "ToggleSwitchStrokeOnPressed");
        Set(Colors.White, "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed");
        foreach (var key in new[] { "ToggleSwitchStrokeOffPointerOver", "ToggleSwitchStrokeOffPressed" }) resources[key] = off;
        foreach (var key in new[] { "ToggleSwitchFillOffPointerOver", "ToggleSwitchFillOffPressed" }) resources[key] = Color.FromArgb(0x06, 0, 0, 0);
        foreach (var key in new[] { "ToggleSwitchContainerBackgroundPointerOver", "ToggleSwitchContainerBackgroundPressed" }) resources[key] = Colors.Transparent;
        Set(sky, "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed",
            "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed");
        Set(Colors.Transparent, "ComboBoxBackgroundBorderBrushFocused");
        resources["ToggleSwitchOuterBorderStrokeThickness"] = 2d;
        resources["ProgressBarTrackHeight"] = 4d;
        resources["ProgressBarMinHeight"] = 4d;
        resources["SliderTrackThemeHeight"] = 4d;
        resources["SliderHorizontalThumbWidth"] = 14d;
        resources["SliderHorizontalThumbHeight"] = 14d;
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
