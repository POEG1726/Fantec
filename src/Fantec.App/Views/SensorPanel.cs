using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.App.ViewModels;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Fantec.App.Views;

/// <summary>Browse sensors and create custom sensors (the Sensors page), or choose the source of a curve (the centred overlay).</summary>
public sealed partial class SensorPanel : UserControl
{
    private enum Mode { Browse, Pick, Edit }
    private enum Kind { Max, Min, Average, Sum, Subtract, Offset, TimeAverage, File }
    private static readonly string[] GroupOrder = ["Custom", "CPU", "GPU", "Motherboard", "Memory", "Storage", "Liquid cooling"];

    private readonly Session _session;
    private readonly TextBlock _title = new() { Style = (Style)Application.Current.Resources["TitleText"] };
    private readonly TextBox _search = new() { PlaceholderText = "Search sensors", FontSize = 13 };
    private readonly Button _new = new() { Content = "New custom sensor", Style = (Style)Application.Current.Resources["SmallAccentButton"] };
    private readonly StackPanel _form = new() { Spacing = 6 };
    private readonly StackPanel _list = new() { Spacing = 0 };
    private readonly List<Row> _rows = [];

    private Mode _mode;
    private string? _curveId;
    private string _signature = "";

    private string? _editId;
    private string _name = "";
    private Kind _kind;
    private double _number = 5;
    private bool _flag;
    private string _path = "";
    private List<string> _sources = [];
    private TextBlock? _sourcesText;

    public event Action? CloseRequested;

    public SensorPanel(Session session, bool page = false)
    {
        _session = session;
        var header = new Grid();
        header.Children.Add(_title);
        if (!page)
        {
            var close = new Button { Content = "Close", Style = (Style)Application.Current.Resources["SmallButton"], HorizontalAlignment = HorizontalAlignment.Right };
            close.Click += (_, _) => CloseRequested?.Invoke();
            header.Children.Add(close);
        }

        var tools = new Grid { ColumnSpacing = 8 };
        tools.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_new, 1);
        tools.Children.Add(_search);
        tools.Children.Add(_new);

        var top = new StackPanel { Spacing = 10, Padding = new(16, 14, 16, 12) };
        top.Children.Add(header);
        top.Children.Add(_form);
        top.Children.Add(tools);
        top.Children.Add(Columns());

        if (page)
        {
            // The page scrolls as a whole: the window's page host holds the scroll viewer.
            var stack = new StackPanel();
            stack.Children.Add(top);
            stack.Children.Add(new Border { Child = _list, Padding = new(16, 0, 16, 16) });
            Content = stack;
        }
        else
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            var scroll = new ScrollViewer { Content = _list, Padding = new(16, 0, 16, 16), Background = Look.Clear };
            Grid.SetRow(scroll, 1);
            grid.Children.Add(top);
            grid.Children.Add(scroll);
            Content = grid;
        }

        _search.TextChanged += (_, _) => Build(false);
        _new.Click += (_, _) => StartEdit(null);
        session.DocumentChanged += () => Build(false);
        session.SnapshotChanged += () => Build(false);
        if (page) Browse();
    }

    public void Browse() => Enter(Mode.Browse, null);
    /// <summary>The page was shown again: keeps its mode and search, and catches up on what changed while hidden.</summary>
    public void Refresh() => Build(false);
    public void FocusSearch() => _search.Focus(FocusState.Programmatic);
    public void PickFor(string curveId) => Enter(Mode.Pick, curveId);

    private void Enter(Mode mode, string? curveId)
    {
        _mode = mode;
        _curveId = curveId;
        _search.Text = "";
        _form.Children.Clear();
        _title.Text = mode switch
        {
            Mode.Pick => "Temperature source for " + (_session.Curve(curveId)?.Name ?? "curve"),
            Mode.Edit => _editId is null ? "New custom sensor" : "Edit custom sensor",
            _ => "All sensors",
        };
        _new.Visibility = mode == Mode.Browse ? Visibility.Visible : Visibility.Collapsed;
        if (mode == Mode.Edit) BuildForm();
        Build(false);
        _search.Focus(FocusState.Programmatic);
    }

    private bool IsCustom(string id) => _session.Document.CustomSensors.Any(c => c.Id == id);

    private bool Active(string id) => _mode switch
    {
        Mode.Edit => _sources.Contains(id),
        Mode.Pick => CurveShape.SourceOf(_session.Curve(_curveId)) == id,
        _ => false,
    };

    private string ActionName(bool active) => _mode switch
    {
        Mode.Edit => active ? "Added" : "Add",
        Mode.Pick => active ? "In use" : "Use",
        _ => "",
    };

    // Rows are rebuilt only when the listed sensors change; values, actions and the mode's buttons are updated in place,
    // so opening the picker shows rows built earlier at once. The first build happens even while hidden, as a warm-up.
    private void Build(bool force)
    {
        if (Visibility != Visibility.Visible && _rows.Count > 0) return;
        var needle = _search.Text.Trim();
        var sensors = _session.Snapshot.Sensors
            .Where(s => s.Kind == SensorKind.Temperature && (_mode != Mode.Edit || s.Id != _editId))
            .Where(s => needle.Length == 0 || (_session.SensorName(s.Id) + " " + s.Group).Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var signature = string.Join('|', sensors.Select(s => s.Id + "=" + _session.SensorName(s.Id)));
        if (!force && signature == _signature) { UpdateRows(sensors); return; }
        _signature = signature;
        _list.Children.Clear();
        _rows.Clear();
        foreach (var group in sensors.GroupBy(s => s.Group).OrderBy(g => Array.IndexOf(GroupOrder, g.Key) is var i && i < 0 ? 99 : i))
        {
            var heading = FormRow.Note(group.Key);
            heading.Margin = new(0, 12, 0, 4);
            _list.Children.Add(heading);
            foreach (var sensor in group) AddRow(sensor);
        }
        if (sensors.Count == 0) _list.Children.Add(FormRow.Note("No sensor matches."));
    }

    private void AddRow(SensorReading sensor)
    {
        var grid = RowGrid();
        grid.Height = 40;
        grid.Background = Look.Clear;            // the gaps between columns take the wheel too
        var name = new TextBlock { Style = (Style)Application.Current.Resources["BodyText"], Text = _session.SensorName(sensor.Id) };
        var value = new TextBlock { Style = (Style)Application.Current.Resources["StrongText"], HorizontalAlignment = HorizontalAlignment.Right };
        var range = new TextBlock { Style = (Style)Application.Current.Resources["StrongText"], HorizontalAlignment = HorizontalAlignment.Right };
        var action = new Button
        {
            FontSize = 13, Height = 28, Padding = new(0), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        action.Click += (_, _) => _ = ActAsync(sensor.Id);
        var more = new Button { Style = (Style)Application.Current.Resources["QuietButton"], Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new(0), Width = 32, Height = 30 };
        AutomationProperties.SetName(more, "More for " + name.Text);
        more.Flyout = Menu(sensor.Id);
        Grid.SetColumn(value, 1);
        Grid.SetColumn(range, 2);
        Grid.SetColumn(action, 3);
        Grid.SetColumn(more, 4);
        grid.Children.Add(name);
        grid.Children.Add(value);
        grid.Children.Add(range);
        grid.Children.Add(action);
        grid.Children.Add(more);
        _list.Children.Add(grid);
        var row = new Row(sensor.Id, name, value, range, action, more);
        _rows.Add(row);
        Fill(row, sensor);
    }


    private sealed record Row(string Id, TextBlock Name, TextBlock Value, TextBlock Range, Button Action, Button More)
    {
        public bool? Active { get; set; }
    }

    // Name, current value, min / max since reset, action, more.
    private static Grid RowGrid()
    {
        var grid = new Grid { ColumnSpacing = 8 };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new(80), new(120), new(84), new(32) })
            grid.ColumnDefinitions.Add(new() { Width = width });
        return grid;
    }

    private static Grid Columns()
    {
        var grid = RowGrid();
        grid.Margin = new(0, 4, 0, -6);
        foreach (var (text, column) in new[] { ("Current", 1), ("Min / Max", 2) })
        {
            var label = new TextBlock { Text = text, Style = (Style)Application.Current.Resources["SubText"], HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(label, column);
            grid.Children.Add(label);
        }
        return grid;
    }

    private MenuFlyout Menu(string id)
    {
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true, AreOpenCloseAnimationsEnabled = false };
        menu.Opened += Look.FadeMenu;
        var rename = new MenuFlyoutItem { Text = "Rename" };
        rename.Click += async (_, _) => await RenameAsync(id);
        menu.Items.Add(rename);
        if (!IsCustom(id)) return menu;
        var edit = new MenuFlyoutItem { Text = "Edit" };
        edit.Click += (_, _) => StartEdit(_session.Document.CustomSensors.First(c => c.Id == id));
        var delete = new MenuFlyoutItem { Text = "Delete" };
        delete.Click += async (_, _) => await _session.EditAsync(c => c.DeleteCustomSensorAsync(id));
        menu.Items.Add(edit);
        menu.Items.Add(delete);
        return menu;
    }

    private async Task RenameAsync(string id)
    {
        if (_session.Document.CustomSensors.FirstOrDefault(c => c.Id == id) is { } custom) { StartEdit(custom); return; }
        var box = new TextBox { Text = _session.SensorName(id), Width = 320 };
        if (await Dialogs.Create(XamlRoot, "Rename sensor", box, "Rename", "Cancel").OpenAsync() != ContentDialogResult.Primary) return;
        var s = _session.Document.Settings;
        var hidden = s.SensorPreferences.FirstOrDefault(p => p.Id == id)?.Hidden ?? false;
        var preferences = s.SensorPreferences.Where(p => p.Id != id).Append(new(id, box.Text.Trim(), hidden)).ToList();
        await _session.EditAsync(c => c.UpdateSettingsAsync(s with { SensorPreferences = preferences }));
    }

    private void UpdateRows(List<SensorReading> sensors)
    {
        var readings = sensors.ToDictionary(s => s.Id);     // rows are in group order, not snapshot order
        foreach (var row in _rows) if (readings.TryGetValue(row.Id, out var reading)) Fill(row, reading);
        if (_mode == Mode.Edit) UpdateSourcesText();
    }

    private void Fill(Row row, SensorReading s)
    {
        Set(row.Value, _session.Temperature(s.Value));
        Set(row.Range, $"{_session.TemperatureShort(s.Min)} – {_session.Temperature(s.Max)}");
        var browse = _mode == Mode.Browse;
        row.Action.Visibility = browse ? Visibility.Collapsed : Visibility.Visible;
        row.More.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
        var active = !browse && Active(s.Id);
        if (row.Active == active && (string?)row.Action.Content == ActionName(active)) return;
        row.Active = active;
        row.Action.Content = ActionName(active);
        row.Action.Style = (Style)Application.Current.Resources[active ? "AccentButtonStyle" : "DefaultButtonStyle"];
        AutomationProperties.SetName(row.Action, ActionName(active) + " " + row.Name.Text);

        static void Set(TextBlock block, string text) { if (block.Text != text) block.Text = text; }
    }

    private async Task ActAsync(string id)
    {
        switch (_mode)
        {
            case Mode.Pick:
                if (_session.Curve(_curveId) is { } curve && await _session.EditAsync(c => c.UpsertCurveAsync(CurveShape.WithSource(curve, id))))
                    CloseRequested?.Invoke();
                break;
            case Mode.Edit:
                if (_sources.Contains(id)) _sources.Remove(id);
                else if (Single) _sources = [id];
                else _sources.Add(id);
                Build(true);
                UpdateSourcesText();
                break;
        }
    }

    private bool Single => _kind is Kind.Offset or Kind.TimeAverage;

    private void StartEdit(CustomSensor? sensor)
    {
        _editId = sensor?.Id;
        _name = sensor?.Name ?? $"Custom {_session.Document.CustomSensors.Count + 1}";
        (_kind, _number, _flag, _path, _sources) = sensor switch
        {
            MixSensor m => ((Kind)(int)m.Function, 5, m.AllowMissing, "", [.. m.SourceIds]),
            OffsetSensor o => (Kind.Offset, o.Offset, o.OffsetMode == OffsetMode.Proportional, "", o.SourceId is null ? [] : [o.SourceId]),
            TimeAverageSensor t => (Kind.TimeAverage, t.Seconds, false, "", t.SourceId is null ? [] : [t.SourceId]),
            FileSensor f => (Kind.File, 5, false, f.Path, []),
            _ => (Kind.Max, 5d, false, "", new List<string>()),
        };
        Enter(Mode.Edit, null);
    }

    private void BuildForm()
    {
        _form.Children.Clear();
        var box = new StackPanel { Spacing = 4, Padding = new(12), CornerRadius = new(8), Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] };
        box.Children.Add(FormRow.Text("Name", _name, v => _name = v.Trim(), 240));
        (Kind Value, string Name)[] kinds =
        [
            (Kind.Max, "Maximum"), (Kind.Min, "Minimum"), (Kind.Average, "Average"), (Kind.Sum, "Sum"), (Kind.Subtract, "Subtract"),
            (Kind.Offset, "Offset"), (Kind.TimeAverage, "Time average"), (Kind.File, "File"),
        ];
        box.Children.Add(FormRow.Combo("Function", kinds, _kind, v =>
        {
            _kind = v;
            if (Single && _sources.Count > 1) _sources = [_sources[0]];
            if (v == Kind.TimeAverage) _number = Math.Max(1, _number);
            BuildForm();
            Build(true);
        }, width: 160));
        switch (_kind)
        {
            case Kind.Offset:
                box.Children.Add(FormRow.Number(_flag ? "Offset %" : "Offset °C", _number, -100, 100, 1, v => _number = v));
                box.Children.Add(FormRow.Toggle("Proportional", _flag, v => { _flag = v; BuildForm(); }));
                break;
            case Kind.TimeAverage:
                box.Children.Add(FormRow.Number("Seconds", _number, 1, 3600, 1, v => _number = v));
                break;
            case Kind.File:
                box.Children.Add(FormRow.Text("File path", _path, v => _path = v.Trim(), 260, "The first line holds the temperature in °C."));
                break;
            default:
                box.Children.Add(FormRow.Toggle("Allow missing sources", _flag, v => _flag = v));
                break;
        }
        _sourcesText = FormRow.Note("");
        if (_kind != Kind.File) box.Children.Add(_sourcesText);
        UpdateSourcesText();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", Style = (Style)Application.Current.Resources["SmallButton"] };
        cancel.Click += (_, _) => Browse();
        var save = new Button { Content = "Save sensor", Style = (Style)Application.Current.Resources["SmallAccentButton"] };
        save.Click += async (_, _) => await SaveAsync();
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        box.Children.Add(buttons);
        _form.Children.Add(box);
    }

    private void UpdateSourcesText()
    {
        if (_sourcesText is null) return;
        _sourcesText.Text = _sources.Count == 0
            ? "Add sources from the list below."
            : "Sources: " + string.Join(", ", _sources.Select(id => $"{_session.SensorName(id)} ({_session.Temperature(_session.Sensor(id)?.Value)})"));
    }

    private async Task SaveAsync()
    {
        var id = _editId ?? Guid.NewGuid().ToString("N");
        var name = _name.Length > 0 ? _name : "Custom";
        CustomSensor sensor = _kind switch
        {
            Kind.Offset => new OffsetSensor { Id = id, Name = name, SourceId = _sources.FirstOrDefault(), Offset = _number, OffsetMode = _flag ? OffsetMode.Proportional : OffsetMode.Absolute },
            Kind.TimeAverage => new TimeAverageSensor { Id = id, Name = name, SourceId = _sources.FirstOrDefault(), Seconds = _number },
            Kind.File => new FileSensor { Id = id, Name = name, Path = _path },
            _ => new MixSensor { Id = id, Name = name, Function = (MixFunction)(int)_kind, SourceIds = [.. _sources], AllowMissing = _flag },
        };
        if (await _session.EditAsync(c => c.UpsertCustomSensorAsync(sensor))) Browse();
    }
}
