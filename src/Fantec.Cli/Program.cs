using System.Diagnostics;
using System.Text.Json;
using Fantec.Client;
using Fantec.Contracts;

namespace Fantec.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        var json = args.TakeWhile(s => s != "--").Contains("--json");
        try
        {
            await RunAsync(args, json, cancel.Token);
            return 0;
        }
        catch (FantecException ex)
        {
            PrintError(ex.Code, ex.Message, json);
            return ex.Code == ErrorCode.Invalid ? 2 : 1;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            PrintError(ErrorCode.Invalid, ex.Message, json);
            return 2;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static async Task RunAsync(string[] args, bool json, CancellationToken ct)
    {
        var pipe = "fantec-v1";
        var customPipe = false;
        var minimized = false;
        var window = false;
        var serviceClient = false;
        var overwrite = false;
        var options = true;
        List<string> words = [];
        for (var i = 0; i < args.Length; i++)
        {
            if (options && args[i] == "--")
            {
                options = false;
                continue;
            }
            if (!options)
            {
                words.Add(args[i]);
                continue;
            }
            switch (args[i])
            {
                case "--pipe":
                    if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]))
                        throw new FantecException(ErrorCode.Invalid, "--pipe requires a pipe name.");
                    pipe = args[i];
                    customPipe = true;
                    break;
                case "--json": break;
                case "-w" or "--window": window = true; break;
                case "-m" or "--minimized": minimized = true; break;
                case "-sc" or "--service-client": serviceClient = true; break;
                case "--overwrite": overwrite = true; break;
                default: words.Add(args[i]); break;
            }
        }

        if (window && minimized)
            throw new FantecException(ErrorCode.Invalid, "Choose either --window or --minimized.");
        if (words.Count == 0 && serviceClient && !window && !minimized)
            words.Add("get-snapshot");
        if (words.Count == 0 && !window && !minimized || words is ["help" or "-h" or "--help"])
        {
            PrintHelp();
            return;
        }
        if (words is ["mcp"])
        {
            if (window || minimized || overwrite)
                throw new FantecException(ErrorCode.Invalid, "Usage: fantec [--pipe name] mcp");
            await using var mcp = new FantecClient(ClientKind.Mcp, pipe);
            await Mcp.RunAsync(mcp, ct);
            return;
        }
        if (words.Count > 0)
        {
            var name = words[0] switch
            {
                "document" => "get-document",
                "snapshot" or "status" => "get-snapshot",
                "history" => "get-history",
                "events" => "get-events",
                "bios-targets" => "get-bios-targets",
                "-r" or "--refresh" => "refresh-sensors",
                "-e" or "--exit" => "shutdown",
                "-c" or "--config" => await ResolveConfigurationCommandAsync(words, ct),
                _ => words[0]
            };
            var command = Commands.All.FirstOrDefault(item => item.Name == name || item.Method == name)
                ?? throw new FantecException(ErrorCode.NotFound, $"Unknown command {name}. Use fantec --help.");
            if (overwrite)
            {
                if (command.Name != "save-slot" || words.Count != 2)
                    throw new FantecException(ErrorCode.Invalid, "--overwrite is for save-slot <index>.");
                words.Add("true");
            }

            var parameters = await Arguments.FromCommandLineAsync(command, words.Skip(1).ToArray(), ct);
            parameters.Validate(command);
            await using var client = new FantecClient(ClientKind.Cli, pipe);
            var result = await command.Run(client, parameters, ct);
            if (json)
            {
                Console.WriteLine(result.GetRawText());
            }
            else
            {
                var fans = command.Method == "getSnapshot" ? (await client.GetDocumentAsync(ct)).Fans : [];
                Console.WriteLine(HumanOutput.Format(result, command, fans));
            }
        }
        if (window || minimized)
        {
            LaunchApp(window, serviceClient, customPipe ? pipe : null);
            if (words.Count == 0) Console.WriteLine(json ? "{\"launched\":true}" : "Fantec opened.");
        }
    }

    private static async Task<string> ResolveConfigurationCommandAsync(IReadOnlyList<string> words, CancellationToken ct)
    {
        if (words.Count != 2)
            throw new FantecException(ErrorCode.Invalid, "Usage: fantec --config <config.json>");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(words[1], ct));
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new FantecException(ErrorCode.Invalid, "A configuration file must contain a JSON object.");
        return json.RootElement.EnumerateObject().Any(property =>
            property.Name.Equals("Main", StringComparison.OrdinalIgnoreCase)
            || property.Name.Equals("FanCurves", StringComparison.OrdinalIgnoreCase)
            || property.Name.Equals("Controls", StringComparison.OrdinalIgnoreCase))
            ? "import-fan-control" : "import-file";
    }

    private static void LaunchApp(bool window, bool serviceClient, string? customPipe)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fantec.App.exe");
        if (!File.Exists(path))
            throw new FantecException(ErrorCode.NotFound, $"Fantec.App.exe was not found beside the CLI at {path}.");

        var options = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
            WindowStyle = window ? ProcessWindowStyle.Normal : ProcessWindowStyle.Minimized
        };
        options.ArgumentList.Add(window ? "--window" : "--minimized");
        if (serviceClient) options.ArgumentList.Add("--service-client");
        if (customPipe is not null)
        {
            options.ArgumentList.Add("--pipe");
            options.ArgumentList.Add(customPipe);
        }
        using var process = Process.Start(options)
            ?? throw new FantecException(ErrorCode.Internal, "Fantec.App.exe could not be started.");
    }

    private static void PrintError(ErrorCode code, string message, bool json) =>
        Console.Error.WriteLine(json
            ? JsonSerializer.Serialize(new PipeError(code, message), FantecJsonContext.Type<PipeError>())
            : $"{code}: {message}");

    private static void PrintHelp()
    {
        Console.WriteLine("Usage: fantec [--pipe name] [--json] <command> [arguments]");
        foreach (var command in Commands.All)
            Console.WriteLine($"  {command.Usage,-56} {command.Description}");
        Console.WriteLine("""
          mcp                                                      Run the MCP stdio server.
          -c, --config <file.json>                                  Load a configuration.
          -w, --window                                              Open the desktop app.
          -m, --minimized                                           Open the desktop app minimized.
          -r, --refresh                                             Refresh sensors.
          -e, --exit                                                Stop the service.
          -sc, --service-client                                     Connect to the service and show status.
        """);
    }
}
