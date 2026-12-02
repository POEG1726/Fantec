using System.Diagnostics;
using System.Reflection;
using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Fantec.App.Views;

public sealed partial class SettingsView : UserControl
{
    private readonly Session _session;
    private readonly StackPanel _stack = new() { Spacing = 12, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left, Padding = new(18, 14, 18, 24) };   // same edges as Home
    private Settings? _shown;
    private int _saving;                       // own saves in flight; the service may push them back before the reply

    public SettingsView(Session session)
    {
        _session = session;
        Content = new ScrollViewer { Content = _stack, Background = Look.Clear };
        session.DocumentChanged += () => { if (Visibility == Visibility.Visible) Refresh(); };
    }

    public void Refresh()
    {
        if (_saving > 0 || ReferenceEquals(_shown, _session.Document.Settings)) return;
        _shown = _session.Document.Settings;
        Build(_shown);
    }

    private void Save(Func<Settings, Settings> change)
    {
        var next = change(_session.Document.Settings);
        _saving++;
        _ = _session.EditAsync(async c =>
        {
            try
            {
                var document = await c.UpdateSettingsAsync(next);
                _shown = document.Settings;              // keeps the page from rebuilding under the pointer
                return document;
            }
            finally { _saving--; }
        });
    }

    private StackPanel Section(string title)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["TitleText"], Margin = new(0, 0, 0, 6) });
        _stack.Children.Add(new Border { Style = (Style)Application.Current.Resources["CardStyle"], Padding = new(16, 12, 16, 12), Child = content, MinWidth = 560 });
        return content;
    }

    private void Build(Settings s)
    {
        _stack.Children.Clear();

        var look = Section("Appearance");
        look.Children.Add(FormRow.Combo("Temperature unit", [(TemperatureUnit.Celsius, "Celsius"), (TemperatureUnit.Fahrenheit, "Fahrenheit")], s.TemperatureUnit,
            v => { Save(x => x with { TemperatureUnit = v }); }));
        look.Children.Add(FormRow.Toggle("Animations", s.Animations, v => SaveAndRebuild(x => x with { Animations = v }),
            "Short fades when views, panels and groups appear. Plays whatever the Windows animation setting is."));
        if (s.Animations)
        {
            int[] lengths = [150, 250, 400];
            var speed = lengths.Contains(s.AnimationMilliseconds) ? s.AnimationMilliseconds : 250;
            look.Children.Add(FormRow.Combo("Animation speed", [(150, "Fast"), (250, "Standard"), (400, "Slow")], speed,
                v => Save(x => x with { AnimationMilliseconds = v })));
        }

        var fans = Section("Fans");
        fans.Children.Add(FormRow.Toggle("Hide fans without a speed sensor", s.HideUnpaired, v => Save(x => x with { HideUnpaired = v }),
            "They move to the Hidden group below the fan cards. Off shows them with the others."));
        fans.Children.Add(FormRow.Number("Update interval ms", s.UpdateIntervalMilliseconds, 250, 5000, 250, v => Save(x => x with { UpdateIntervalMilliseconds = (int)v }),
            "How often fans are adjusted and readings refresh. Shorter reacts faster and uses more CPU."));
        fans.Children.Add(FormRow.Number("Pump minimum %", s.PumpMinimumDuty, 0, 100, 5, v => Save(x => x with { PumpMinimumDuty = v })));
        fans.Children.Add(Row("Reset minimum and maximum readings", "Reset", () => _ = _session.RunAsync(() => _session.Client.ResetMinMaxAsync())));

        var critical = Section("Critical temperatures");
        critical.Children.Add(FormRow.Note("Every fan Fantec controls runs at 100 % while a sensor is above its limit, until it is 5 °C below."));
        foreach (var rule in s.CriticalRules)
        {
            var id = rule.SensorId;
            var row = FormRow.Number(_session.SensorName(id) + " °C", rule.Temperature, 40, 120, 1,
                v => Save(x => x with { CriticalRules = [.. x.CriticalRules.Select(r => r.SensorId == id ? r with { Temperature = v } : r)] }));
            critical.Children.Add(WithRemove(row, () => SaveAndRebuild(x => x with { CriticalRules = [.. x.CriticalRules.Where(r => r.SensorId != id)] })));
        }
        critical.Children.Add(AddSensor("Add a sensor", s.CriticalRules.Select(r => r.SensorId),
            id => SaveAndRebuild(x => x with { CriticalRules = [.. x.CriticalRules, new(id, 90, true)] })));

        var rules = Section("Automatic profile switching");
        rules.Children.Add(FormRow.Note("The matching rule with the highest priority loads its profile. Loading a profile yourself pauses the rules."));
        foreach (var rule in s.ProfileRules) rules.Children.Add(RuleRow(rule));
        rules.Children.Add(Row("", "Add rule", () => SaveAndRebuild(x => x with
        {
            ProfileRules = [.. x.ProfileRules, new ProfileRule { Id = Guid.NewGuid().ToString("N"), SlotIndex = 0, ProcessName = "game.exe" }],
        })));

        var start = Section("Startup");
        start.Children.Add(FormRow.Note("When this is off, the BIOS controls the fans after a restart until you open Fantec."));
        start.Children.Add(FormRow.Toggle("Start with Windows", s.StartWithWindows, v => SaveAndRebuild(x => x with { StartWithWindows = v })));
        if (s.StartWithWindows)
            start.Children.Add(FormRow.Toggle("Open the window at sign-in", !s.StartMinimized, v => Save(x => x with { StartMinimized = !v })));
        start.Children.Add(FormRow.Number("Startup delay s", s.StartupDelaySeconds, 0, 300, 1, v => Save(x => x with { StartupDelaySeconds = (int)v })));
        start.Children.Add(FormRow.Toggle("Restore unsaved changes after a restart", s.RestoreDraftOnStart, v => Save(x => x with { RestoreDraftOnStart = v })));

        var sensors = Section("Sensor sources");
        sensors.Children.Add(SourceToggles.Build(_session));
        sensors.Children.Add(FormRow.Toggle("Exclude USB storage", s.ExcludeUsbStorage, v => Save(x => x with { ExcludeUsbStorage = v })));
        sensors.Children.Add(FormRow.Number("Storage interval s", s.StorageIntervalSeconds, 1, 600, 1, v => Save(x => x with { StorageIntervalSeconds = (int)v })));
        sensors.Children.Add(Row("Detect sensors again", "Refresh", () => _ = _session.RunAsync(() => _session.Client.RefreshSensorsAsync())));

        var tray = Section("Tray icons");
        tray.Children.Add(FormRow.Note("Each entry shows one live value in the notification area."));
        foreach (var icon in s.TrayIcons)
        {
            var id = icon.Id;
            var name = _session.Fan(icon.TargetId)?.DisplayName ?? _session.SensorName(icon.TargetId);
            var row = FormRow.Combo(name, TrayColors, icon.Color, v => Save(x => x with { TrayIcons = [.. x.TrayIcons.Select(t => t.Id == id ? t with { Color = v } : t)] }));
            tray.Children.Add(WithRemove(row, () => SaveAndRebuild(x => x with { TrayIcons = [.. x.TrayIcons.Where(t => t.Id != id)] })));
        }
        tray.Children.Add(AddSensor("Add a value", [],
            id => SaveAndRebuild(x => x with { TrayIcons = [.. x.TrayIcons, new(Guid.NewGuid().ToString("N"), id, "#FFFFFF")] }), includeFans: true));

        var agents = Section("Agent access");
        agents.Children.Add(Row("MCP client command: fantec mcp", "Copy", () =>
        {
            var package = new DataPackage();
            package.SetText($"\"{Path.Combine(AppContext.BaseDirectory, "fantec.exe")}\" mcp");
            Clipboard.SetContent(package);
        }));
        agents.Children.Add(FormRow.Note("The command line tool is fantec.exe in the program folder. Run fantec --help."));

        var diagnostics = Section("Diagnostics");
        diagnostics.Children.Add(FormRow.Toggle("Verbose log", s.VerboseLog, v => Save(x => x with { VerboseLog = v }),
            "Records slow responses and how fans follow your changes, for bug reports. Up to 2 MB."));
        diagnostics.Children.Add(Row("Log folder", "Open", () =>
        {
            Directory.CreateDirectory(_session.LogFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_session.LogFolder}\"") { UseShellExecute = true });
        }));

        var tools = Section("Tools");
        tools.Children.Add(Row("Pause control, the BIOS takes over until resumed", _session.Snapshot.Paused ? "Resume" : "Pause", async () =>
        {
            if (await _session.RunAsync(() => _session.Client.SetPausedAsync(!_session.Snapshot.Paused))) Build(_session.Document.Settings);
        }));
        var boost = _session.Snapshot.BoostSecondsRemaining is > 0;
        tools.Children.Add(Row("Boost: all fans at 100 % for 15 minutes", boost ? "End" : "Start", async () =>
        {
            if (await _session.RunAsync(() => _session.Client.BoostAsync(100, boost ? 0 : 900))) Build(_session.Document.Settings);
        }));
        tools.Children.Add(Row("BIOS curve export", "Open", async () => await BiosPanel.ShowAsync(_session, XamlRoot)));
        tools.Children.Add(Row("Event log", "Open", async () => await EventLog.ShowAsync(_session, XamlRoot)));
        tools.Children.Add(Row("Save configuration to a file", "Export", async () => await FileActions.ExportAsync(_session)));
        tools.Children.Add(Row("Load configuration from a file", "Import", async () => await FileActions.ImportAsync(_session)));
        tools.Children.Add(Row("Import a Fan Control configuration", "Import", async () => await FileActions.ImportFanControlAsync(_session, XamlRoot)));

        var keys = Section("Keyboard");
        foreach (var (key, what) in new[] { ("Ctrl+Z / Ctrl+Y", "Undo / redo"), ("Ctrl+S", "Save to the active profile"), ("Ctrl+F", "Search sensors"), ("F5", "Refresh sensors"), ("Ctrl+1 … Ctrl+9", "Load profile slot") })
            keys.Children.Add(FormRow.Labeled(what, FormRow.Note(key)));

        var about = Section("About");
        about.Children.Add(FormRow.Note($"Fantec {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)}. An open source alternative to Fan Control for Windows."));
        var build = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildId")?.Value;
        var buildText = new TextBlock
        {
            Text = "Build " + (string.IsNullOrWhiteSpace(build) ? "unknown" : build.Trim()),
            Style = (Style)Application.Current.Resources["SubText"], IsTextSelectionEnabled = true,
        };
        about.Children.Add(buildText);
        about.Children.Add(FormRow.Note("Fantec is not affiliated with Fan Control or any hardware vendor. Sensor access uses LibreHardwareMonitor (MPL-2.0) and the separately installed PawnIO driver."));
        if (_session.Snapshot.Simulated) about.Children.Add(FormRow.Note("This session runs on the simulator. No hardware is read or written."));
    }

    internal static readonly (string, string)[] TrayColors =
        [("#FFFFFF", "White"), ("#000000", "Black"), ("#4FCFC4", "Teal"), ("#6FB1FF", "Blue"), ("#FF9B54", "Orange"), ("#FF6B7F", "Red"), ("#9BE15D", "Green")];

    private void SaveAndRebuild(Func<Settings, Settings> change) => _ = _session.EditAsync(c => c.UpdateSettingsAsync(change(_session.Document.Settings)));

    private static Grid Row(string label, string action, Action run)
    {
        var button = new Button { Content = action, Style = (Style)Application.Current.Resources["SmallButton"], MinWidth = 80 };
        button.Click += (_, _) => run();
        var row = FormRow.Labeled(label, button);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"{action} {label}".Trim());
        return row;
    }

    private static Grid WithRemove(FrameworkElement row, Action remove)
    {
        var button = new Button { Content = "Remove", Style = (Style)Application.Current.Resources["SmallButton"] };
        button.Click += (_, _) => remove();
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(button, 1);
        grid.Children.Add(row);
        grid.Children.Add(button);
        return grid;
    }

    private Grid AddSensor(string label, IEnumerable<string> used, Action<string> add, bool includeFans = false)
    {
        var taken = used.ToHashSet();
        var items = _session.Snapshot.Sensors.Where(x => x.Kind == SensorKind.Temperature && !taken.Contains(x.Id))
            .Select(x => ((string?)x.Id, _session.SensorName(x.Id))).ToList();
        if (includeFans) items.AddRange(_session.Document.Fans.Select(f => ((string?)f.Id, f.DisplayName)));
        items.Insert(0, (null, "Choose"));
        return FormRow.Combo(label, items, null, v => { if (v is not null) add(v); }, width: 180);
    }

    private FrameworkElement RuleRow(ProfileRule rule)
    {
        void Change(Func<ProfileRule, ProfileRule> f) => Save(x => x with { ProfileRules = [.. x.ProfileRules.Select(r => r.Id == rule.Id ? f(r) : r)] });
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(FormRow.Toggle("Enabled", rule.Enabled, v => Change(r => r with { Enabled = v })));
        panel.Children.Add(FormRow.Combo("Profile", _session.Document.Slots.Select(x => (x.Index, x.Name)).ToList(), rule.SlotIndex, v => Change(r => r with { SlotIndex = v })));
        panel.Children.Add(FormRow.Text("While this program runs", rule.ProcessName ?? "", v => Change(r => r with { ProcessName = v.Trim().Length == 0 ? null : v.Trim() })));
        panel.Children.Add(FormRow.Text("From (hh:mm, optional)", rule.From?.ToString("HH:mm") ?? "", v => Change(r => r with { From = TimeOnly.TryParse(v, out var t) ? t : null }), 100));
        panel.Children.Add(FormRow.Text("To (hh:mm, optional)", rule.To?.ToString("HH:mm") ?? "", v => Change(r => r with { To = TimeOnly.TryParse(v, out var t) ? t : null }), 100));
        panel.Children.Add(FormRow.Number("Priority", rule.Priority, 0, 100, 1, v => Change(r => r with { Priority = (int)v })));
        panel.Children.Add(Row("", "Remove rule", () => SaveAndRebuild(x => x with { ProfileRules = [.. x.ProfileRules.Where(r => r.Id != rule.Id)] })));
        return new Border { Style = (Style)Application.Current.Resources["CardStyle"], Padding = new(12, 8, 12, 8), Margin = new(0, 4, 0, 4), Child = panel };
    }
}
