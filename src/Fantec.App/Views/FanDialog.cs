using System.Globalization;
using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Fantec.App.Views;

/// <summary>All settings of one fan. Edits a copy and saves it once.</summary>
public static class FanDialog
{
    public static async Task ShowAsync(Session session, string fanId, XamlRoot root)
    {
        if (session.Fan(fanId) is not { } fan) return;
        var left = new StackPanel { Spacing = 4, Width = 320 };
        var right = new StackPanel { Spacing = 4, Width = 320 };

        left.Children.Add(FormRow.Text("Name", fan.Name, v => fan = fan with { Name = v.Trim() }, placeholder: fan.SystemName));
        left.Children.Add(FormRow.Combo("Role",
            [(FanRole.Case, "Case fan"), (FanRole.CpuCooler, "CPU cooler fan"), (FanRole.Pump, "Water pump"), (FanRole.Gpu, "GPU fan")], fan.Role, v => fan = fan with { Role = v }));
        var speeds = new List<(string? Value, string Name)> { (null, "Not paired") };
        speeds.AddRange(session.Snapshot.Sensors.Where(s => s.Kind == SensorKind.FanSpeed).Select(s => ((string?)s.Id, session.SensorName(s.Id))));
        left.Children.Add(FormRow.Combo("Speed sensor", speeds, fan.SpeedSensorId, v => fan = fan with { SpeedSensorId = v }, width: 180));
        left.Children.Add(FormRow.Toggle("Hide this fan", fan.Hidden, v => fan = fan with { Hidden = v }, "Moves it to the hidden group. It keeps running."));

        left.Children.Add(FormRow.Heading("Offset"));
        left.Children.Add(FormRow.Number("Offset %", fan.Offset, -100, 100, 0.5, v => fan = fan with { Offset = v },
            "Added to the curve or manual value of this fan only. A 50 % curve with −10 runs this fan at 40 %."));
        left.Children.Add(FormRow.Toggle("Proportional", fan.OffsetMode == OffsetMode.Proportional,
            v => fan = fan with { OffsetMode = v ? OffsetMode.Proportional : OffsetMode.Absolute }, "−10 then means 10 % less than the curve value: 50 % becomes 45 %."));

        left.Children.Add(FormRow.Heading("Avoid regions"));
        var regions = new TextBox
        {
            Text = string.Join(", ", fan.AvoidRegions.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.From:0.#}-{r.To:0.#}"))),
            PlaceholderText = "For example 42-48, 70-74", FontSize = 13,
        };
        regions.LostFocus += (_, _) => fan = fan with { AvoidRegions = ParseRegions(regions.Text) };
        left.Children.Add(regions);
        left.Children.Add(FormRow.Note("Duty ranges that rattle or hum. The fan skips them."));

        right.Children.Add(FormRow.Heading("Response"));
        right.Children.Add(FormRow.Number("Step up %/s", fan.StepUp, 0.1, 100, 1, v => fan = fan with { StepUp = v }));
        right.Children.Add(FormRow.Number("Step down %/s", fan.StepDown, 0.1, 100, 1, v => fan = fan with { StepDown = v }));
        right.Children.Add(FormRow.Number("Start %", fan.StartDuty, 0, 100, 1, v => fan = fan with { StartDuty = v }, "Used to get a stopped fan moving."));
        right.Children.Add(FormRow.Number("Stop %", fan.StopDuty, 0, 100, 1, v => fan = fan with { StopDuty = v }, "Below this the fan is stopped."));
        right.Children.Add(FormRow.Number("Minimum %", fan.MinDuty, 0, 100, 1, v => fan = fan with { MinDuty = v }));
        right.Children.Add(FormRow.Number("Maximum %", fan.MaxDuty, 0, 100, 1, v => fan = fan with { MaxDuty = v }));

        right.Children.Add(FormRow.Heading("Calibration"));
        right.Children.Add(FormRow.Note(fan.Calibration is { } c
            ? $"Starts at {c.StartDuty:0} %, stops at {c.StopDuty:0} %, {c.MinRpm:0} – {c.MaxRpm:0} RPM. Measured {c.When.LocalDateTime:d MMM yyyy}."
            : "Not calibrated."));
        if (fan.Calibration is { } calibration)
        {
            right.Children.Add(FormRow.Number("Measured start %", calibration.StartDuty, 0, 100, 1, v => fan = fan with { Calibration = fan.Calibration! with { StartDuty = v } }));
            right.Children.Add(FormRow.Number("Measured stop %", calibration.StopDuty, 0, 100, 1, v => fan = fan with { Calibration = fan.Calibration! with { StopDuty = v } }));
            var use = new Button { Content = "Use as start and stop", FontSize = 13 };
            use.Click += (_, _) =>
            {
                fan = fan with { StartDuty = fan.Calibration!.StartDuty, StopDuty = fan.Calibration.StopDuty };
                use.Content = "Applied";
            };
            right.Children.Add(use);
        }
        var identify = new Button { Content = "Identify: full speed for 5 s", FontSize = 13 };
        identify.Click += async (_, _) => await session.RunAsync(() => session.Client.OverrideFanAsync(fanId, 100, 5));
        right.Children.Add(identify);

        var columns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 32 };
        columns.Children.Add(left);
        columns.Children.Add(right);
        var dialog = Dialogs.Create(root, fan.DisplayName, new ScrollViewer { Content = columns, MaxHeight = 560, Padding = new(0, 0, 16, 0) }, "Save", "Cancel", 780);
        if (await dialog.OpenAsync() == ContentDialogResult.Primary)
        {
            fan = fan with { AvoidRegions = ParseRegions(regions.Text) };
            await session.EditAsync(x => x.UpsertFanAsync(fan));
        }
    }

    internal static IReadOnlyList<AvoidRegion> ParseRegions(string text)
    {
        var result = new List<AvoidRegion>();
        foreach (var part in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ends = part.Split('-', '–');
            if (ends.Length == 2 && Parse(ends[0], out var a) && Parse(ends[1], out var b))
                result.Add(new(Math.Clamp(Math.Min(a, b), 0, 100), Math.Clamp(Math.Max(a, b), 0, 100)));
        }
        return result;

        static bool Parse(string s, out double value) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}

public static class Dialogs
{
    public static ContentDialog Create(XamlRoot root, string title, UIElement content, string? primary, string close, double width = 560)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = content, CloseButtonText = close, DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Light,
            CloseButtonStyle = (Style)Application.Current.Resources["FocusButton"],
            PrimaryButtonStyle = (Style)Application.Current.Resources["FocusAccentButton"],
        };
        if (primary is not null) dialog.PrimaryButtonText = primary;
        dialog.Resources["ContentDialogMaxWidth"] = width + 80;
        dialog.Resources["ContentDialogMaxHeight"] = 760d;
        Theming.ApplyControlLook(dialog.Resources);
        Look.BlurOnOutsideClick(dialog, () => Look.DialogButton(dialog));
        return dialog;
    }

    private static bool _open;

    /// <summary>WinUI allows one dialog at a time and throws on a second one, so a request while one is open is ignored.</summary>
    public static async Task<ContentDialogResult> OpenAsync(this ContentDialog dialog)
    {
        if (_open) return ContentDialogResult.None;
        _open = true;
        try { return await dialog.ShowAsync(); }
        finally { _open = false; }
    }

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string text, string action) =>
        await Create(root, title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 }, action, "Cancel").OpenAsync()
        == ContentDialogResult.Primary;
}
