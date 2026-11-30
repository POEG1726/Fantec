using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using Fantec.Client;
using Fantec.Contracts;
using Xunit;

namespace Fantec.Backend.Tests;

[SupportedOSPlatform("windows")]
public sealed class PipeTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    [Fact]
    public async Task SimulatorServiceSupportsClientCliMcpAndReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        var pipe = "fantec-test-" + Guid.NewGuid().ToString("N");
        var data = Path.Combine(Path.GetTempPath(), pipe);
        Directory.CreateDirectory(data);
        try
        {
            await using var client = new FantecClient(ClientKind.Ui, pipe);
            using (var host = StartService(pipe, data))
            {
                await client.ConnectAsync(ct);
                var nextSnapshot = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.SnapshotReceived += s => nextSnapshot.TrySetResult(s);
                var doc = await client.GetDocumentAsync(ct);
                Assert.Equal(6, doc.Curves.Count);
                var fan = doc.Fans.Single(f => f.Id == "rear");
                var editedName = await client.UpsertFanAsync(fan with { Name = "  ", SystemName = "Spoofed" }, ct);
                var liveFan = editedName.Fans.Single(f => f.Id == fan.Id);
                Assert.Empty(liveFan.Name);
                Assert.Equal(fan.SystemName, liveFan.SystemName);
                Assert.Equal(fan.SystemName, liveFan.DisplayName);
                Assert.True((await nextSnapshot.Task.WaitAsync(ct)).Simulated);

                var live = await CliAsync(pipe, ct, "--json", "get-snapshot");
                Assert.True(live.GetProperty("simulated").GetBoolean());
                Assert.False(live.TryGetProperty("telemetry", out _));
                var telemetry = await CliAsync(pipe, ct, "--json", "get-telemetry");
                Assert.True(telemetry.GetProperty("sequence").GetInt64() > 0);
                Assert.Contains(telemetry.GetProperty("readings").EnumerateArray(), item => item.GetProperty("kind").GetString() == "Power");
                var humanTelemetry = await CliTextAsync(pipe, ct, "get-telemetry");
                Assert.Contains(" MHz", humanTelemetry);
                Assert.Contains(" W", humanTelemetry);
                Assert.Contains(" %", humanTelemetry);
                var exported = Path.Combine(data, "export.json");
                await CliAsync(pipe, ct, "--json", "export-file", exported);
                Assert.True(File.Exists(exported));
                await VerifyInteractiveAclAndAnonymousImpersonationAsync(pipe, data, exported, ct);
                await CliAsync(pipe, ct, "--json", "-c", exported);
                await CliAsync(pipe, ct, "--json", "-r");

                using (var disabled = Child.Start("Fantec.Cli", "fantec", ["--pipe", pipe, "mcp"]))
                {
                    var denied = await RpcAsync(disabled, Initialize, ct);
                    Assert.Contains("McpDisabled", denied.GetProperty("error").GetProperty("message").GetString());
                }
                await client.UpdateSettingsAsync(doc.Settings with { McpEnabled = true }, ct);

                await using var directMcp = new FantecClient(ClientKind.Mcp, pipe);
                Assert.NotEmpty((await directMcp.GetTelemetryAsync(ct)).Readings);
                var writeDenied = await Assert.ThrowsAsync<FantecException>(() => directMcp.StartCalibrationAsync(["rear"], ct));
                Assert.Equal(ErrorCode.WritesDisabled, writeDenied.Code);

                using (var mcp = Child.Start("Fantec.Cli", "fantec", ["--pipe", pipe, "mcp"]))
                {
                    var handshake = await RpcAsync(mcp, Initialize, ct);
                    Assert.Equal("fantec", handshake.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
                    await mcp.Process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), ct);
                    var tools = await RpcAsync(mcp, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", ct);
                    var names = tools.GetProperty("result").GetProperty("tools").EnumerateArray()
                        .Select(x => x.GetProperty("name").GetString()).ToArray();
                    Assert.Contains("getSnapshot", names);
                    var telemetryTool = tools.GetProperty("result").GetProperty("tools").EnumerateArray()
                        .Single(tool => tool.GetProperty("name").GetString() == "getTelemetry");
                    Assert.True(telemetryTool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
                    Assert.Contains("startCalibration", names);
                    Assert.DoesNotContain("updateSettings", names);
                    Assert.DoesNotContain("shutdown", names);
                    Assert.DoesNotContain(names, name => name?.Contains("writeBios", StringComparison.OrdinalIgnoreCase) == true);

                    var read = await RpcAsync(mcp, Tool(3, "getSnapshot", "{}"), ct);
                    Assert.True(read.GetProperty("result").GetProperty("structuredContent").GetProperty("simulated").GetBoolean());
                    var power = await RpcAsync(mcp, Tool(7, "getTelemetry", "{}"), ct);
                    Assert.NotEmpty(power.GetProperty("result").GetProperty("structuredContent").GetProperty("readings").EnumerateArray());
                    var blocked = await RpcAsync(mcp, Tool(4, "boost", """{"duty":80,"seconds":20}"""), ct);
                    Assert.True(blocked.GetProperty("result").GetProperty("isError").GetBoolean());
                    Assert.Contains("WritesDisabled", blocked.GetRawText());
                    await client.UpdateSettingsAsync(doc.Settings with { McpEnabled = true, McpAllowWrites = true }, ct);
                    var allowed = await RpcAsync(mcp, Tool(5, "boost", """{"duty":80,"seconds":20}"""), ct);
                    Assert.False(allowed.GetProperty("result").TryGetProperty("isError", out var error) && error.GetBoolean());
                    await client.UpdateSettingsAsync(doc.Settings with { McpEnabled = false }, ct);
                    var again = await RpcAsync(mcp, Tool(6, "getTelemetry", "{}"), ct);
                    Assert.Contains("McpDisabled", again.GetProperty("error").GetProperty("message").GetString());
                }

                var saved = await client.SaveSlotAsync(0, ct);
                Assert.True(saved.Slots[0].HasData);
                var edited = await client.UpsertCurveAsync(new FlatCurve { Id = "retained", Name = "Retained draft", Value = 72 }, ct);
                Assert.True(edited.HasUnsavedChanges);
                await client.ShutdownAsync(ct);
                await host.Process.WaitForExitAsync(ct);
                Assert.Equal(0, host.Process.ExitCode);
            }

            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ConnectionChanged += connected => { if (!connected) disconnected.TrySetResult(); };
            if (client.IsConnected) await disconnected.Task.WaitAsync(ct);
            using var restarted = StartService(pipe, data);
            await client.ConnectAsync(ct);
            var recovered = await client.GetDocumentAsync(ct);
            Assert.True(recovered.RestoredDraft);
            Assert.Contains(recovered.Curves, x => x.Id == "retained");
            await client.ShutdownAsync(ct);
            await restarted.Process.WaitForExitAsync(ct);
            Assert.Equal(0, restarted.Process.ExitCode);
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    [Fact]
    public async Task RefusedStartupReturnsNonZeroAndWritesBoundedServiceErrorLog()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pipe = "fantec-start-failure-" + Guid.NewGuid().ToString("N");
        var data = Path.Combine(Path.GetTempPath(), pipe);
        Directory.CreateDirectory(data);
        try
        {
            var log = Path.Combine(data, "service-error.log");
            File.WriteAllBytes(log, new byte[64 * 1024]);
            using (var lease = new FileStream(Path.Combine(data, "service.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None))
            using (var child = StartService(pipe, data))
            {
                await child.Process.WaitForExitAsync(timeout.Token);
                Assert.Equal(1, child.Process.ExitCode);
            }
            Assert.InRange(new FileInfo(log).Length, 1, 64 * 1024);
            Assert.Contains("service.lock", File.ReadAllText(log), StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    private static async Task VerifyInteractiveAclAndAnonymousImpersonationAsync(string pipe, string data, string exported,
        CancellationToken ct)
    {
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        using (var inspector = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
        {
            await inspector.ConnectAsync(ct);
            var rules = inspector.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier));
            Assert.Contains(rules.OfType<PipeAccessRule>(), rule => rule.IdentityReference.Equals(interactive)
                && rule.AccessControlType == AccessControlType.Allow
                && (rule.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite
                && (rule.PipeAccessRights & PipeAccessRights.ChangePermissions) == 0);
            Assert.Contains(rules.OfType<PipeAccessRule>(), rule => rule.IdentityReference.Equals(admins)
                && rule.PipeAccessRights == PipeAccessRights.FullControl);
        }

        using var anonymous = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        await anonymous.ConnectAsync(ct);
        using var reader = new StreamReader(anonymous, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(anonymous, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        async Task<PipeMessage> SendAsync(long id, string method, PipeArguments args)
        {
            var request = new PipeRequest(id, method, FantecJsonContext.Element(args));
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, FantecJsonContext.Type<PipeRequest>()).AsMemory(), ct);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                var reply = JsonSerializer.Deserialize(line, FantecJsonContext.Type<PipeMessage>());
                if (reply?.Id == id) return reply;
            }
            throw new IOException("The service closed the anonymous test pipe.");
        }

        Assert.Null((await SendAsync(0, "hello", new() { Kind = ClientKind.Cli })).Error);
        Assert.Null((await SendAsync(1, "getDocument", new())).Error);
        var target = Path.Combine(data, "anonymous-export.json");
        Assert.NotNull((await SendAsync(2, "exportFile", new() { Path = target })).Error);
        Assert.False(File.Exists(target));
        Assert.NotNull((await SendAsync(3, "importFile", new() { Path = exported })).Error);
    }

    private static Child StartService(string pipe, string data) => Child.Start("Fantec.Service", "Fantec.Service",
        ["--simulate", "--demo", "--data-dir", data, "--pipe", pipe, "--fast", "4", "--user-sid", "S-1-5-4"]);

    private static async Task<JsonElement> CliAsync(string pipe, CancellationToken ct, params string[] args)
    {
        using var json = JsonDocument.Parse(await CliTextAsync(pipe, ct, args));
        return json.RootElement.Clone();
    }

    private static async Task<string> CliTextAsync(string pipe, CancellationToken ct, params string[] args)
    {
        using var child = Child.Start("Fantec.Cli", "fantec", ["--pipe", pipe, .. args]);
        var output = child.Process.StandardOutput.ReadToEndAsync(ct);
        await child.Process.WaitForExitAsync(ct);
        Assert.True(child.Process.ExitCode == 0, await child.Errors);
        return await output;
    }

    private static async Task<JsonElement> RpcAsync(Child child, string message, CancellationToken ct)
    {
        await child.Process.StandardInput.WriteLineAsync(message.AsMemory(), ct);
        var line = await child.Process.StandardOutput.ReadLineAsync(ct);
        Assert.NotNull(line);
        using var reply = JsonDocument.Parse(line);
        return reply.RootElement.Clone();
    }

    private static string Tool(int id, string method, string arguments) =>
        $$"""{"jsonrpc":"2.0","id":{{id}},"method":"tools/call","params":{"name":"{{method}}","arguments":{{arguments}} } }""";

    private sealed class Child : IDisposable
    {
        private Child(Process process)
        {
            Process = process;
            Errors = process.StandardError.ReadToEndAsync();
        }

        public Process Process { get; }
        public Task<string> Errors { get; }

        public static Child Start(string project, string executable, string[] args)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            var config = directory.Parent!.Name;
            while (!File.Exists(Path.Combine(directory.FullName, "Fantec.slnx")))
                directory = directory.Parent ?? throw new DirectoryNotFoundException("The Fantec worktree could not be located.");
            var path = Path.Combine(directory.FullName, "src", project, "bin", config, "net10.0", executable + ".exe");
            var info = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, RedirectStandardInput = true
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            return new Child(Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}."));
        }

        public void Dispose()
        {
            using var process = Process;
            if (process.HasExited) return;
            process.StandardInput.Close();
            if (!process.WaitForExit(1000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
    }
}
