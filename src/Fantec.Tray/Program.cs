using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Fantec.Contracts;
using static Fantec.Tray.Native;

namespace Fantec.Tray;

internal static class Program
{
    private const uint TrayMessage = WM_APP + 1, RefreshMessage = WM_APP + 2;
    private const uint MainIconId = 1;

    private sealed class ValueIcon
    {
        public uint Id;
        public string Text = "";
        public string Color = "";
        public nint Handle;
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, ValueIcon> Icons = [];
    private static IFantecClient _client = null!;
    private static Document _document = new();
    private static Snapshot _snapshot = new();
    private static bool _connected, _autostart;
    private static nint _hwnd, _appIcon;
    private static uint _taskbarCreated, _nextId = MainIconId + 1;
    private static string _tip = "";

    private static unsafe int Main()
    {
        using var single = new Mutex(true, "Local\\Fantec.Tray", out var first);
        if (!first) return 0;

        _autostart = Environment.GetCommandLineArgs().Contains("--autostart");
        var instance = GetModuleHandle(0);
        fixed (char* name = "FantecTray")
        {
            var cls = new WNDCLASSEX { Size = (uint)sizeof(WNDCLASSEX), WndProc = &WndProc, Instance = instance, ClassName = name };
            RegisterClassEx(&cls);
        }
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _hwnd = CreateWindowEx(0, "FantecTray", "Fantec", 0, 0, 0, 0, 0, 0, 0, instance, 0);   // not message-only: it must get TaskbarCreated
        _appIcon = LoadImage(instance, 32512, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x8000);
        Add(MainIconId, _appIcon, "Fantec");

        _client = ClientFactory.Create();
        _client.DocumentChanged += d => { lock (Gate) _document = d; PostMessage(_hwnd, RefreshMessage, 0, 0); };
        _client.SnapshotReceived += s => { lock (Gate) _snapshot = s; PostMessage(_hwnd, RefreshMessage, 0, 0); };
        _client.ConnectionChanged += c => { _connected = c; if (c) _ = LoadAsync(); PostMessage(_hwnd, RefreshMessage, 0, 0); };
        _ = ConnectAsync();

        while (GetMessage(out var message, 0, 0, 0) > 0) DispatchMessage(message);
        Remove(MainIconId);
        foreach (var icon in Icons.Values) { Remove(icon.Id); DestroyIcon(icon.Handle); }
        return 0;
    }

    private static async Task ConnectAsync()
    {
        try
        {
            await _client.ConnectAsync();
            _connected = _client.IsConnected;
            await LoadAsync();
        }
        catch (Exception) { }      // the client keeps reconnecting and reports through ConnectionChanged
    }

    private static async Task LoadAsync()
    {
        try
        {
            var document = await _client.GetDocumentAsync();
            var snapshot = await _client.GetSnapshotAsync();
            lock (Gate) { _document = document; _snapshot = snapshot; }
            if (_autostart)
            {
                _autostart = false;
                if (!document.Settings.StartWithWindows) { PostMessage(_hwnd, WM_DESTROY, 0, 0); return; }
                // Otherwise the window starts hidden and ready, so the first open from the tray is instant.
                OpenApp(document.Settings.StartMinimized ? "--background" : "");
            }
            PostMessage(_hwnd, RefreshMessage, 0, 0);
        }
        catch (Exception) { }
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint message, nint w, nint l)
    {
        if (message == _taskbarCreated && _taskbarCreated != 0)
        {
            Add(MainIconId, _appIcon, _tip.Length > 0 ? _tip : "Fantec");
            foreach (var icon in Icons.Values) Add(icon.Id, icon.Handle, "Fantec");
            return 0;
        }
        switch (message)
        {
            case TrayMessage:
                if ((uint)l == WM_LBUTTONUP) OpenApp();
                else if ((uint)l is WM_RBUTTONUP or WM_CONTEXTMENU) ShowMenu();
                return 0;
            case RefreshMessage:
                Refresh();
                return 0;
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProc(hwnd, message, w, l);
    }

    private static void Refresh()
    {
        Document document;
        Snapshot snapshot;
        lock (Gate) { document = _document; snapshot = _snapshot; }

        var tip = Tip(document, snapshot);
        if (tip != _tip) { _tip = tip; Send(NIM_MODIFY, MainIconId, _appIcon, tip); }

        var wanted = document.Settings.TrayIcons.ToDictionary(t => t.Id);
        foreach (var gone in Icons.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
        {
            Remove(Icons[gone].Id);
            DestroyIcon(Icons[gone].Handle);
            Icons.Remove(gone);
        }
        foreach (var setting in document.Settings.TrayIcons)
        {
            var (text, name) = Value(setting, document, _connected ? snapshot : new Snapshot());
            var isNew = !Icons.TryGetValue(setting.Id, out var icon);
            icon ??= Icons[setting.Id] = new ValueIcon { Id = _nextId++ };
            if (!isNew && icon.Text == text && icon.Color == setting.Color) continue;
            var handle = TextIcon(text, Color(setting.Color));
            Send(isNew ? NIM_ADD : NIM_MODIFY, icon.Id, handle, $"{name}: {text}");
            if (icon.Handle != 0) DestroyIcon(icon.Handle);
            (icon.Text, icon.Color, icon.Handle) = (text, setting.Color, handle);
        }
    }

    private static (string Text, string Name) Value(TrayIconSetting setting, Document document, Snapshot snapshot)
    {
        if (document.Fans.FirstOrDefault(f => f.Id == setting.TargetId) is { } fan)
            return (Number(snapshot.Fans.FirstOrDefault(f => f.Id == fan.Id)?.Duty), fan.DisplayName);
        var sensor = snapshot.Sensors.FirstOrDefault(s => s.Id == setting.TargetId);
        var nickname = document.Settings.SensorPreferences.FirstOrDefault(p => p.Id == setting.TargetId)?.Nickname;
        return (Number(Degrees(sensor?.Value, document)), string.IsNullOrWhiteSpace(nickname) ? sensor?.Name ?? "Missing sensor" : nickname);
    }

    private static double? Degrees(double? celsius, Document d) =>
        d.Settings.TemperatureUnit == TemperatureUnit.Fahrenheit ? celsius * 9 / 5 + 32 : celsius;

    private static string Number(double? v) => v is { } x ? x.ToString("0", CultureInfo.InvariantCulture) : "–";

    private static uint Color(string hex) =>
        hex.Length == 7 && uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c) ? c : 0xFFFFFF;

    private static string Tip(Document document, Snapshot snapshot)
    {
        if (!_connected) return "Fantec: not connected";
        var lines = new List<string> { snapshot.Paused ? "Fantec (paused)" : snapshot.Simulated ? "Fantec (simulation)" : "Fantec" };
        foreach (var id in document.Settings.PinnedSensors.Take(3))
            if (snapshot.Sensors.FirstOrDefault(s => s.Id == id) is { } s) lines.Add($"{s.Name}: {Number(Degrees(s.Value, document))}°");
        var tip = string.Join('\n', lines);
        return tip.Length > 127 ? tip[..127] : tip;
    }

    private static void ShowMenu()
    {
        const int quit = 1;
        var menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, quit, "Quit");

        GetCursorPos(out var point);
        SetForegroundWindow(_hwnd);
        var choice = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, point.X, point.Y, 0, _hwnd, 0);
        PostMessage(_hwnd, 0, 0, 0);
        DestroyMenu(menu);

        if (choice == quit && AskBeforeQuit(out var saveTo)) _ = QuitAsync(saveTo);
    }

    // With unsaved changes, asks first: save them to the active profile, quit without saving, or stay.
    // Without an active profile there is nothing to save to from here, so it only asks whether to quit.
    private static bool AskBeforeQuit(out int? saveTo)
    {
        saveTo = null;
        Document document;
        lock (Gate) document = _document;
        if (!_connected || !document.HasUnsavedChanges) return true;
        const uint look = MB_ICONWARNING | MB_SETFOREGROUND | MB_TOPMOST;
        if (document.ActiveSlot is { } slot && document.Slots.FirstOrDefault(s => s.Index == slot) is { } profile)
        {
            var answer = MessageBox(_hwnd, $"Save the changes to {profile.Name} before quitting?", "Fantec", MB_YESNOCANCEL | look);
            if (answer == IDYES) saveTo = slot;
            return answer != IDCANCEL;
        }
        return MessageBox(_hwnd, "The current setup is not saved to a profile. Quit anyway?", "Fantec", MB_OKCANCEL | look) == IDOK;
    }

    // Saves when asked, returns the fans to the BIOS, stops the service, closes the window and the tray icon.
    private static async Task QuitAsync(int? saveTo)
    {
        try
        {
            if (_connected && saveTo is { } slot) await _client.SaveSlotAsync(slot);
            if (_connected) await _client.ShutdownAsync();
        }
        catch (Exception)
        {
            if (_connected) return;      // still controlling fans: keep the icon, so Quit can be tried again
        }
        CloseApp();
        PostMessage(_hwnd, WM_DESTROY, 0, 0);
    }

    private static void CloseApp()
    {
        foreach (var process in Process.GetProcessesByName("Fantec.App"))
        {
            using (process)
            {
                try { if (process.SessionId == Process.GetCurrentProcess().SessionId) process.CloseMainWindow(); }
                catch (Exception) { }      // it has just exited
            }
        }
    }

    private static void OpenApp(string arguments = "")
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fantec.App.exe");
        if (File.Exists(path)) Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = true })?.Dispose();
    }

    private static void Add(uint id, nint icon, string tip) => Send(NIM_ADD, id, icon, tip);
    private static void Remove(uint id) => Send(NIM_DELETE, id, 0, "");

    private static unsafe void Send(uint message, uint id, nint icon, string tip)
    {
        var data = new NOTIFYICONDATA
        {
            Size = (uint)sizeof(NOTIFYICONDATA), Hwnd = _hwnd, Id = id, Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP, CallbackMessage = TrayMessage, Icon = icon,
        };
        tip.AsSpan(0, Math.Min(tip.Length, 127)).CopyTo(new Span<char>(data.Tip, 128));
        ShellNotifyIcon(message, &data);
    }
}
