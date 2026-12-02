using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Fantec.Client;

public enum ServiceStartResult { Started, AlreadyRunning, NotInstalled, Denied, Failed }

public static partial class LocalService
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceStartAndQueryStatus = 0x0010 | 0x0004;
    private const int AccessDenied = 5;
    private const int ServiceAlreadyRunning = 1056;
    private const int ServiceDoesNotExist = 1060;
    private const int ServiceCannotAcceptControl = 1061;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Requests startup of the installed Fantec service without elevation.</summary>
    /// <remarks>Call on a background thread. A pending stop can take up to ten seconds.
    /// Started means Windows accepted the request. The caller should still connect to the service pipe.</remarks>
    public static ServiceStartResult TryStart() => TryStart(Open, TimeProvider.System, Thread.Sleep);

    internal static ServiceStartResult TryStart(Func<ILocalService> open, TimeProvider clock, Action<TimeSpan> sleep)
    {
        try
        {
            using var service = open();
            var state = service.QueryState();
            var began = clock.GetTimestamp();
            while (true)
            {
                if (state == LocalServiceState.Stopped)
                {
                    var error = service.Start();
                    if (error == 0) return ServiceStartResult.Started;
                    if (error is not (ServiceAlreadyRunning or ServiceCannotAcceptControl)) return FromError(error);

                    // Another process may have started or stopped the service after the query.
                    state = service.QueryState();
                    if (error == ServiceAlreadyRunning && state != LocalServiceState.StopPending)
                        return ServiceStartResult.AlreadyRunning;
                    if (state == LocalServiceState.Stopped) return ServiceStartResult.Failed;
                    continue;
                }
                if (state != LocalServiceState.StopPending)
                    return state is LocalServiceState.Running or LocalServiceState.StartPending or LocalServiceState.Paused
                        or LocalServiceState.PausePending or LocalServiceState.ContinuePending
                        ? ServiceStartResult.AlreadyRunning : ServiceStartResult.Failed;

                var remaining = StopTimeout - clock.GetElapsedTime(began);
                if (remaining <= TimeSpan.Zero) return ServiceStartResult.Failed;
                sleep(remaining < PollInterval ? remaining : PollInterval);
                state = service.QueryState();
            }
        }
        catch (Win32Exception ex) { return FromError(ex.NativeErrorCode); }
        catch (Exception) { return ServiceStartResult.Failed; }
    }

    private static ServiceStartResult FromError(int error) => error switch
    {
        ServiceDoesNotExist => ServiceStartResult.NotInstalled,
        AccessDenied => ServiceStartResult.Denied,
        _ => ServiceStartResult.Failed
    };

    private static ILocalService Open()
    {
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var service = OpenService(manager, "Fantec", ServiceStartAndQueryStatus);
            if (service == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new ScmService(service);
        }
        finally { CloseServiceHandle(manager); }
    }

    private sealed class ScmService(nint service) : ILocalService
    {
        public LocalServiceState QueryState() => QueryServiceStatus(service, out var status) != 0
            ? status.CurrentState : throw new Win32Exception(Marshal.GetLastPInvokeError());

        public int Start() => StartService(service, 0, 0) != 0 ? 0 : Marshal.GetLastPInvokeError();

        public void Dispose() => CloseServiceHandle(service);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public LocalServiceState CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenSCManager(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int QueryServiceStatus(nint service, out ServiceStatus status);

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    private static partial int StartService(nint service, uint argumentCount, nint arguments);

    [LibraryImport("advapi32.dll")]
    private static partial int CloseServiceHandle(nint handle);
}

internal interface ILocalService : IDisposable
{
    LocalServiceState QueryState();
    int Start();
}

internal enum LocalServiceState : uint
{
    Stopped = 1, StartPending, StopPending, Running, ContinuePending, PausePending, Paused
}
