using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Fantec.App.Views;

/// <summary>Assisted setup for the first launch. Every step can be skipped.</summary>
public static class SetupDialog
{
    public static async Task ShowAsync(Session session, XamlRoot root)
    {
        var steps = new (string Title, Func<UIElement> Build)[]
        {
            ("Welcome to Fantec", () => Welcome(session)),
            ("Sensor sources", () => Sources(session)),
            ("Pair fans", () => new PairingPanel(session)),
            ("Name your fans", () => Identify(session)),
            ("Calibrate", () => new CalibrationPanel(session)),
            ("You are set", Done),
        };
        var index = 0;
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 360, Width = 560, VerticalContentAlignment = VerticalAlignment.Top };
        var progress = FormRow.Note("");
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(progress);
        content.Children.Add(host);

        var dialog = Dialogs.Create(root, "", content, "Next", "Finish later", 600);
        dialog.SecondaryButtonText = "Back";
        void Show()
        {
            dialog.Title = steps[index].Title;
            progress.Text = $"Step {index + 1} of {steps.Length}";
            host.Content = steps[index].Build();
            dialog.PrimaryButtonText = index == steps.Length - 1 ? "Finish" : "Next";
            dialog.IsSecondaryButtonEnabled = index > 0;
            dialog.CloseButtonText = index == steps.Length - 1 ? "" : "Finish later";
        }
        bool Busy() => session.Snapshot.Calibration.Running || session.Snapshot.Pairing.Running;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            if (Busy()) { e.Cancel = true; progress.Text = "Wait for the running test, or stop it first."; return; }
            if (index == steps.Length - 1) return;
            e.Cancel = true;
            index++;
            Show();
        };
        dialog.SecondaryButtonClick += (_, e) => { e.Cancel = true; if (index > 0 && !Busy()) { index--; Show(); } };
        dialog.CloseButtonClick += (_, e) => { if (Busy()) { e.Cancel = true; progress.Text = "Wait for the running test, or stop it first."; } };
        Show();
        await dialog.OpenAsync();
        // "Finish later" also counts: setup stays available in Settings and never nags again.
        if (!session.Document.Settings.SetupCompleted)
            await session.EditAsync(c => c.UpdateSettingsAsync(session.Document.Settings with { SetupCompleted = true }));
    }

    private static UIElement Welcome(Session session)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(FormRow.Note("Fantec finds your fans, matches each one with its speed sensor, measures how it behaves and then lets you assign curves. Until you enable a fan it stays under BIOS control."));
        stack.Children.Add(FormRow.Note("Before you start: close other fan software, and set the fan headers in the BIOS to a fixed speed or their defaults. During pairing and calibration fans change speed and some stop for a few seconds. Keep the PC idle."));
        stack.Children.Add(FormRow.Note("A fan whose temperature source disappears runs at 100 %. Leaving Fantec returns every fan to the BIOS."));
        if (session.Snapshot.Simulated) stack.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Title = "Simulation", Message = "No hardware is read or written in this session." });
        return stack;
    }

    private static UIElement Sources(Session session)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(FormRow.Note("Switch off what you do not need. Reading fewer devices uses less CPU."));
        stack.Children.Add(SourceToggles.Build(session));
        return stack;
    }

    private static UIElement Identify(Session session)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(FormRow.Note("Press Spin to run a fan at full speed for 5 seconds, then give it a name and a role. A water pump never runs below its minimum, so choose Case fan when a normal fan is on the pump header."));
        var list = new StackPanel { Spacing = 6 };
        foreach (var fan in session.Document.Fans.OrderBy(f => f.SpeedSensorId is null).ThenBy(f => f.Order))
        {
            var id = fan.Id;
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = new(140) });
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var name = new TextBox { Text = fan.Name, PlaceholderText = fan.SystemName, FontSize = 13 };
            name.LostFocus += (_, _) =>
            {
                if (session.Fan(id) is { } f && name.Text.Trim() is var text && text != f.Name)
                    _ = session.EditAsync(c => c.UpsertFanAsync(f with { Name = text }));
            };
            var role = new ComboBox { FontSize = 13, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Case fan", "CPU cooler fan", "Water pump", "GPU fan" }, SelectedIndex = (int)fan.Role };
            role.Loaded += Look.HidePill;
            role.SelectionChanged += (_, _) =>
            {
                if (session.Fan(id) is { } f && (int)f.Role != role.SelectedIndex)
                    _ = session.EditAsync(c => c.UpsertFanAsync(f with { Role = (FanRole)role.SelectedIndex }));
            };
            var spin = new Button { Content = "Spin", FontSize = 13 };
            spin.Click += async (_, _) => await session.RunAsync(() => session.Client.OverrideFanAsync(id, 100, 5));
            Grid.SetColumn(role, 1);
            Grid.SetColumn(spin, 2);
            grid.Children.Add(name);
            grid.Children.Add(role);
            grid.Children.Add(spin);
            list.Children.Add(grid);
        }
        stack.Children.Add(Wheel.Scroll(new ScrollView { Content = list, MaxHeight = 400, Padding = new(0, 0, 14, 0), Background = Look.Clear }));
        return stack;
    }

    private static UIElement Done()
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(FormRow.Note("Create curves at the bottom of Home and choose one for each fan. Save the result to a profile slot on the left."));
        stack.Children.Add(FormRow.Note("Unsaved changes are kept automatically and survive a restart. You can run this setup again from Settings."));
        return stack;
    }
}

public static class SourceToggles
{
    private static readonly string[] Groups = ["CPU", "GPU", "Motherboard", "Memory", "Storage", "Liquid cooling"];

    public static UIElement Build(Session session)
    {
        var stack = new StackPanel { Spacing = 0 };
        foreach (var group in Groups)
            stack.Children.Add(FormRow.Toggle(group, !session.Document.Settings.DisabledSources.Contains(group), on =>
            {
                var s = session.Document.Settings;
                IReadOnlyList<string> disabled = on ? [.. s.DisabledSources.Where(g => g != group)] : [.. s.DisabledSources.Append(group).Distinct()];
                _ = session.EditAsync(c => c.UpdateSettingsAsync(s with { DisabledSources = disabled }));
            }));
        return stack;
    }
}
