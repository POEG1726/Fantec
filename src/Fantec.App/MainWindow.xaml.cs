using Fantec.App.Services;
using Fantec.App.ViewModels;
using Fantec.App.Views;
using Fantec.Client;
using Fantec.Contracts;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace Fantec.App;

public sealed partial class MainWindow : Window
{
    private readonly Session _session;
    private readonly SensorPanel _sensors;         // overlay: picks a curve's temperature source
    private readonly SensorPanel _sensorPage;
    private readonly SettingsView _settings;
    private bool _setupShown, _trayChecked;
    private Button _page = null!;                 // rail button of the page on show
    private string? _slotKey;
    private bool _wasConnected;

    public MainWindow(IFantecClient client)
    {
        InitializeComponent();
        Theming.ApplyControlLook(Root.Resources);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        Theming.Apply(Root, AppWindow);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "fantec.ico"));
        var scale = Scale();
        AppWindow.Resize(new SizeInt32((int)(1320 * scale), (int)(860 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(1180 * scale);
            presenter.PreferredMinimumHeight = (int)(680 * scale);
        }

        _session = new Session(client, DispatcherQueue);
        Home.Attach(_session);
        Home.SensorsRequested += id => { if (id is null) Select(SensorsButton); else ShowPanel(true, id); };
        _sensors = new SensorPanel(_session);
        _sensors.CloseRequested += () => ShowPanel(false);
        PanelHost.Child = _sensors;
        Wheel.Scroll(SensorsHost);
        _sensorPage = new SensorPanel(_session, page: true) { Visibility = Visibility.Collapsed };
        SensorsCard.Child = _sensorPage;
        _settings = new SettingsView(_session);
        SettingsHost.Content = _settings;

        _session.DocumentChanged += OnDocument;
        _session.SnapshotChanged += OnSnapshot;
        _session.ConnectionChanged += () =>
        {
            ConnectionBar.IsOpen = !_session.Connected;
            _wasConnected |= _session.Connected;
            if (_session.Hidden && _wasConnected && !_session.Connected) Application.Current.Exit();   // Quit in the tray stopped the service
        };
        _session.Failed += message => { ErrorBar.Message = message; ErrorBar.IsOpen = true; };
        _session.EventLogged += e =>
        {
            if (e.Level == EventLevel.Info) return;
            EventBar.Severity = e.Level == EventLevel.Error ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
            EventBar.Message = e.Message;
            EventBar.IsOpen = true;
        };
        for (var i = 0; i < 9; i++)
        {
            var index = i;
            var key = new KeyboardAccelerator { Key = VirtualKey.Number1 + i, Modifiers = VirtualKeyModifiers.Control };
            key.Invoked += async (_, e) => { e.Handled = true; await LoadSlotAsync(index); };
            Root.KeyboardAccelerators.Add(key);
        }
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        // The app is used with the mouse: Tab and the arrow keys never move focus, in the window, dialogs and menus alike.
        // Typing in a box and the shortcuts above still work.
        FocusManager.GettingFocus += (_, e) =>
        {
            if (e.InputDevice == FocusInputDeviceKind.Keyboard && e.Direction != FocusNavigationDirection.None) e.TryCancel();
        };
        // Focus can still arrive "by keyboard", e.g. a dialog closed with Enter hands it back to the button that opened it, and
        // that draws a focus ring. The control takes the same focus again as programmatic, which draws none.
        FocusManager.GotFocus += (_, e) =>
        {
            if (e.NewFocusedElement is TextBox box) Look.HideClearButton(box);     // no input box shows the clear button (X)
            if (e.NewFocusedElement is Control focused) focused.UseSystemFocusVisuals = false;   // no control ever draws a focus ring
            if (e.NewFocusedElement is Control { FocusState: FocusState.Keyboard } control and not TextBox)
                DispatcherQueue.TryEnqueue(() => { if (control.FocusState == FocusState.Keyboard) control.Focus(FocusState.Programmatic); });
        };
        foreach (var bar in new[] { DraftBar, ErrorBar, ConnectionBar, EventBar })
        {
            // A closed InfoBar still takes its margin, so it is collapsed while closed.
            bar.Visibility = bar.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (s, _) => ((InfoBar)s).Visibility = ((InfoBar)s).IsOpen ? Visibility.Visible : Visibility.Collapsed);
        }
        // The panel's content fades with it, so it is not emptied before the panel has faded out.
        foreach (var element in new UIElement[] { Home, SensorsHost, SettingsHost, Scrim, PanelHost, DraftBar, ErrorBar, ConnectionBar, EventBar })
            Motion.Fade(element);
        foreach (var element in new UIElement[] { _sensorPage, _settings, _sensors }) Motion.Fade(element, hold: true);
        Look.BlurOnOutsideClick(Root, () => _page);
        Root.Loaded += async (_, _) => await Task.WhenAll(StartServiceAsync(), _session.StartAsync());
        Root.Loaded += (_, _) => Root.XamlRoot.Changed += (_, _) => UpdateTitleBar();   // click regions are in pixels, so redo them after a DPI change
        Dialogs.Shown += () => DispatcherQueue.TryEnqueue(UpdateTitleBar);              // the window can be moved while a dialog is open
        // With the installed service, closing hides the window so the tray reopens it at once. Without a service there is nothing to keep it for.
        AppWindow.Closing += (window, e) =>
        {
            if (!ClientFactory.UsesInstalledService || !_session.Connected) return;
            e.Cancel = true;
            window.Hide();
            _ = _session.SetHiddenAsync(true);
        };
        Closed += async (_, _) => await client.DisposeAsync();
        Select(HomeButton);
    }

    /// <summary>
    /// Started by the tray at sign-in: the window is shown off screen without focus, so its content loads and connects,
    /// and hidden as soon as it has loaded. The tray then opens it at once.
    /// </summary>
    public void StartInBackground()
    {
        _ = _session.SetHiddenAsync(true);
        var place = AppWindow.Position;
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Move(new PointInt32(-32000, -32000));
        Root.Loaded += OnFirstLoad;
        AppWindow.Show(false);

        void OnFirstLoad(object sender, RoutedEventArgs e)
        {
            Root.Loaded -= OnFirstLoad;
            AppWindow.Hide();
            AppWindow.Move(place);
            AppWindow.IsShownInSwitchers = true;
        }
    }

    private async Task StartServiceAsync()
    {
        if (!ClientFactory.UsesInstalledService) return;
        ConnectionBar.Message = await Task.Run(LocalService.TryStart) switch
        {
            ServiceStartResult.NotInstalled => "The Fantec service is not installed. Run the Fantec setup again.",
            ServiceStartResult.Denied => "Windows did not allow Fantec to start its service. Run the Fantec setup again.",
            ServiceStartResult.Failed => "The Fantec service could not start. Restart the PC or run the Fantec setup again.",
            _ => "Waiting for the Fantec service.",
        };
    }

    private double Scale()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return Math.Max(1, Native.GetDpiForWindow(hwnd) / 96.0);
    }

    private void OnDocument()
    {
        var d = _session.Document;
        Motion.Enabled = d.Settings.Animations;
        Motion.Milliseconds = d.Settings.AnimationMilliseconds;
        var rows = new List<SlotRow>();
        if (d.LastUnsavedAt is { } unsaved)
            rows.Add(new SlotRow { Index = SlotRow.LastUnsavedIndex, Name = "Last unsaved", Status = Date(unsaved), HasData = true, Active = false });
        foreach (var s in d.Slots)
        {
            var active = d.ActiveSlot == s.Index;
            var status = !s.HasData ? "Empty" : s.SavedAt is { } at ? Date(at) : "Saved";
            rows.Add(new SlotRow
            {
                Index = s.Index, Name = s.Name + (active && d.HasUnsavedChanges ? " •" : ""), Status = status, HasData = s.HasData, Active = active,
            });
        }
        // Rebuild the profile list only when it changed, so an open profile menu is not rebuilt under the pointer.
        var slotKey = string.Join("|", rows.Select(r => $"{r.Index}/{r.Name}/{r.Status}/{r.HasData}/{r.Active}"));
        if (slotKey != _slotKey) { _slotKey = slotKey; SlotList.ItemsSource = rows; }
        ProfileText.Text = rows.FirstOrDefault(r => r.Active)?.Name ?? "No profile";
        AddSlotButton.Visibility = d.Slots.Count < 10 ? Visibility.Visible : Visibility.Collapsed;
        DraftBar.IsOpen = d.RestoredDraft;
        OnSnapshot();
        if (!_trayChecked && _session.Connected && !_session.Snapshot.Simulated)
        {
            _trayChecked = true;
            var tray = Path.Combine(AppContext.BaseDirectory, "Fantec.Tray.exe");
            if (File.Exists(tray)) System.Diagnostics.Process.Start(tray)?.Dispose();      // it exits by itself when one already runs
        }
        if (!d.Settings.SetupCompleted && !_setupShown && _session.Connected)
        {
            _setupShown = true;
            _ = ShowSetupAsync();
        }
    }

    public void BringToFront()
    {
        if (_session.Hidden)
        {
            AppWindow.Show();
            _ = _session.SetHiddenAsync(false);
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        AppWindow.MoveInZOrderAtTop();
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    private static string Date(DateTimeOffset when) => when.LocalDateTime.ToString(when.LocalDateTime.Date == DateTime.Today ? "'Today' HH:mm" : "d MMM yyyy HH:mm");

    private void OnSnapshot()
    {
        var s = _session.Snapshot;
        var parts = new List<string>();
        if (s.Simulated) parts.Add("Simulation");
        if (s.Paused) parts.Add("Paused, BIOS control");
        if (s.BoostSecondsRemaining is > 0) parts.Add($"Boost {TimeSpan.FromSeconds(s.BoostSecondsRemaining.Value):m\\:ss}");
        if (s.Calibration.Running) parts.Add($"Calibrating {s.Calibration.Percent:0} %");
        if (s.Pairing.Running) parts.Add($"Pairing {s.Pairing.Percent:0} %");
        var status = string.Join("  ·  ", parts);
        if (StatusText.Text != status) StatusText.Text = status;     // once a second; an unchanged title bar stays untouched
        var d = _session.Document;
        var unsaved = d.HasUnsavedChanges ? Visibility.Visible : Visibility.Collapsed;
        if (UnsavedButton.Visibility != unsaved)
        {
            UnsavedButton.Visibility = unsaved;
            TitleBar.UpdateLayout();
            UpdateTitleBar();       // the buttons after it moved
        }
        var target = d.ActiveSlot is { } slot ? d.Slots.FirstOrDefault(s => s.Index == slot)?.Name : null;
        var tip = target is null ? "Review and save to a profile (Ctrl+S)" : $"Review and save to {target} (Ctrl+S)";
        if (ToolTipService.GetToolTip(UnsavedButton) as string != tip) ToolTipService.SetToolTip(UnsavedButton, tip);
    }

    private async Task ShowSetupAsync()
    {
        ShowPanel(false);
        await SetupDialog.ShowAsync(_session, Root.XamlRoot);
    }

    private void ShowPanel(bool show, string? curveId = null)
    {
        // The panel itself is collapsed too, so it skips its per-second and per-edit rebuilds while hidden.
        PanelHost.Visibility = Scrim.Visibility = _sensors.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        if (curveId is null) _sensors.Browse(); else _sensors.PickFor(curveId);
    }

    private void Select(Button button)
    {
        _page = button;
        ShowPanel(false);
        foreach (var (b, mark) in new[] { (HomeButton, HomeMark), (SensorsButton, SensorsMark), (SettingsButton, SettingsMark) })
        {
            b.Background = b == button ? Theming.Brush(Root, "FWash") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            mark.Visibility = b == button ? Visibility.Visible : Visibility.Collapsed;
        }
        static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        Home.Visibility = Shown(button == HomeButton);
        SensorsHost.Visibility = _sensorPage.Visibility = Shown(button == SensorsButton);
        SettingsHost.Visibility = _settings.Visibility = Shown(button == SettingsButton);
        if (button == SensorsButton) _sensorPage.Refresh();
        if (button == SettingsButton) _settings.Refresh();
        TitleBar.UpdateLayout();
        UpdateTitleBar();
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBar();

    /// <summary>Places the gradient between Calibrate and refresh, and lets the title bar buttons take clicks instead of dragging.</summary>
    private void UpdateTitleBar()
    {
        var width = TitleBar.ActualWidth;
        if (width <= 0) return;
        Look.TopLimit = TitleBar.ActualHeight;
        var scale = TitleBar.XamlRoot?.RasterizationScale ?? Scale();
        CaptionColumn.Width = new GridLength(AppWindow.TitleBar.RightInset / scale);
        var a = BoundsOf(CalibrateButton, TitleBar).Right / width;
        var b = BoundsOf(RefreshButton, TitleBar).Left / width;
        StopA.Offset = Math.Clamp(a, 0, 1);
        StopB.Offset = Math.Clamp(Math.Max(a, b), 0, 1);

        RectInt32 Pixels(FrameworkElement element)
        {
            var r = BoundsOf(element, Root);
            return new RectInt32((int)(r.X * scale), (int)(r.Y * scale), (int)(r.Width * scale), (int)(r.Height * scale));
        }
        var input = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        var bar = Pixels(TitleBar);
        bar.Width = Math.Max(0, bar.Width - AppWindow.TitleBar.RightInset);     // leave the minimize, maximize and close buttons alone
        input.SetRegionRects(NonClientRegionKind.Caption, [bar]);
        input.SetRegionRects(NonClientRegionKind.Passthrough, [.. new FrameworkElement[] { ProfileButton, UnsavedButton, HomeActions, RefreshButton }.Select(Pixels)]);
    }

    private static Windows.Foundation.Rect BoundsOf(FrameworkElement element, UIElement relativeTo)
    {
        var origin = element.TransformToVisual(relativeTo).TransformPoint(new Windows.Foundation.Point(0, 0));
        return new Windows.Foundation.Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private void OnHome(object sender, RoutedEventArgs e) => Select(HomeButton);
    private void OnSettings(object sender, RoutedEventArgs e) => Select(SettingsButton);
    private void OnSensors(object sender, RoutedEventArgs e) => Select(SensorsButton);
    private void OnEscapeKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = PanelHost.Visibility == Visibility.Visible;
        ShowPanel(false);
    }

    private void OnScrimTapped(object sender, TappedRoutedEventArgs e) => ShowPanel(false);
    private void OnMenuOpened(object sender, object e) => Look.FadeMenu(sender, e);

    private static SlotRow? Slot(object sender) => (sender as FrameworkElement)?.DataContext as SlotRow;

    private async void OnLoadSlot(object sender, RoutedEventArgs e)
    {
        if (Slot(sender) is not { } row) return;
        ProfileFlyout.Hide();
        await LoadSlotAsync(row.Index);
    }

    private async Task LoadSlotAsync(int index)
    {
        if (index == SlotRow.LastUnsavedIndex) await _session.EditAsync(c => c.RestoreLastUnsavedAsync());
        else if (_session.Document.Slots.Any(s => s.Index == index && s.HasData)) await _session.EditAsync(c => c.LoadSlotAsync(index));
    }

    private async void OnSaveSlot(object sender, RoutedEventArgs e)
    {
        if (Slot(sender) is { } row) await SaveSlotAsync(row.Index);
    }

    private async Task SaveSlotAsync(int index, bool ask = true)
    {
        var slot = _session.Document.Slots.First(s => s.Index == index);
        if (ask && slot.HasData && !await Dialogs.ConfirmAsync(Root.XamlRoot, $"Overwrite {slot.Name}?", "The saved profile is replaced by the current setup.", "Overwrite")) return;
        await _session.EditAsync(c => c.SaveSlotAsync(index));
    }

    private async void OnRenameSlot(object sender, RoutedEventArgs e)
    {
        if (Slot(sender) is not { } row) return;
        var box = new TextBox { Text = _session.Document.Slots.First(s => s.Index == row.Index).Name, Width = 320, MaxLength = 40 };
        if (await Dialogs.Create(Root.XamlRoot, "Rename profile", box, "Rename", "Cancel").OpenAsync() == ContentDialogResult.Primary && box.Text.Trim().Length > 0
            && box.Text.Trim() != _session.Document.Slots.First(s => s.Index == row.Index).Name)
            await _session.EditAsync(c => c.RenameSlotAsync(row.Index, box.Text.Trim()));
    }

    private async void OnClearSlot(object sender, RoutedEventArgs e)
    {
        if (Slot(sender) is { HasData: true } row && await Dialogs.ConfirmAsync(Root.XamlRoot, $"Clear {row.Name}?", "The saved profile is deleted. This cannot be undone.", "Clear"))
            await _session.EditAsync(c => c.ClearSlotAsync(row.Index));
    }

    private async void OnAddSlot(object sender, RoutedEventArgs e) => await _session.EditAsync(c => c.AddSlotAsync());

    private async void OnSetup(object sender, RoutedEventArgs e) => await ShowSetupAsync();

    private async void OnPair(object sender, RoutedEventArgs e)
    {
        ShowPanel(false);
        await PairingPanel.ShowAsync(_session, Root.XamlRoot);
    }

    private async void OnCalibrate(object sender, RoutedEventArgs e)
    {
        ShowPanel(false);
        await CalibrationPanel.ShowAsync(_session, Root.XamlRoot);
    }
    private async void OnDiscardDraft(object sender, RoutedEventArgs e) => await _session.EditAsync(c => c.DiscardDraftAsync());
    private async void OnDraftDismissed(InfoBar sender, object args) => await _session.EditAsync(c => c.DismissDraftNoticeAsync());

    private bool Typing => FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox;

    private async void OnUndoKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Typing) return;
        e.Handled = true;
        await _session.EditAsync(c => c.UndoAsync());
    }

    private async void OnRedoKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Typing) return;
        e.Handled = true;
        await _session.EditAsync(c => c.RedoAsync());
    }

    private async void OnSaveKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = true;
        await SaveChangesAsync();
    }

    private async void OnSaveChanges(object sender, RoutedEventArgs e) => await SaveChangesAsync();

    // Asks where to save, showing what changed; the dialog already says when a saved profile is replaced.
    private async Task SaveChangesAsync()
    {
        if (await SaveDialog.AskAsync(_session, Root.XamlRoot) is { } slot) await SaveSlotAsync(slot, ask: false);
    }

    private void OnSearchKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = true;
        Select(SensorsButton);
        _sensorPage.FocusSearch();
    }

    private async void OnRefreshKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = true;
        await RefreshAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private Task RefreshAsync() => _session.RunAsync(() => _session.Client.RefreshSensorsAsync());
}
