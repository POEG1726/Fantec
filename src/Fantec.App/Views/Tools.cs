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
        var target = detected ?? targets[0];      // every target has the same headers, so a change keeps the assignments
        var assignments = new Dictionary<string, (string? Fan, string Source)>();
        string? baseImage = null;
        BiosPlan? plan = null;

        var stack = new StackPanel { Spacing = 8, Width = 620 };
        stack.Children.Add(FormRow.Combo("Board and BIOS", targets.Select(t => ((string?)t.Id, t.DisplayName)).ToList(), target.Id, v => target = targets.First(t => t.Id == v), width: 440));
        stack.Children.Add(FormRow.Note((detected is null ? "This PC has another board or BIOS version. " : "") + "The board stores four points per header, so curves are simplified to four points."));
        stack.Children.Add(new InfoBar
        {
            IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Planning only",
            Message = "This build prepares the data and never writes the BIOS. Use the points below to enter the curve in the BIOS by hand.",
        });

        var rows = new StackPanel { Spacing = 4 };
        var fans = new List<(string? Value, string Name)> { (null, "Leave unchanged") };
        fans.AddRange(session.Document.Fans.Where(f => f.CurveId is not null).Select(f => ((string?)f.Id, f.DisplayName)));
        foreach (var header in target.Headers)
        {
            assignments[header.Id] = (null, header.Sources[0]);
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = new(140) });
            grid.Children.Add(FormRow.Combo(header.Name, fans, null, v => assignments[header.Id] = (v, assignments[header.Id].Source), width: 180));
            var source = new ComboBox { ItemsSource = header.Sources.ToList(), SelectedIndex = 0, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Stretch };
            source.Loaded += Look.HidePill;
            source.SelectionChanged += (_, _) => assignments[header.Id] = (assignments[header.Id].Fan, (string)source.SelectedItem);
            Grid.SetColumn(source, 1);
            grid.Children.Add(source);
            rows.Children.Add(grid);
        }
        stack.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 300, Padding = new(0, 0, 14, 0), Background = Look.Clear });

        var output = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var load = new Button { Content = "Load variable dump (optional)", FontSize = 13 };
        load.Click += async (_, _) =>
        {
            if (await FileActions.OpenBaseImageAsync() is not { } path) return;
            await session.RunAsync(async () => { baseImage = System.Convert.ToBase64String(await File.ReadAllBytesAsync(path)); load.Content = Path.GetFileName(path); });
        };
        var save = new Button { Content = "Save patched dump", FontSize = 13, IsEnabled = false };
        save.Click += async (_, _) => { if (plan?.PatchedBase64 is { } data) await FileActions.SaveBytesAsync("HwmSetupData-patched", System.Convert.FromBase64String(data)); };
        var make = new Button { Content = "Make plan", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        make.Click += async (_, _) =>
        {
            var list = assignments.Where(a => a.Value.Fan is not null).Select(a => new BiosAssignment(a.Key, a.Value.Fan!, a.Value.Source)).ToList();
            if (list.Count == 0) { output.Text = "Choose a fan for at least one header."; return; }
            if (!await session.RunAsync(async () => plan = await session.Client.PlanBiosExportAsync(target.Id, list, baseImage)) || plan is null) return;
            output.Text = string.Join("\n\n", plan.Headers.Select(h => Describe(target, h)));
            save.IsEnabled = plan.PatchedBase64 is not null;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(make);
        buttons.Children.Add(load);
        buttons.Children.Add(save);
        stack.Children.Add(buttons);
        // Auto: an always-on scroll bar is taller than the empty output when it expands under the pointer, and grew the dialog.
        stack.Children.Add(new ScrollViewer { Content = output, MaxHeight = 160, Background = Look.Clear, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        await Dialogs.Create(root, "BIOS curve export", stack, null, "Close", 680).OpenAsync();
    }

    private static bool IsThisPc(BiosTarget target)
    {
        using var bios = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return bios?.GetValue("BaseBoardProduct") is string board && target.Board.EndsWith(board, StringComparison.Ordinal)
            && bios.GetValue("BIOSVersion") as string == target.BiosVersion
            && (target.BoardVersion is null || bios.GetValue("BaseBoardVersion") as string == target.BoardVersion);
    }

    private static string Describe(BiosTarget target, BiosHeaderPlan plan)
    {
        var name = target.Headers.FirstOrDefault(h => h.Id == plan.HeaderId)?.Name ?? plan.HeaderId;
        if (plan.Refusal is not null) return $"{name}: not possible. {plan.Refusal}";
        var points = string.Join("   ", plan.Points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Temperature:0} °C → {p.Value:0} %")));
        var text = $"{name}: {points}\nMost above the curve from the original curve: {plan.MaxError:0.0} %.";
        return plan.Warnings.Count == 0 ? text : text + "\n" + string.Join('\n', plan.Warnings);
    }
}
