using System.Runtime.InteropServices;

namespace Fantec.Hardware;

internal static partial class WindowsBootIdentity
{
    public static string Get()
    {
        // SystemBootEnvironmentInformation returns a GUID shared by all processes in this boot.
        const uint bootEnvironmentInformation = 90;
        var status = NtQuerySystemInformation(bootEnvironmentInformation, out var boot,
            (uint)Marshal.SizeOf<BootEnvironment>(), out var length);
        if (status != 0 || length < 16 || boot.Identifier == Guid.Empty)
            throw new IOException($"Windows could not identify the active boot (NTSTATUS 0x{status:X8}).");
        return boot.Identifier.ToString("N");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BootEnvironment
    {
        public Guid Identifier;
        public int FirmwareType;
        public ulong BootFlags;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(uint informationClass, out BootEnvironment result,
        uint capacity, out uint length);
}
