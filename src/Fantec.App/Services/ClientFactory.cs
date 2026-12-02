using System.Diagnostics;
using Fantec.Client;
using Fantec.Contracts;

namespace Fantec.App;

public static class ClientFactory
{
    /// <summary>False for the demo and for "--pipe": those do not use the installed Windows service.</summary>
    public static bool UsesInstalledService => !Environment.GetCommandLineArgs().Any(a => a is "--demo" or "--pipe");

    /// <summary>"--demo" runs a private simulated service that ends with the app; "--pipe name" connects to another service.</summary>
    public static IFantecClient Create()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--demo"))
        {
            var pipe = $"fantec-demo-{Environment.ProcessId}";
            StartDemo(pipe);
            return new FantecClient(ClientKind.Ui, pipe);
        }
        var index = Array.IndexOf(args, "--pipe");
        return index > 0 && index + 1 < args.Length ? new FantecClient(ClientKind.Ui, args[index + 1]) : new FantecClient();
    }

    private static void StartDemo(string pipe)
    {
        var service = Path.Combine(AppContext.BaseDirectory, "Fantec.Service.exe");
        if (!File.Exists(service)) return;      // the window then shows that it is not connected
        var data = Path.Combine(Path.GetTempPath(), pipe);
        var start = new ProcessStartInfo(service) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var arg in new[] { "--demo", "--simulate", "--pipe", pipe, "--data-dir", data }) start.ArgumentList.Add(arg);
        var process = Process.Start(start);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                process?.Kill();
                process?.WaitForExit(2000);
                Directory.Delete(data, true);
            }
            catch (Exception) { }      // only temporary demo data is at stake
        };
    }
}
