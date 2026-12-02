using System.Globalization;
using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Fantec.App.Views;

public static class FileActions
{
    private static T Own<T>(T picker)
    {
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Window));
        return picker;
    }

    public static async Task ExportAsync(Session session)
    {
        var picker = Own(new FileSavePicker { SuggestedFileName = "fantec" });
        picker.FileTypeChoices.Add("Fantec configuration", [".json"]);
        if (await picker.PickSaveFileAsync() is { } file) await session.RunAsync(() => session.Client.ExportFileAsync(file.Path));
    }

    private static async Task<string?> OpenAsync(params string[] extensions)
    {
        var picker = Own(new FileOpenPicker());
        foreach (var e in extensions) picker.FileTypeFilter.Add(e);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public static async Task ImportAsync(Session session)
    {
        if (await OpenAsync(".json") is { } path) await session.EditAsync(c => c.ImportFileAsync(path));
    }

    public static async Task ImportFanControlAsync(Session session, XamlRoot root)
    {
        if (await OpenAsync(".json") is not { } path) return;
        ImportReport? report = null;
        if (!await session.RunAsync(async () => report = await session.Client.ImportFanControlAsync(path)) || report is null) return;
        var text = $"Imported {report.Imported.Count}:\n" + string.Join('\n', report.Imported.DefaultIfEmpty("nothing"));
        if (report.Skipped.Count > 0) text += "\n\nNot imported:\n" + string.Join('\n', report.Skipped);
        await Dialogs.Create(root, "Fan Control import", Scroll(text), null, "Close").OpenAsync();
    }

    public static async Task<string?> OpenBaseImageAsync() => await OpenAsync(".bin", "*");

    public static async Task SaveBytesAsync(string name, byte[] bytes)
    {
        var picker = Own(new FileSavePicker { SuggestedFileName = name });
        picker.FileTypeChoices.Add("Binary", [".bin"]);
        if (await picker.PickSaveFileAsync() is { } file) await File.WriteAllBytesAsync(file.Path, bytes);
    }

    // Lists inside dialogs keep the ScrollViewer: a ScrollView with only a MaxHeight in a dialog ended in a layout cycle.
    public static ScrollViewer Scroll(string text) => new()
    {
        MaxHeight = 440, Padding = new(0, 0, 14, 0), Background = Look.Clear,
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 13, MaxWidth = 520 },
    };
}

public static class EventLog
{
    public static async Task ShowAsync(Session session, XamlRoot root)
    {
        IReadOnlyList<EventEntry> events = [];
        await session.RunAsync(async () => events = await session.Client.GetEventsAsync(200));
        var text = events.Count == 0 ? "Nothing logged yet."
            : string.Join('\n', events.OrderByDescending(e => e.When).Select(e => $"{e.When.LocalDateTime:d MMM HH:mm:ss}  {e.Level}  {e.Message}"));
        await Dialogs.Create(root, "Event log", FileActions.Scroll(text), null, "Close").OpenAsync();
    }
}

/// <summary>Plans which curves could be stored in the BIOS. Never writes firmware.</summary>
public static class BiosPanel
{
    public static async Task ShowAsync(Session session, XamlRoot root)
    {
        IReadOnlyList<BiosTarget> targets = [];
        if (!await session.RunAsync(async () => targets = await session.Client.GetBiosTargetsAsync()) || targets.Count == 0) return;
        var detected = targets.FirstOrDefault(IsThisPc);
        var target = detected ?? targets[0];
        string? baseImage = null;
        BiosPlan? plan = null;

        var stack = new StackPanel { Spacing = 8, Width = 620 };
        var rows = new StackPanel { Spacing = 10 };
        var save = new Button { Content = "Save patched dump", FontSize = 13, IsEnabled = false };

        // The service maps the board's fans to their headers and takes each source from the fan's curve.
        async Task<bool> MakePlanAsync()
        {
            if (!await session.RunAsync(async () => plan = await session.Client.PlanBiosExportAsync(target.Id, null, baseImage)) || plan is null) return false;
            rows.Children.Clear();
            rows.Children.Add(Columns(FormRow.Note("Header"), FormRow.Note("Fantec fan"), FormRow.Note("Source")));
            foreach (var header in target.Headers)
                rows.Children.Add(Row(session, header, plan.Headers.FirstOrDefault(h => h.HeaderId == header.Id)));
            save.IsEnabled = plan.PatchedBase64 is not null;
            return true;
        }

        stack.Children.Add(FormRow.Combo("Board and BIOS", targets.Select(t => ((string?)t.Id, t.DisplayName)).ToList(), target.Id,
            v => { target = targets.First(t => t.Id == v); _ = MakePlanAsync(); }, width: 440));
        stack.Children.Add(FormRow.Note((detected is null ? "This PC has another board or BIOS version. " : "") + "The board stores four points per header, so curves are simplified to four points."));
        stack.Children.Add(new InfoBar
        {
            IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Planning only",
            Message = "This build prepares the data and never writes the BIOS. Use the points below to enter the curve in the BIOS by hand.",
        });
        // Auto: an always-on scroll bar expands under the pointer and grew the dialog.
        stack.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 380, Padding = new(0, 0, 14, 0), Background = Look.Clear, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var load = new Button { Content = "Load variable dump (optional)", FontSize = 13 };
        load.Click += async (_, _) =>
        {
            if (await FileActions.OpenBaseImageAsync() is not { } path) return;
            var previous = baseImage;
            if (!await session.RunAsync(async () => baseImage = System.Convert.ToBase64String(await File.ReadAllBytesAsync(path)))) return;
            // Keep the new dump only once it plans (a wrong size fails), so Save cannot patch the previous dump under the new name.
            if (await MakePlanAsync()) load.Content = Path.GetFileName(path);
            else baseImage = previous;
        };
        save.Click += async (_, _) => { if (plan?.PatchedBase64 is { } data) await FileActions.SaveBytesAsync("HwmSetupData-patched", System.Convert.FromBase64String(data)); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(load);
        buttons.Children.Add(save);
        stack.Children.Add(buttons);
        await MakePlanAsync();
        await Dialogs.Create(root, "BIOS curve export", stack, null, "Close", 680).OpenAsync();
    }

    private static Grid Columns(FrameworkElement header, FrameworkElement fan, FrameworkElement source)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new(150) });
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = new(100) });
        Grid.SetColumn(fan, 1);
        Grid.SetColumn(source, 2);
        grid.Children.Add(header);
        grid.Children.Add(fan);
        grid.Children.Add(source);
        return grid;
    }

    private static StackPanel Row(Session session, BiosHeader header, BiosHeaderPlan? plan)
    {
        var body = (Style)Application.Current.Resources["BodyText"];
        var fan = plan is null ? "Leave unchanged" : session.Fan(plan.FanId)?.DisplayName ?? plan.FanId ?? "";
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(Columns(new TextBlock { Text = header.Name, Style = body },
            plan is null ? FormRow.Note(fan) : new TextBlock { Text = fan, Style = body }, FormRow.Note(plan?.Source ?? "")));
        if (plan is null) return row;
        var result = new TextBlock { Text = Describe(plan), FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new(158, 0, 0, 0) };
        if (plan.Warnings.Count > 0) ToolTipService.SetToolTip(result, string.Join('\n', plan.Warnings));
        row.Children.Add(result);
        // A left-out mix input changes what the BIOS does, so it is shown, not only in the tooltip.
        // The line sits under the fan's own row, so the warning's "For '<fan>', " is dropped.
        var leftOut = plan.Warnings.Where(w => w.Contains(" is left out: ", StringComparison.Ordinal) || w.Contains(" in the BIOS: ", StringComparison.Ordinal))
            .Select(w => w.StartsWith("For '", StringComparison.Ordinal) ? w[(w.IndexOf("', ", StringComparison.Ordinal) + 3)..] : w).ToList();
        if (leftOut.Count > 0)
        {
            var note = FormRow.Note(string.Join('\n', leftOut));
            note.Margin = new(158, 0, 0, 0);
            row.Children.Add(note);
        }
        return row;
    }

    private static bool IsThisPc(BiosTarget target)
    {
        using var bios = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return bios?.GetValue("BaseBoardProduct") is string board && target.Board.EndsWith(board, StringComparison.Ordinal)
            && bios.GetValue("BIOSVersion") as string == target.BiosVersion
            && (target.BoardVersion is null || bios.GetValue("BaseBoardVersion") as string == target.BoardVersion);
    }

    private static string Describe(BiosHeaderPlan plan)
    {
        if (plan.Refusal is not null) return $"Not possible. {plan.Refusal}";
        var points = string.Join("   ", plan.Points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Temperature:0} °C → {p.Value:0} %")));
        return $"{points}\nMost above the curve from the original curve: {plan.MaxError:0.0} %.";
    }
}
