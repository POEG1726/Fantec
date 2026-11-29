using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Fantec.Contracts;
using Fantec.Core;
using Fantec.Hardware.Transport;

[assembly: SupportedOSPlatform("windows")]

namespace Fantec.Service;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var options = ServiceOptions.Parse(args);
            if (options.Help)
            {
                Console.WriteLine("Fantec.Service [--simulate | --hardware] [--demo] [--pipe NAME] [--data-dir PATH] [--fast FACTOR] [--service] [--user-sid SID]");
                return 0;
            }
            if (options.WindowsService)
            {
                using var service = new WindowsService(options);
                ServiceBase.Run(service);
            }
            else
            {
                using var host = new ServiceHost(options);
                using var power = PowerNotifications.Register(host.SetSuspended);
                ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; host.Stop(); };
                EventHandler exiting = (_, _) => host.EmergencyRestore();
                Console.CancelKeyPress += cancel;
                AppDomain.CurrentDomain.ProcessExit += exiting;
                try { await host.RunAsync().ConfigureAwait(false); }
                finally
                {
                    Console.CancelKeyPress -= cancel;
                    AppDomain.CurrentDomain.ProcessExit -= exiting;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private sealed class WindowsService : ServiceBase
    {
        private readonly ServiceOptions options;
        private ServiceHost? host;
        private Task? run;

        public WindowsService(ServiceOptions options)
        {
            this.options = options;
            ServiceName = "Fantec";
            CanStop = true;
            CanShutdown = true;
            CanHandlePowerEvent = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            host = new ServiceHost(options);
            run = host.RunAsync();
            if (run.IsCompleted) run.GetAwaiter().GetResult();
            _ = run.ContinueWith(_ => Stop(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        protected override void OnStop() => StopHost();
        protected override void OnShutdown() => StopHost();

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            if (powerStatus == PowerBroadcastStatus.Suspend) host?.SetSuspended(true);
            else if (powerStatus is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend) host?.SetSuspended(false);
            return true;
        }

        private void StopHost()
        {
            var current = Interlocked.Exchange(ref host, null);
            if (current is null) return;
            using (current)
            {
                current.Stop();
                run?.GetAwaiter().GetResult();
            }
        }
    }
}

internal sealed record ServiceOptions(string DataDirectory, string PipeName, bool Hardware, bool Demo,
    double Speed, bool WindowsService, SecurityIdentifier? UserSid, bool Help)
{
    public static ServiceOptions Parse(string[] args)
    {
        string? data = null;
        var pipe = "fantec-v1";
        var speed = 1d;
        var hardware = false;
        var simulator = false;
        var demo = false;
        var service = false;
        var help = false;
        SecurityIdentifier? sid = null;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {args[i - 1]}.");
            switch (args[i])
            {
                case "--data-dir": data = Next(); break;
                case "--pipe": pipe = Next(); break;
                case "--hardware": hardware = true; break;
                case "--simulate": simulator = true; break;
                case "--demo": demo = true; break;
                case "--service": service = true; break;
                case "--user-sid": sid = new SecurityIdentifier(Next()); break;
                case "--help" or "-h": help = true; break;
                case "--fast":
                    if (!double.TryParse(Next(), System.Globalization.CultureInfo.InvariantCulture, out speed)
                        || !double.IsFinite(speed) || speed is <= 0 or > 100)
                        throw new ArgumentException("--fast must be greater than 0 and at most 100.");
                    break;
                default: throw new ArgumentException($"Unknown option '{args[i]}'.");
            }
        }
        if (hardware && (simulator || demo || speed != 1))
            throw new ArgumentException("--hardware cannot be combined with simulator settings.");
        if (string.IsNullOrWhiteSpace(pipe) || pipe.IndexOfAny(['\\', '/', ':']) >= 0)
            throw new ArgumentException("Invalid pipe name.");
        var folder = service ? Environment.SpecialFolder.CommonApplicationData : Environment.SpecialFolder.LocalApplicationData;
        return new ServiceOptions(Path.GetFullPath(data ?? Path.Combine(Environment.GetFolderPath(folder), "Fantec")),
            pipe, hardware, demo, speed, service, sid, help);
    }
}

internal sealed class SimulationClock(TimeProvider source, double speed) : TimeProvider
{
    private readonly long start = source.GetTimestamp();
    private readonly DateTimeOffset epoch = source.GetUtcNow();
    public override DateTimeOffset GetUtcNow() => epoch + Scale(source.GetElapsedTime(start));
    public override TimeZoneInfo LocalTimeZone => source.LocalTimeZone;
    private TimeSpan Scale(TimeSpan value) => TimeSpan.FromTicks((long)(value.Ticks * speed));
}
