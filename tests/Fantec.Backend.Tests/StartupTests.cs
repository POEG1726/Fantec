using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Channels;
using Fantec.Client;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Service;
using Xunit;

namespace Fantec.Backend.Tests;

[SupportedOSPlatform("windows")]
public sealed class StartupTests
{
    [Fact]
    public void NewDocumentDefaultsOff() => Assert.False(new Document().Settings.StartWithWindows);

    [Theory]
    [InlineData("""{"settings":{}}""", false)]
    [InlineData("""{"settings":{"startWithWindows":false}}""", false)]
    [InlineData("""{"settings":{"startWithWindows":true}}""", true)]
    public void MissingSettingDefaultsOffAndStoredValuesSurvive(string json, bool enabled)
    {
        var document = JsonSerializer.Deserialize(json, FantecJsonContext.Type<Document>());
        Assert.NotNull(document);
        Assert.Equal(enabled, document.Settings.StartWithWindows);
    }

    [Fact]
    public void OnlyInstalledHardwareServiceReconcilesWindows()
    {
        Assert.True(StartupReconciler.AppliesTo(ServiceOptions.Parse(["--service", "--hardware"])));
        Assert.False(StartupReconciler.AppliesTo(ServiceOptions.Parse(["--hardware"])));
        Assert.False(StartupReconciler.AppliesTo(ServiceOptions.Parse(["--service"])));
        Assert.False(StartupReconciler.AppliesTo(ServiceOptions.Parse(["--service", "--simulate"])));
        Assert.False(StartupReconciler.AppliesTo(ServiceOptions.Parse(["--service", "--demo"])));
    }

    [Fact]
    public void OnlyAddsAnAbsentRunEntryOrRemovesAnExactMatch()
    {
        var command = WindowsStartup.TrayCommand(@"C:\Program Files\Fantec");
        Assert.Equal("\"C:\\Program Files\\Fantec\\Fantec.Tray.exe\" --autostart", command);
        Assert.Equal(WindowsStartup.RunChange.Add, WindowsStartup.GetRunChange(null, command, true));
        Assert.Equal(WindowsStartup.RunChange.None, WindowsStartup.GetRunChange(null, command, false));
        Assert.Equal(WindowsStartup.RunChange.None, WindowsStartup.GetRunChange(command, command, true));
        Assert.Equal(WindowsStartup.RunChange.Remove, WindowsStartup.GetRunChange(command, command, false));

        foreach (var foreign in new object[] { command + " ", command.ToLowerInvariant(), "another.exe", "", 1, new object() })
        {
            Assert.Equal(WindowsStartup.RunChange.Conflict, WindowsStartup.GetRunChange(foreign, command, true));
            Assert.Equal(WindowsStartup.RunChange.None, WindowsStartup.GetRunChange(foreign, command, false));
        }
    }

    [Fact]
    public async Task FailureWarnsAndDoesNotSkipTheOtherOperationOrLaterChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var windows = new Startup();
        var warnings = new List<string>();
        var startup = new StartupReconciler(windows, warnings.Add);
        windows.SetService = enabled =>
        {
            if (enabled) throw new InvalidOperationException("Service failure.");
        };
        windows.SetTray = enabled =>
        {
            if (!enabled) throw new InvalidOperationException("Tray failure.");
        };
        startup.Update(true);
        var worker = startup.RunInBackground();
        Assert.Equal(("service", true), await windows.Calls.Reader.ReadAsync(timeout.Token));
        Assert.Equal(("tray", true), await windows.Calls.Reader.ReadAsync(timeout.Token));
        startup.Update(true);
        startup.Update(false);
        startup.Complete();
        await worker.WaitAsync(timeout.Token);
        Assert.Equal(("service", false), await windows.Calls.Reader.ReadAsync(timeout.Token));
        Assert.Equal(("tray", false), await windows.Calls.Reader.ReadAsync(timeout.Token));
        Assert.False(windows.Calls.Reader.TryRead(out _));
        Assert.Equal(["Could not update Fantec service startup. Service failure.",
            "Could not update Fantec tray startup. Tray failure."], warnings);
    }

    [Fact]
    public async Task HostAppliesSavedSettingAndChangesWhileSlowWindowsCallsLeaveTicksRunning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var pipe = "fantec-test-startup-" + Guid.NewGuid().ToString("N");
        var data = Path.Combine(Path.GetTempPath(), pipe);
        using var release = new ManualResetEventSlim();
        var backend = new SimulatorBackend();
        var store = new DocumentStore(data, backend.CreateDocument(demo: true), TimeProvider.System);
        store.Edit(doc => doc with { Settings = doc.Settings with { StartWithWindows = true } });
        var windows = new Startup { SetService = enabled => { if (enabled) release.Wait(ct); } };
        var startup = new StartupReconciler(windows, _ => { });
        var options = ServiceOptions.Parse(["--simulate", "--data-dir", data, "--pipe", pipe, "--fast", "4"]);
        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var host = new ServiceHost(options, backend, startup, () =>
            {
                stopRequested.SetResult();
                return stopPending.Task;
            });
            var run = host.RunAsync();
            try
            {
                Assert.Equal(("service", true), await windows.Calls.Reader.ReadAsync(ct));
                await using var client = new FantecClient(ClientKind.Ui, pipe);
                await client.ConnectAsync(ct);
                var document = await client.GetDocumentAsync(ct);
                Assert.True(document.Settings.StartWithWindows);
                var next = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.SnapshotReceived += snapshot => next.TrySetResult(snapshot);
                Assert.Contains((await next.Task.WaitAsync(ct)).Fans, fan => fan.Duty is not null);
                var settings = document.Settings with { StartWithWindows = false };
                Assert.False((await client.UpdateSettingsAsync(settings, ct)).Settings.StartWithWindows);
                release.Set();
                Assert.Equal(("tray", true), await windows.Calls.Reader.ReadAsync(ct));
                Assert.Equal(("service", false), await windows.Calls.Reader.ReadAsync(ct));
                Assert.Equal(("tray", false), await windows.Calls.Reader.ReadAsync(ct));
                Assert.True((await client.UndoAsync(ct)).Settings.StartWithWindows);
                Assert.Equal(("service", true), await windows.Calls.Reader.ReadAsync(ct));
                Assert.Equal(("tray", true), await windows.Calls.Reader.ReadAsync(ct));

                var quit = client.ShutdownAsync(ct);
                await stopRequested.Task.WaitAsync(ct);
                Assert.False(quit.IsCompleted);
                Assert.False(run.IsCompleted);
                stopPending.SetResult();
                await quit;
                await run.WaitAsync(ct);
                Assert.All(backend.Fans, fan => Assert.Null(backend.GetDuty(fan.Id)));
            }
            finally
            {
                stopPending.TrySetResult();
                release.Set();
                host.Stop();
                await run.WaitAsync(ct);
            }
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    private sealed class Startup : IWindowsStartup
    {
        public Channel<(string, bool)> Calls { get; } = Channel.CreateUnbounded<(string, bool)>();
        public Action<bool>? SetService { get; set; }
        public Action<bool>? SetTray { get; set; }

        public void SetServiceAutostart(bool enabled)
        {
            Calls.Writer.TryWrite(("service", enabled));
            SetService?.Invoke(enabled);
        }

        public void SetTrayAutostart(bool enabled)
        {
            Calls.Writer.TryWrite(("tray", enabled));
            SetTray?.Invoke(enabled);
        }
    }
}
