using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Fantec.App.Controls;

/// <summary>Small builders for label + control rows, used where the set of rows depends on the data.</summary>
public static class FormRow
{
    private static Style Style(string key) => (Style)Application.Current.Resources[key];

    public static Grid Labeled(string label, FrameworkElement control, string? help = null)
    {
        var grid = new Grid { ColumnSpacing = 8, MinHeight = 32 };
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var text = new TextBlock { Text = label, Style = Style("BodyText"), TextWrapping = TextWrapping.Wrap };
        if (help is not null) ToolTipService.SetToolTip(text, help);
        Grid.SetColumn(control, 1);
        AutomationProperties.SetName(control, label);
        grid.Children.Add(text);
        grid.Children.Add(control);
        return grid;
    }

    public static Grid Number(string label, double value, double min, double max, double step, Action<double> changed, string? help = null, double width = 112)
    {
        // No spin buttons: the compact ones float in a popup that does not scroll with the page. Arrow keys still step.
        var box = new NumberBox { Value = value, Minimum = min, Maximum = max, SmallChange = step, Width = width };
        box.GotFocus += Services.Look.HideClearButton;
        box.ValueChanged += (s, e) =>
        {
            if (double.IsNaN(e.NewValue)) { s.Value = e.OldValue; return; }
            if (e.NewValue != e.OldValue) changed(e.NewValue);
        };
        return Labeled(label, box, help);
    }

    public static Grid Toggle(string label, bool value, Action<bool> changed, string? help = null)
    {
        var toggle = new ToggleSwitch { IsOn = value, OnContent = "", OffContent = "", MinWidth = 0 };
        toggle.Toggled += (_, _) => changed(toggle.IsOn);
        return Labeled(label, toggle, help);
    }

    public static Grid Combo<T>(string label, IReadOnlyList<(T Value, string Name)> items, T selected, Action<T> changed, string? help = null, double width = 132)
    {
        var combo = new ComboBox { Width = width, FontSize = 13 };
        combo.Loaded += Services.Look.HidePill;
        foreach (var item in items) combo.Items.Add(item.Name);
        combo.SelectedIndex = Math.Max(-1, items.ToList().FindIndex(i => EqualityComparer<T>.Default.Equals(i.Value, selected)));
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) changed(items[combo.SelectedIndex].Value); };
        return Labeled(label, combo, help);
    }

    public static Grid Text(string label, string value, Action<string> changed, double width = 180, string? help = null, string placeholder = "")
    {
        var box = new TextBox { Text = value, Width = width, PlaceholderText = placeholder };
        box.GotFocus += Services.Look.HideClearButton;
        box.LostFocus += (_, _) => { if (box.Text != value) { value = box.Text; changed(value); } };
        return Labeled(label, box, help);
    }

    public static TextBlock Heading(string text) => new() { Text = text, Style = Style("StrongText"), Margin = new(0, 10, 0, 2) };
    public static TextBlock Note(string text) => new() { Text = text, Style = Style("SubText"), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None };
}
