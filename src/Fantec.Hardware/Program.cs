using System.Text;
using System.Text.Json;
using Fantec.Hardware.Transport;

namespace Fantec.Hardware;

internal static class Program
{
    // One JSON request per line on stdin, one reply per line on stdout. End of input stops the host,
    // which hands every fan back to the firmware.
    private static int Main()
    {
        using var input = new StreamReader(Console.OpenStandardInput());
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(Console.Error);
        if (Receive(input) is not { Operation: "initialize", Polling: { } polling })
            return 2;

        using var backend = new LhmBackend(TimeProvider.System, polling);
        Reply(output, backend.Read());
        while (Receive(input) is { } request)
        {
            HardwareReply reply;
            try
            {
                reply = request.Operation switch
                {
                    "read" => backend.Read(request.Force, request.ForSnapshot, request.IncludeTelemetry),
                    "setDuty" => backend.SetDuty(request.FanId, request.Duty),
                    "restore" => backend.Restore(),
                    "configurePolling" when request.Polling is { } settings => backend.ConfigurePolling(settings),
                    _ => new HardwareReply(Error: $"Unknown hardware command '{request.Operation}'.")
                };
            }
            catch (Exception error)
            {
                reply = new HardwareReply(Error: error.Message);
            }
            Reply(output, reply);
        }
        return 0;
    }

    private static HardwareRequest? Receive(StreamReader input) =>
        input.ReadLine() is { } line ? JsonSerializer.Deserialize(line, HardwareJson.Default.HardwareRequest) : null;

    private static void Reply(TextWriter output, HardwareReply reply) =>
        output.WriteLine(JsonSerializer.Serialize(reply, HardwareJson.Default.HardwareReply));
}
