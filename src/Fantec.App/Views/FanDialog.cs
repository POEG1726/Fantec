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
        var left = new StackPanel { Spacing = 12, Width = 340 };
        var right = new StackPanel { Spacing = 12, Width = 340 };

        var general = Section(left, "General");
        general.Children.Add(FormRow.Text("Name", fan.Name, v => fan = fan with { Name = v.Trim() }, placeholder: fan.SystemName));
        general.Children.Add(FormRow.Combo("Role",
            [(FanRole.Case, "Case fan"), (FanRole.CpuCooler, "CPU cooler fan"), (FanRole.Pump, "Water pump"), (FanRole.Gpu, "GPU fan")], fan.Role,
            v => fan = fan with { Role = v }, width: 180));
        var speeds = new List<(string? Value, string Name)> { (null, "Not paired") };
        speeds.AddRange(session.Snapshot.Sensors.Where(s => s.Kind == SensorKind.FanSpeed).Select(s => ((string?)s.Id, session.SensorName(s.Id))));
        general.Children.Add(FormRow.Combo("Speed sensor", speeds, fan.SpeedSensorId, v => fan = fan with { SpeedSensorId = v }, width: 180));
        general.Children.Add(FormRow.Toggle("Hide this fan", fan.Hidden, v => fan = fan with { Hidden = v }, "Moves it to the hidden group. It keeps running."));

        var offset = Section(left, "Offset");
        offset.Children.Add(FormRow.Number("Offset %", fan.Offset, -100, 100, 0.5, v => fan = fan with { Offset = v },
            "Added to the curve or manual value of this fan only. A 50 % curve with −10 runs this fan at 40 %."));
        offset.Children.Add(FormRow.Toggle("Proportional", fan.OffsetMode == OffsetMode.Proportional,
            v => fan = fan with { OffsetMode = v ? OffsetMode.Proportional : OffsetMode.Absolute }, "−10 then means 10 % less than the curve value: 50 % becomes 45 %."));

        var avoid = Section(left, "Avoid regions");
        var regions = new TextBox
        {
            Text = string.Join(", ", fan.AvoidRegions.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.From:0.#}-{r.To:0.#}"))),
            PlaceholderText = "For example 42-48, 70-74", FontSize = 13,
        };
        regions.GotFocus += Look.HideClearButton;
        avoid.Children.Add(regions);
        avoid.Children.Add(new TextBlock
        {
            Text = "Duty ranges that rattle or hum. The fan skips them.", Style = (Style)Application.Current.Resources["SubText"],
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0),
        });

        var response = Section(right, "Response");
        response.Children.Add(FormRow.Number("Step up %/s", fan.StepUp, 0.1, 100, 1, v => fan = fan with { StepUp = v }));
        response.Children.Add(FormRow.Number("Step down %/s", fan.StepDown, 0.1, 100, 1, v => fan = fan with { StepDown = v }));
        response.Children.Add(FormRow.Number("Start %", fan.StartDuty, 0, 100, 1, v => fan = fan with { StartDuty = v }, "Used to get a stopped fan moving."));
        response.Children.Add(FormRow.Number("Stop %", fan.StopDuty, 0, 100, 1, v => fan = fan with { StopDuty = v }, "Below this the fan is stopped."));
        response.Children.Add(FormRow.Number("Minimum %", fan.MinDuty, 0, 100, 1, v => fan = fan with { MinDuty = v }));
        response.Children.Add(FormRow.Number("Maximum %", fan.MaxDuty, 0, 100, 1, v => fan = fan with { MaxDuty = v }));

        var calibrated = Section(right, "Calibration");
        calibrated.Children.Add(FormRow.Note(fan.Calibration is { } c
            ? $"Starts at {c.StartDuty:0} %, stops at {c.StopDuty:0} %, {c.MinRpm:0} – {c.MaxRpm:0} RPM. Measured {c.When.LocalDateTime:d MMM yyyy}."
            : "Not calibrated."));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 8, 0, 0) };
        if (fan.Calibration is { } calibration)
        {
            calibrated.Children.Add(FormRow.Number("Measured start %", calibration.StartDuty, 0, 100, 1, v => fan = fan with { Calibration = fan.Calibration! with { StartDuty = v } }));
            calibrated.Children.Add(FormRow.Number("Measured stop %", calibration.StopDuty, 0, 100, 1, v => fan = fan with { Calibration = fan.Calibration! with { StopDuty = v } }));
            var use = new Button { Content = "Use as start and stop", Style = (Style)Application.Current.Resources["SmallButton"] };
            use.Click += (_, _) =>
            {
                fan = fan with { StartDuty = fan.Calibration!.StartDuty, StopDuty = fan.Calibration.StopDuty };
                use.Content = "Applied";
            };
            actions.Children.Add(use);
        }
        var identify = new Button { Content = "Identify", Style = (Style)Application.Current.Resources["SmallButton"] };
        ToolTipService.SetToolTip(identify, "Full speed for 5 s");
        identify.Click += async (_, _) => await session.RunAsync(() => session.Client.OverrideFanAsync(fanId, 100, 5));
        actions.Children.Add(identify);
        calibrated.Children.Add(actions);

        var columns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        columns.Children.Add(left);
        columns.Children.Add(right);
        if (await Sheet.OpenAsync(root, fan.DisplayName, columns, "Save"))
        {
            fan = fan with { AvoidRegions = ParseRegions(regions.Text) };
            await session.EditAsync(x => x.UpsertFanAsync(fan));
        }
    }

    private static StackPanel Section(Panel column, string title)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["TitleText"], Margin = new(0, 0, 0, 6) });
        column.Children.Add(new Border { Style = (Style)Application.Current.Resources["CardStyle"], Padding = new(16, 12, 16, 12), Child = content });
        return content;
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
        dialog.Opened += (_, _) => Shown?.Invoke();
        return dialog;
    }

    /// <summary>A dialog covers the title bar and takes away its drag area; the window puts it back when this fires.</summary>
    public static event Action? Shown;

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
