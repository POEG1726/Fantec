using System.Text.Json;
using System.Text;
using Fantec.Hardware.Transport;
using Fantec.Core;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Fantec.Hardware;

internal static partial class Program
{
    private static readonly TimeSpan WatchdogTimeout = TimeSpan.FromSeconds(8);

    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not ["--hardware"] ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("Fantec.Hardware requires explicit opt-in through the service's private hardware transport.");
            return 2;
        }

        using var input = new StreamReader(Console.OpenStandardInput());
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(Console.Error);
        var clock = TimeProvider.System;
        try
        {
            var first = await ReceiveAsync(input, clock);
            if (first is not { Operation: "initialize", DataDirectory: { } data, Polling: { } polling } ||
                !Path.IsPathFullyQualified(data))
                return 2;

            using var backend = new LhmBackend(clock, data, polling, first.RetainIds ?? []);
            var initialized = backend.Read();
            ReduceStartupWorkingSet();
            await ReplyAsync(output, initialized, clock);
            while (true)
            {
                var request = await ReceiveAsync(input, clock, backend);
                if (request is null)
                    break;
                HardwareReply reply;
                try
                {
                    reply = request.Operation switch
                    {
                        "read" => backend.Read(request.Force, request.ForSnapshot, request.IncludeTelemetry),
                        "setDuty" => backend.SetDuty(request.FanId, request.Duty),
                        "restore" => backend.Restore(),
                        "recoverControls" => backend.RecoverControls(request.RestoreIds ??
                            throw new IOException("The recovery control IDs are required.")),
                        "configurePolling" => backend.ConfigurePolling(request.Polling ??
                            throw new IOException("The polling configuration is required.")),
                        _ => throw new IOException("Unknown hardware transport command.")
                    };
                }
                catch (FanControlException error)
                {
                    reply = new HardwareReply(Error: error.Message, RecoverableError: true);
                }
                await ReplyAsync(output, reply, clock);
            }
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            try { await ReplyAsync(output, new HardwareReply(Error: exception.Message), clock); }
            catch (Exception outputError) when (outputError is IOException or TimeoutException or InvalidOperationException) { }
            return 1;
        }
    }

    private static void ReduceStartupWorkingSet()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        _ = EmptyWorkingSet(new IntPtr(-1));
    }

    [LibraryImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
    private static partial int EmptyWorkingSet(IntPtr process);

    private static async Task<HardwareRequest?> ReceiveAsync(StreamReader input, TimeProvider clock, LhmBackend? backend = null)
    {
        var epoch = backend?.PowerEpoch;
        var read = input.ReadLineAsync();
        while (true)
        {
            var started = clock.GetUtcNow();
            try
            {
                var line = await read.WaitAsync(WatchdogTimeout, clock);
                if (clock.GetUtcNow() - started >= WatchdogTimeout &&
                    backend?.PowerEpoch == epoch && backend?.Suspended != true)
                    throw new TimeoutException("The hardware host's service heartbeat expired.");
                return line is null ? null
                    : JsonSerializer.Deserialize(line, HardwareJson.Default.HardwareRequest)
                        ?? throw new IOException("An empty hardware transport command was received.");
            }
            catch (TimeoutException) when (backend?.PowerEpoch != epoch || backend?.Suspended == true)
            {
                // The power callback already restored outputs. Resume watching the same pending read.
                epoch = backend?.PowerEpoch;
            }
        }
    }

    private static Task ReplyAsync(TextWriter output, HardwareReply reply, TimeProvider clock) =>
        output.WriteLineAsync(JsonSerializer.Serialize(reply, HardwareJson.Default.HardwareReply))
            .WaitAsync(WatchdogTimeout, clock);
}
