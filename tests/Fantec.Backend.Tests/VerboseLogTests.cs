using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Fantec.Client;
using Fantec.Contracts;
using Fantec.Service;
using Xunit;

namespace Fantec.Backend.Tests;

[SupportedOSPlatform("windows")]
public sealed class VerboseLogTests
{
    [Fact]
    public void TraceFileRollsOverAtTheLimit()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fantec-trace-" + Guid.NewGuid().ToString("N"));
        try
        {
            var file = new TraceFile(directory, maxBytes: 200);
            for (var i = 0; i < 10; i++) file.Write("ui", $"line {i} " + new string('x', 30));
            var current = Path.Combine(directory, "verbose.log");
            var older = Path.Combine(directory, "verbose.1.log");
            Assert.True(new FileInfo(current).Length <= 200);
            Assert.True(new FileInfo(older).Length <= 200);
            var lines = File.ReadAllLines(current);
            Assert.StartsWith("line 9 ", lines[^1][(lines[^1].IndexOf("] ") + 2)..]);
            Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z \[ui\] ", line));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ArgumentsDescribeFanChanges()
    {
        var text = TraceText.Arguments(new PipeArguments { FanId = "cpu", Duty = 60, Seconds = 30 });
        Assert.Contains("cpu", text);
        Assert.Contains("60", text);
        Assert.Equal("", TraceText.Arguments(null));
    }

    [Fact]
    public async Task VerboseServiceTracesAFanChangeToTheUi()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var pipe = "fantec-verbose-" + Guid.NewGuid().ToString("N");
        var options = ServiceOptions.Parse(["--simulate", "--data-dir", Path.Combine(Path.GetTempPath(), pipe), "--pipe", pipe, "--fast", "4"]);
        try
        {
            using var host = new ServiceHost(options);
            var running = host.RunAsync();
            try
            {
                await using var ui = new FantecClient(ClientKind.Ui, pipe);
                await using var cli = new FantecClient(ClientKind.Cli, pipe);
                var lines = new ConcurrentQueue<string>();
                var cliLines = new ConcurrentQueue<string>();
                var calls = new ConcurrentQueue<string>();
                ui.TraceReceived += lines.Enqueue;
                cli.TraceReceived += cliLines.Enqueue;
                cli.CallTraced += calls.Enqueue;
                var document = await ui.GetDocumentAsync(ct);
                await cli.ConnectAsync(ct);

                await cli.OverrideFanAsync("cpu", 60, 30, ct);
                await Task.Delay(1000, ct);
                Assert.Empty(lines);

                var verbose = (await ui.UpdateSettingsAsync(document.Settings with { VerboseLog = true }, ct)).Settings;
                await Task.Delay(500, ct);
                lines.Clear();
                await ui.RenameSlotAsync(0, "Quiet", ct);
                await Task.Delay(1500, ct);
                Assert.Single(lines);          // the request itself; a change that cannot move a fan adds no fan lines

                await cli.OverrideFanAsync("cpu", 100, 30, ct);
                while (!lines.Any(line => line.StartsWith("fan cpu Override", StringComparison.Ordinal) && line.Contains("target 100")))
                    await Task.Delay(20, ct);
                // An edit while the fan still ramps must not end its window: it reports until it settles or gives up.
                Assert.DoesNotContain(lines, line => line.StartsWith("fan cpu ", StringComparison.Ordinal) && line.Contains("settled"));
                await ui.UpdateSettingsAsync(verbose with { TemperatureUnit = TemperatureUnit.Fahrenheit }, ct);
                while (!lines.Any(line => line.StartsWith("fan cpu ", StringComparison.Ordinal) && line.Contains("settled")))
                    await Task.Delay(50, ct);
                Assert.Contains(lines, line => line.StartsWith("Cli overrideFan fan cpu duty 100", StringComparison.Ordinal));
                Assert.Empty(cliLines);       // only window sessions receive trace lines
                Assert.Contains(calls, line => Regex.IsMatch(line, @"^overrideFan fan cpu duty 100 for 30 s \d+ ms ok$"));
            }
            finally
            {
                host.Stop();
                await running.WaitAsync(ct);
            }
        }
        finally { Directory.Delete(options.DataDirectory, recursive: true); }
    }
}
