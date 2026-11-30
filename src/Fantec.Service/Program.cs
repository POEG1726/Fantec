using System.Diagnostics;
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
        ServiceOptions? options = null;
        try
        {
            options = ServiceOptions.Parse(args);
            if (options.Help)
            {
                Console.WriteLine("Fantec.Service [--simulate | --hardware] [--demo] [--pipe NAME] [--data-dir PATH] [--fast FACTOR] [--service] [--user-sid SID]");
                return 0;
            }
            return options.WindowsService ? RunService(options) : await RunConsoleAsync(options).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (options is not null) ServiceErrorLog.Write(options.DataDirectory, ex);
            else Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunService(ServiceOptions options)
    {
        using var service = new WindowsService(options);
        try { ServiceBase.Run(service); }
        catch when (service.ExitCode != 0) { return service.ExitCode; }
        return service.ExitCode;
    }

    internal static async Task<int> RunConsoleAsync(ServiceOptions options, IControlBackend? simulationBackend = null)
    {
        using var host = new ServiceHost(options, simulationBackend);
        using var power = PowerNotifications.Register(host.SetSuspended);
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; host.Stop(); };
        EventHandler exiting = (_, _) => host.EmergencyRestore();
        Console.CancelKeyPress += cancel;
        AppDomain.CurrentDomain.ProcessExit += exiting;
        try
        {
            try { await host.RunAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                ServiceErrorLog.Write(options.DataDirectory, ex);
                return 1;
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            AppDomain.CurrentDomain.ProcessExit -= exiting;
        }
        return 0;
    }

    private sealed class WindowsService : ServiceBase
    {
        private readonly ServiceOptions options;
        private readonly TaskCompletionSource stopPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int pipeStopRequested;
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
            try
            {
                var startup = StartupReconciler.AppliesTo(options)
                    ? new StartupReconciler(new WindowsStartup(AppContext.BaseDirectory), ReportWarning) : null;
                host = new ServiceHost(options, startup: startup, requestWindowsStop: RequestPipeStop);
                run = host.RunAsync();
                if (run.IsCompleted) run.GetAwaiter().GetResult();
                _ = ObserveAsync(run);
            }
            catch (Exception ex)
            {
                RecordFailure(ex);
                CloseHost(waitForRun: false);
                throw;
            }
        }

        private async Task ObserveAsync(Task running)
        {
            try { await running.ConfigureAwait(false); }
            catch (Exception ex)
            {
                RecordFailure(ex);
                if (CloseHost(waitForRun: false))
                {
                    // A runtime fault can arrive before SCM reports RUNNING. Terminate after cleanup
                    // so SCM sees the failure regardless of which startup status it last received.
                    Environment.Exit(ExitCode);
                }
                return;
            }
            if (Volatile.Read(ref host) is not null) Stop();
        }

        private Task RequestPipeStop()
        {
            if (Interlocked.Exchange(ref pipeStopRequested, 1) == 0)
                _ = Task.Run(() =>
                {
                    try
                    {
                        // The pipe can accept a request during OnStart. Let ServiceBase publish RUNNING before Stop.
                        if (!stopPending.Task.IsCompleted)
                        {
                            using var controller = new ServiceController(ServiceName);
                            if (controller.Status == ServiceControllerStatus.StartPending)
                                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                            Stop();
                        }
                    }
                    catch (Exception error) { ReportWarning($"Could not prepare the Fantec service stop. {error.Message}"); }
                    finally { stopPending.TrySetResult(); }
                });
            return stopPending.Task;
        }

        protected override void OnStop()
        {
            // ServiceBase has reported STOP_PENDING. Let the pipe send its reply before ending the host.
            stopPending.TrySetResult();
            CloseHost(waitForRun: true, requestStop: Volatile.Read(ref pipeStopRequested) == 0);
        }

        protected override void OnShutdown() => CloseHost(waitForRun: true);

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            if (powerStatus == PowerBroadcastStatus.Suspend) host?.SetSuspended(true);
            else if (powerStatus is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend) host?.SetSuspended(false);
            return true;
        }

        private bool CloseHost(bool waitForRun, bool requestStop = true)
        {
            var current = Interlocked.Exchange(ref host, null);
            if (current is null) return false;
            try
            {
                if (requestStop) current.Stop();
                if (waitForRun) run?.GetAwaiter().GetResult();
            }
            catch (Exception ex) { RecordFailure(ex); }
            finally
            {
                try { current.Dispose(); }
                catch (Exception ex) { ServiceErrorLog.Write(options.DataDirectory, ex); ExitCode = 1; }
            }
            return true;
        }

        private int failureReported;

        private void ReportWarning(string message)
        {
            try { System.Diagnostics.EventLog.WriteEntry("Application", message, EventLogEntryType.Warning); }
            catch (Exception) { ServiceErrorLog.Write(options.DataDirectory, new InvalidOperationException($"Warning: {message}")); }
        }

        private void RecordFailure(Exception error)
        {
            ExitCode = 1;
            if (Interlocked.Exchange(ref failureReported, 1) == 0)
                ServiceErrorLog.Write(options.DataDirectory, error);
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
