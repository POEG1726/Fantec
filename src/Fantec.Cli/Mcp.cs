using System.Text.Json;
using Fantec.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fantec.Cli;

internal static class Mcp
{
    public static async Task RunAsync(IFantecClient client, CancellationToken ct)
    {
        var commands = Commands.All.Where(command => command.ExposeInMcp).ToDictionary(command => command.Method);
        var tools = commands.Values.Select(command => new Tool
        {
            Name = command.Method,
            Description = command.Description,
            InputSchema = command.InputSchema(),
            Annotations = new ToolAnnotations { ReadOnlyHint = !command.Mutates, OpenWorldHint = false }
        }).ToArray();

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "fantec", Version = "0.1.0" },
            ServerInstructions = "Use getDocument for configuration IDs, getSnapshot for live temperatures and fans, "
                + "and getTelemetry for CPU and GPU power, clocks and load. "
                + "Temperatures are in Celsius.",
            Handlers =
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = tools }),
                CallToolHandler = async (context, token) =>
                {
                    var request = context.Params ?? throw new McpProtocolException("Missing tool request.", McpErrorCode.InvalidParams);
                    if (!commands.TryGetValue(request.Name, out var command))
                        throw new McpProtocolException($"Unknown tool {request.Name}.", McpErrorCode.InvalidParams);

                    try
                    {
                        var args = new Arguments(request.Arguments ?? new Dictionary<string, JsonElement>());
                        args.Validate(command);
                        var result = await command.Run(client, args, token);
                        return new CallToolResult
                        {
                            Content = [new TextContentBlock { Text = result.GetRawText() }],
                            StructuredContent = result.ValueKind == JsonValueKind.Object ? result : null
                        };
                    }
                    catch (FantecException ex)
                    {
                        return ToolError(ex.Code, ex.Message);
                    }
                    catch (JsonException ex)
                    {
                        return ToolError(ErrorCode.Invalid, ex.Message);
                    }
                }
            }
        };

        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(ct);
    }

    private static CallToolResult ToolError(ErrorCode code, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"{code}: {message}" }]
    };
}
