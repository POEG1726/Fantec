using Fantec.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Fantec.App.Views;

/// <summary>
/// A panel over the window in the app's own look: page background, white section cards, no shadow.
/// A click outside it or Escape cancels, like Cancel.
/// </summary>
public static class Sheet
{
    private static Style Style(string key) => (Style)Application.Current.Resources[key];

    public static Task<bool> OpenAsync(XamlRoot root, string title, UIElement content, string action)
    {
        var done = new TaskCompletionSource<bool>();
        var popup = new Popup { XamlRoot = root, ShouldConstrainToRootBounds = true };

        var save = new Button { Content = action, Style = Style("FocusAccentButton"), MinWidth = 96 };
        var cancel = new Button { Content = "Cancel", MinWidth = 96 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 16, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 2);

        var heading = new TextBlock { Text = title, Style = Style("TitleText"), FontSize = 18, Margin = new(0, 0, 0, 14) };
        var scroll = Wheel.Scroll(new ScrollView { Content = content, Background = Look.Clear });
        Grid.SetRow(scroll, 1);

        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.Children.Add(heading);
        body.Children.Add(scroll);
        body.Children.Add(buttons);

        var panel = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["FBackground"],
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["FLine"],
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(20, 16, 20, 16),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            RequestedTheme = ElementTheme.Light, TabFocusNavigation = KeyboardNavigationMode.Cycle, Child = body,
        };
        Theming.ApplyControlLook(panel.Resources);
        Look.BlurOnOutsideClick(panel, () => cancel);

        var overlay = new Grid { Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SmokeFillColorDefaultBrush"] };
        overlay.Children.Add(panel);
        void Fit()
        {
            overlay.Width = root.Size.Width;
            overlay.Height = root.Size.Height;
            panel.MaxHeight = Math.Max(200, root.Size.Height - 48);
        }
        void Resized(XamlRoot sender, XamlRootChangedEventArgs e) => Fit();
        void Close(bool result)
        {
            done.TrySetResult(result);
            popup.IsOpen = false;
        }

        overlay.PointerPressed += (_, e) => { if (ReferenceEquals(e.OriginalSource, overlay)) Close(false); };
        overlay.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            e.Handled = true;
            Close(false);
        };
        save.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        popup.Closed += (_, _) =>
        {
            root.Changed -= Resized;
            done.TrySetResult(false);
        };

        Fit();
        root.Changed += Resized;
        popup.Child = overlay;
        popup.IsOpen = true;
        Motion.FadeIn(overlay);
        cancel.Focus(FocusState.Pointer);    // keys go to the sheet; no focus ring until the keyboard is used
        return done.Task;
    }
}
