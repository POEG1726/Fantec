using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Fantec.Service;

internal sealed partial class PowerNotifications : IDisposable
{
    private readonly GCHandle handle;
    private readonly nint registration;

    private unsafe PowerNotifications(Action<bool> change)
    {
        handle = GCHandle.Alloc(change);
        var parameters = new Subscription { Callback = &Callback, Context = GCHandle.ToIntPtr(handle) };
        if (PowerRegisterSuspendResumeNotification(2, ref parameters, out registration) != 0)
        {
            handle.Free();
            throw new InvalidOperationException("Could not register suspend/resume notifications.");
        }
    }

    public static PowerNotifications Register(Action<bool> change) => new(change);

    public void Dispose()
    {
        if (PowerUnregisterSuspendResumeNotification(registration) == 0) handle.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Callback(nint context, uint type, nint setting)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is not Action<bool> change) return 0;
            if (type == 4) change(true);
            else if (type is 7 or 18) change(false);
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        return 0;
    }

    private unsafe struct Subscription
    {
        public delegate* unmanaged[Stdcall]<nint, uint, nint, uint> Callback;
        public nint Context;
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerRegisterSuspendResumeNotification(uint flags, ref Subscription recipient, out nint registration);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerUnregisterSuspendResumeNotification(nint registration);
}
