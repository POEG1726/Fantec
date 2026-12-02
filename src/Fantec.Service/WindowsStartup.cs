using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Win32;

namespace Fantec.Service;

internal interface IWindowsStartup
{
    void SetServiceAutostart(bool enabled);
    void SetTrayAutostart(bool enabled);
}

internal sealed class StartupReconciler(IWindowsStartup startup, Action<string> warn)
{
    private readonly Channel<bool> changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private bool? requested;

    public static bool AppliesTo(ServiceOptions options) => options.WindowsService && options.Hardware && !options.Demo;

    // Called serially by the host. Windows configuration and warnings run on the worker.
    public void Update(bool enabled)
    {
        if (requested == enabled) return;
        requested = enabled;
        changes.Writer.TryWrite(enabled);
    }

    public Task RunInBackground() => Task.Run(async () =>
    {
        await foreach (var enabled in changes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Apply(startup.SetServiceAutostart, enabled, "service startup");
            Apply(startup.SetTrayAutostart, enabled, "tray startup");
        }
    });

    public void Complete() => changes.Writer.TryComplete();

    private void Apply(Action<bool> configure, bool enabled, string component)
    {
        try { configure(enabled); }
        catch (Exception error)
        {
            try { warn($"Could not update Fantec {component}. {error.Message}"); }
            catch (Exception) { /* Startup warnings must not interrupt reconciliation. */ }
        }
    }
}

internal sealed partial class WindowsStartup(string installationDirectory) : IWindowsStartup
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceNoChange = uint.MaxValue;
    private const uint ServiceAutoStart = 2;
    private const uint ServiceDemandStart = 3;
    private const uint DelayedAutoStartInfo = 3;
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Fantec";

    public void SetServiceAutostart(bool enabled)
    {
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var service = OpenService(manager, "Fantec", ServiceChangeConfig);
            if (service == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                if (ChangeServiceConfig(service, ServiceNoChange, enabled ? ServiceAutoStart : ServiceDemandStart,
                        ServiceNoChange, 0, 0, 0, 0, 0, 0, 0) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                var delayed = 0;
                if (ChangeServiceConfig2(service, DelayedAutoStartInfo, ref delayed) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public void SetTrayAutostart(bool enabled)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var run = enabled ? machine.CreateSubKey(RunKeyPath) : machine.OpenSubKey(RunKeyPath, writable: true);
        if (run is null) return;

        var command = TrayCommand(installationDirectory);
        var existing = run.GetValue(RunValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        // GetValue can return its default for an unsupported registry type.
        if (existing is null && run.GetValueNames().Contains(RunValueName, StringComparer.OrdinalIgnoreCase))
            existing = new object();
        switch (GetRunChange(existing, command, enabled))
        {
            case RunChange.Add: run.SetValue(RunValueName, command, RegistryValueKind.String); break;
            case RunChange.Remove: run.DeleteValue(RunValueName, throwOnMissingValue: false); break;
            case RunChange.Conflict: throw new InvalidOperationException("The Windows Run entry named Fantec belongs to another command.");
        }
    }

    internal static string TrayCommand(string installationDirectory) => $"\"{Path.Combine(installationDirectory, "Fantec.Tray.exe")}\" --autostart";

    internal static RunChange GetRunChange(object? existing, string command, bool enabled)
    {
        if (existing is null) return enabled ? RunChange.Add : RunChange.None;
        if (existing is string value && string.Equals(value, command, StringComparison.Ordinal))
            return enabled ? RunChange.None : RunChange.Remove;
        return enabled ? RunChange.Conflict : RunChange.None;
    }

    internal enum RunChange { None, Add, Remove, Conflict }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenSCManager(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", SetLastError = true)]
    private static partial int ChangeServiceConfig(nint service, uint serviceType, uint startType, uint errorControl,
        nint binaryPath, nint loadOrderGroup, nint tagId, nint dependencies, nint account, nint password, nint displayName);

    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    private static partial int ChangeServiceConfig2(nint service, uint infoLevel, ref int info);

    [LibraryImport("advapi32.dll")]
    private static partial int CloseServiceHandle(nint handle);
}
