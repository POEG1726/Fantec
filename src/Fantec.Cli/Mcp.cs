using System.Text.Json;
using Fantec.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Fantec.Cli;

internal static class Mcp
{
    private const string AccessKey = "Fantec.McpAllowWrites";
    private const int AccessDenied = -32000;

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
                + "Temperatures are in Celsius. Mutating tools require the service's MCP write permission.",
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
                        if (command.Mutates && (!context.Items.TryGetValue(AccessKey, out var allowed) || allowed is not true))
                            throw new FantecException(ErrorCode.WritesDisabled, "MCP write permission is disabled.");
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

        options.Filters.Message.IncomingFilters.Add(next => async (context, token) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest request)
            {
                try
                {
                    // Read live policy on every request, including protocol discovery and listing.
                    // The service checks the permission again when dispatching each tool operation.
                    var document = await client.GetDocumentAsync(token);
                    if (!document.Settings.McpEnabled)
                        throw new FantecException(ErrorCode.McpDisabled, "MCP is disabled in Fantec settings.");
                    context.Items[AccessKey] = document.Settings.McpAllowWrites;
                }
                catch (FantecException ex)
                {
                    await context.Server.SendMessageAsync(new JsonRpcError
                    {
                        Id = request.Id,
                        Error = new JsonRpcErrorDetail
                        {
                            Code = AccessDenied,
                            Message = $"{ex.Code}: {ex.Message}"
                        }
                    }, token);
                    return;
                }
            }
            await next(context, token);
        });

        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(ct);
    }

    private static CallToolResult ToolError(ErrorCode code, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"{code}: {message}" }]
    };
}
