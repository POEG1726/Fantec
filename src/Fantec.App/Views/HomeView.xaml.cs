using System.Collections.ObjectModel;
using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.App.ViewModels;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Fantec.App.Views;

public sealed partial class HomeView : UserControl
{
    private Session _session = null!;
    private readonly ObservableCollection<FanRow> _mainFans = [];
    private readonly ObservableCollection<FanRow> _hiddenFans = [];
    private readonly ObservableCollection<CurveRow> _curves = [];
    private readonly Dictionary<string, FanRow> _rows = [];
    private bool _hiddenOpen;
    private int _holdOrder;     // reorders waiting for the service

    // While a card is dragged or a new order is on its way, the sections keep the order they show.
    private bool HoldOrder => _holdOrder > 0 || CardDrag.Active;

    public HomeView()
    {
        InitializeComponent();
        Wheel.Scroll(Scroll);
        MainFans.ItemsSource = _mainFans;
        HiddenFans.ItemsSource = _hiddenFans;
        CurveList.ItemsSource = _curves;
        Motion.Fold(HiddenFans);
        CardDrag.Attach(MainFans, Scroll, (from, to) => Reorder(_mainFans, from, to, r => r.Id, (c, ids) => c.ReorderFansAsync(ids)));
        CardDrag.Attach(HiddenFans, Scroll, (from, to) => Reorder(_hiddenFans, from, to, r => r.Id, (c, ids) => c.ReorderFansAsync(ids)));
        CardDrag.Attach(CurveList, Scroll, (from, to) => Reorder(_curves, from, to, r => r.Id, (c, ids) => c.ReorderCurvesAsync(ids)));
    }

    // The cards show the new order at once. Until the service answers, documents and snapshots leave the order alone,
    // so an older one does not move the card back for a moment.
    private async void Reorder<T>(ObservableCollection<T> rows, int from, int to, Func<T, string> id, Func<IFantecClient, string[], Task<Document>> reorder)
    {
        if (from < 0 || to < 0 || from >= rows.Count || to >= rows.Count) return;
        MoveRow(rows, from, to);
        var ids = rows.Select(id).ToArray();
        _holdOrder++;
        await _session.EditAsync(c => reorder(c, ids));
        _holdOrder--;
        LoadDocument();       // curves are only put in order here
    }

    private void OnExpandLoaded(object sender, RoutedEventArgs e) => Motion.ExpandLoaded(sender, e);
    private void OnInputFocus(object sender, RoutedEventArgs e) => Look.HideClearButton(sender, e);
    private void OnMenuOpened(object sender, object e) => Look.FadeMenu(sender, e);

    /// <summary>Asks the window to open the sensor panel. The string is the curve that needs a source, or null to browse.</summary>
    public event Action<string?>? SensorsRequested;

    public void Attach(Session session)
    {
        _session = session;
        session.DocumentChanged += LoadDocument;
        session.SnapshotChanged += UpdateLive;
    }

    private void LoadDocument()
    {
        var document = _session.Document;
        var choices = new List<Choice> { new(null, "No curve") };
        choices.AddRange(document.Curves.Select(c => new Choice(c.Id, c.Name)));
        foreach (var fan in document.Fans)
        {
            if (!_rows.TryGetValue(fan.Id, out var row)) _rows[fan.Id] = row = new FanRow(fan.Id, _session);
            row.Load(fan, choices);
        }

        if (!HoldOrder) Sync(_curves, document.Curves.Select(c => c.Id), r => r.Id, id => new CurveRow(id));
        foreach (var row in _curves)
            if (_session.Curve(row.Id) is { } curve) row.Load(_session, curve);     // a curve deleted during a hold keeps its card until the hold ends
        CurveCount.Text = _curves.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        NoCurves.Visibility = _curves.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLive();
    }

    private void UpdateLive()
    {
        var snapshot = _session.Snapshot;
        var readings = snapshot.Fans.ToDictionary(f => f.Id);
        var ordered = _session.Document.Fans.OrderBy(f => f.Order).ToList();
        bool Hidden(Fan f) => readings.TryGetValue(f.Id, out var r)
            ? r.InHiddenGroup : f.Hidden || (_session.Document.Settings.HideUnpaired && f.SpeedSensorId is null);
        if (!HoldOrder)
        {
            Sync(_mainFans, ordered.Where(f => !Hidden(f)).Select(f => f.Id), r => r.Id, id => _rows[id]);
            Sync(_hiddenFans, ordered.Where(Hidden).Select(f => f.Id), r => r.Id, id => _rows[id]);
        }
        foreach (var row in _mainFans.Concat(_hiddenFans)) row.Update(readings.GetValueOrDefault(row.Id));
        NoFans.Text = _hiddenFans.Count == 0
            ? "No controllable fans found. Motherboard and CPU access needs the PawnIO driver from pawnio.eu. Install it and restart the PC."
            : "No paired fans yet. Use Pair in the title bar to match fans with their speed sensors, or open the hidden group below.";
        NoFans.Visibility = _mainFans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenGroup.Visibility = _hiddenFans.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        HiddenLabel.Text = $"Hidden fans  {_hiddenFans.Count}";
        FanCount.Text = _mainFans.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

        var curveReadings = snapshot.Curves.ToDictionary(c => c.Id);
        foreach (var row in _curves)
            if (_session.Curve(row.Id) is { } curve) row.Update(_session, curve, curveReadings.GetValueOrDefault(row.Id));
    }

    /// <summary>Makes the collection match the wanted ids in order without recreating unchanged rows.</summary>
    private static void Sync<T>(ObservableCollection<T> rows, IEnumerable<string> wanted, Func<T, string> key, Func<string, T> create)
    {
        var index = 0;
        foreach (var id in wanted)
        {
            var found = -1;
            for (var i = index; i < rows.Count; i++) if (key(rows[i]) == id) { found = i; break; }
            if (found < 0) rows.Insert(index, create(id));
            else if (found != index) MoveRow(rows, found, index);
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }

    // After a Move the list redrew every card's toggle; out and back in touches only the moved card.
    private static void MoveRow<T>(ObservableCollection<T> rows, int from, int to)
    {
        var row = rows[from];
        rows.RemoveAt(from);
        rows.Insert(to, row);
    }

    private async void OnNewCurve(object sender, RoutedEventArgs e)
    {
        var kind = (string)((MenuFlyoutItem)sender).Tag;
        var id = Guid.NewGuid().ToString("N");
        var source = _session.Document.Settings.PinnedSensors.FirstOrDefault()
            ?? _session.Snapshot.Sensors.FirstOrDefault(s => s.Kind == SensorKind.Temperature)?.Id;
        var name = CurveDialog.UniqueName(_session, char.ToUpperInvariant(kind[0]) + kind[1..]);
        Curve curve = kind switch
        {
            "linear" => new LinearCurve { Id = id, Name = name, SourceId = source },
            "mix" => new MixCurve { Id = id, Name = name },
            "trigger" => new TriggerCurve { Id = id, Name = name, SourceId = source },
            "flat" => new FlatCurve { Id = id, Name = name },
            "sync" => new SyncCurve { Id = id, Name = name },
            "auto" => new AutoCurve { Id = id, Name = name, SourceId = source },
            _ => new GraphCurve { Id = id, Name = name, SourceId = source, Points = [new(30, 25), new(50, 35), new(65, 55), new(80, 100)] },
        };
        if (await _session.EditAsync(c => c.UpsertCurveAsync(curve))) await OpenCurveAsync(id);
    }

    private Task OpenCurveAsync(string id) => CurveDialog.ShowAsync(_session, id, XamlRoot, curve => SensorsRequested?.Invoke(curve));

    private static CurveRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as CurveRow;

    // Taps on the card's buttons and combo box do their own thing; anywhere else opens the dialog.
    private async void OnCurveCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (CardDrag.JustDropped(sender)) return;
        var node = e.OriginalSource as DependencyObject;
        for (; node is not null && !ReferenceEquals(node, sender); node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase or ComboBox or ComboBoxItem) return;
        // A tap in a dropdown list comes from a popup whose tree never reaches the card: that is not a tap on the card.
        if (node is not null && RowOf(sender) is { } row) await OpenCurveAsync(row.Id);
    }

    private async void OnEditCurve(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await OpenCurveAsync(row.Id);
    }

    private void OnCurveSource(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) SensorsRequested?.Invoke(row.Id);
    }

    private async void OnMixFunctionChosen(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: CurveRow row, SelectedIndex: >= 0 and var index, IsDropDownOpen: var open } combo
            || !(open || combo.FocusState == FocusState.Keyboard || combo.FocusState == FocusState.Pointer)
            || _session.Curve(row.Id) is not MixCurve mix || mix.Function == CurveRow.Functions[index]) return;
        await _session.EditAsync(c => c.UpsertCurveAsync(mix with { Function = CurveRow.Functions[index] }));
    }

    private void OnCurveMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        var row = RowOf(menu.Target);
        foreach (var item in menu.Items.OfType<MenuFlyoutItem>()) item.Tag = row;
    }

    private static CurveRow? MenuCurve(object sender) => (sender as FrameworkElement)?.Tag as CurveRow;

    private async void OnEditCurveItem(object sender, RoutedEventArgs e)
    {
        if (MenuCurve(sender) is { } row) await OpenCurveAsync(row.Id);
    }

    private async void OnDuplicateCurve(object sender, RoutedEventArgs e)
    {
        if (MenuCurve(sender) is not { } row || _session.Curve(row.Id) is not { } curve) return;
        var copy = curve with { Id = Guid.NewGuid().ToString("N"), Name = CurveDialog.UniqueName(_session, curve.Name + " copy") };
        await _session.EditAsync(c => c.UpsertCurveAsync(copy));
    }

    private async void OnDeleteCurve(object sender, RoutedEventArgs e)
    {
        if (MenuCurve(sender) is { } row) await _session.EditAsync(c => c.DeleteCurveAsync(row.Id));   // undo brings it back
    }


    private void OnCurveChosen(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: FanRow row, SelectedItem: Choice choice, IsDropDownOpen: var open } combo
            && (open || combo.FocusState == FocusState.Keyboard || combo.FocusState == FocusState.Pointer))
            row.Choice = choice;
    }

    private void OnComboLoaded(object sender, RoutedEventArgs e) => Look.HidePill(sender, e);

    private void OnManualReleased(object sender, PointerRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FanRow row) return;
        row.Dragging = false;
        row.CommitManual();
    }

    // The slider handles PointerPressed itself, so listen for handled events too. While held, reloads leave the thumb alone.
    private static readonly PointerEventHandler ManualPressed = (sender, _) => { if ((sender as FrameworkElement)?.DataContext is FanRow row) row.Dragging = true; };
    private void OnManualLoaded(object sender, RoutedEventArgs e) => ((UIElement)sender).AddHandler(PointerPressedEvent, ManualPressed, true);
    private void OnManualUnloaded(object sender, RoutedEventArgs e) => ((UIElement)sender).RemoveHandler(PointerPressedEvent, ManualPressed);
    private void OnManualKeyUp(object sender, KeyRoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as FanRow)?.CommitManual();

    // Menu items are not in the card's tree, so the opening menu hands each item its fan through Tag.
    private void OnFanMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        var row = (menu.Target as FrameworkElement)?.DataContext as FanRow;
        foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
        {
            item.Tag = row;
            if (item.Text is "Hide" or "Show") item.Text = _session.Fan(row?.Id)?.Hidden == true ? "Show" : "Hide";
            if (item.Text is "Manual control" or "Back to curve")
                item.Text = _session.Fan(row?.Id)?.ManualDuty is null ? "Manual control" : "Back to curve";
        }
    }

    // Manual starts at the speed the fan runs now; turning it off goes back to the chosen curve.
    private async void OnManualFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is not { } row || _session.Fan(row.Id) is not { } fan) return;
        var next = fan.ManualDuty is null
            ? fan with { ManualDuty = row.DutyValue > 0 ? Math.Round(row.DutyValue) : 50, Enabled = true }
            : fan with { ManualDuty = null };
        await _session.EditAsync(c => c.UpsertFanAsync(next));
    }

    private static FanRow? MenuFan(object sender) => (sender as FrameworkElement)?.Tag as FanRow;

    private async void OnFanDetails(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is { } row) await FanDialog.ShowAsync(_session, row.Id, XamlRoot);
    }

    private async void OnRenameFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is not { } row || _session.Fan(row.Id) is not { } fan) return;
        var box = new TextBox { Text = fan.DisplayName, Width = 320, MaxLength = 40 };
        var dialog = Dialogs.Create(XamlRoot, "Rename fan", box, "Rename", "Cancel");
        var entered = false;
        // Enter confirms. The dialog closes on the key's release, so neither half of the key press reaches the card's
        // menu button, which gets focus back when the dialog closes.
        box.PreviewKeyDown += (_, k) => { if (k.Key == Windows.System.VirtualKey.Enter) { entered = true; k.Handled = true; } };
        box.PreviewKeyUp += (_, k) => { if (entered && k.Key == Windows.System.VirtualKey.Enter) { k.Handled = true; dialog.Hide(); } };
        box.Loaded += (_, _) => box.SelectAll();
        if ((await dialog.OpenAsync() == ContentDialogResult.Primary || entered) && box.Text.Trim().Length > 0
            && _session.Fan(row.Id) is { } current && box.Text.Trim() != current.DisplayName)   // an unchanged name adds no undo step
            await _session.EditAsync(c => c.UpsertFanAsync(current with { Name = box.Text.Trim() }));
    }

    private async void OnHideFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is { } row && _session.Fan(row.Id) is { } fan) await _session.EditAsync(c => c.UpsertFanAsync(fan with { Hidden = !fan.Hidden }));
    }

    private async void OnIdentifyFan(object sender, RoutedEventArgs e)
    {
        if (MenuFan(sender) is { } row) await _session.RunAsync(() => _session.Client.OverrideFanAsync(row.Id, 100, 5));
    }

    private void OnToggleFanDetails(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FanRow row) row.Expanded = !row.Expanded;
    }

    private void OnToggleHidden(object sender, RoutedEventArgs e)
    {
        _hiddenOpen = !_hiddenOpen;
        Motion.Unfold(HiddenFans, _hiddenOpen);
        HiddenChevron.Glyph = _hiddenOpen ? "" : "";
    }
}
