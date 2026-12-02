using Fantec.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Fantec.App;

public partial class App : Application
{
    public static Window Window { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception);
    }

    private static void Crash(Exception? error)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fantec");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "app-crash.log"), $"{DateTimeOffset.Now:O}{Environment.NewLine}{error}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        var background = arguments.Contains("--background");      // the tray at sign-in: load everything, show nothing
        if (!arguments.Contains("--demo"))
        {
            var main = AppInstance.FindOrRegisterForKey("main");
            if (!main.IsCurrent)
            {
                if (!background) await main.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                Environment.Exit(0);
            }
            main.Activated += (_, _) => Window.DispatcherQueue.TryEnqueue(((MainWindow)Window).BringToFront);
        }
        Window = new MainWindow(ClientFactory.Create());
        if (background) ((MainWindow)Window).StartInBackground();
        else Window.Activate();
    }
}
