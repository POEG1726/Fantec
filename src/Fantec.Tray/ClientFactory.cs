using Fantec.Client;
using Fantec.Contracts;

namespace Fantec.Tray;

internal static class ClientFactory
{
    public static IFantecClient Create()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--pipe");
        return index > 0 && index + 1 < args.Length ? new FantecClient(ClientKind.Tray, args[index + 1]) : new FantecClient(ClientKind.Tray);
    }
}
