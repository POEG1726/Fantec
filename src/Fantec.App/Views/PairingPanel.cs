using Fantec.App.Controls;
using Fantec.App.Services;
using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Fantec.App.Views;

/// <summary>Automatic and manual pairing of fan outputs with speed sensors.</summary>
public sealed partial class PairingPanel : UserControl
{
    private readonly Session _session;
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly ProgressBar _bar = new() { Maximum = 100 };
    private readonly TextBlock _summary = FormRow.Note("");
    private readonly Button _start = new() { Content = "Pair automatically", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
    private readonly Button _cancel = new() { Content = "Stop", Visibility = Visibility.Collapsed };
    private string _signature = "";

    public PairingPanel(Session session)
    {
        _session = session;
        var stack = new StackPanel { Spacing = 8, Width = 560 };
        stack.Children.Add(FormRow.Note("Changes one fan at a time and watches which speed sensor reacts. Pumps are only varied within their safe range. You can correct every result."));
        stack.Children.Add(Wheel.Scroll(new ScrollView { Content = _list, MaxHeight = 380, Padding = new(0, 0, 14, 0), Background = Look.Clear }));
        stack.Children.Add(_bar);
        stack.Children.Add(_summary);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_start);
        buttons.Children.Add(_cancel);
        stack.Children.Add(buttons);
        Content = stack;

        _start.Click += async (_, _) => await _session.RunAsync(() =>
            _session.Client.StartPairingAsync(_session.Document.Fans.Select(f => f.Id).ToList()));
        _cancel.Click += async (_, _) => await _session.RunAsync(() => _session.Client.CancelPairingAsync());
        Loaded += (_, _) => { Unsubscribe(); _session.SnapshotChanged += Update; _session.DocumentChanged += Build; Build(); };
        Unloaded += (_, _) => { if (!IsLoaded) Unsubscribe(); };     // a dialog reparents its content, so Unloaded can follow Loaded
    }

    private void Unsubscribe() { _session.SnapshotChanged -= Update; _session.DocumentChanged -= Build; }

    private void Build()
    {
        var speeds = new List<(string? Value, string Name)> { (null, "Not paired") };
        speeds.AddRange(_session.Snapshot.Sensors.Where(s => s.Kind == SensorKind.FanSpeed).Select(s => ((string?)s.Id, _session.SensorName(s.Id))));
        var fans = _session.Document.Fans.OrderBy(f => f.Order).ToList();
        var signature = string.Join('|', fans.Select(f => $"{f.Id},{f.DisplayName},{f.SpeedSensorId}")) + speeds.Count;
        if (signature != _signature)
        {
            _signature = signature;
            _list.Children.Clear();
            foreach (var fan in fans)
            {
                var id = fan.Id;
                _list.Children.Add(FormRow.Combo(fan.DisplayName, speeds, fan.SpeedSensorId, v =>
                {
                    if (_session.Fan(id) is { } f && f.SpeedSensorId != v) _ = _session.EditAsync(c => c.UpsertFanAsync(f with { SpeedSensorId = v }));
                }, width: 240));
            }
        }
        Update();
    }

    private void Update()
    {
        var progress = _session.Snapshot.Pairing;
        _bar.Visibility = _cancel.Visibility = progress.Running ? Visibility.Visible : Visibility.Collapsed;
        _bar.Value = progress.Percent;
        _start.IsEnabled = !progress.Running && !_session.Snapshot.Calibration.Running && _session.Document.Fans.Count > 0;
        var paired = _session.Document.Fans.Count(f => f.SpeedSensorId is not null);
        _summary.Text = progress.Running
            ? $"Testing {_session.Fan(progress.CurrentFanId)?.DisplayName ?? "…"}, {progress.Percent:0} %"
            : $"{paired} of {_session.Document.Fans.Count} paired. Fans without a sensor go to the hidden group.";
    }

    public static async Task ShowAsync(Session session, XamlRoot root) =>
        await Dialogs.Create(root, "Pair fans", new PairingPanel(session), null, "Close", 600).OpenAsync();
}
