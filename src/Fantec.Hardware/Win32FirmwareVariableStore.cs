using System.ComponentModel;
using System.Runtime.InteropServices;
using Fantec.Bios;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Fantec.Hardware;

public sealed class Win32FirmwareVariableStore : IFirmwareVariableStore
{
    private const string FirmwareIdentityKey = @"HARDWARE\DESCRIPTION\System\BIOS";
    private static readonly string VariableGuid = $"{{{HwmSetupData.VariableGuid}}}";
    private static readonly object Gate = new();

    public Win32FirmwareVariableStore(bool hardwareEnabled)
    {
        if (!hardwareEnabled || !OperatingSystem.IsWindows() ||
            !Environment.GetCommandLineArgs().Contains("--hardware", StringComparer.Ordinal))
            throw new PlatformNotSupportedException("Firmware access requires --hardware on Windows.");
    }

    public FirmwareVariable Read()
    {
        lock (Gate)
        {
            MatchBoardAndBios();
            using var privilege = FirmwarePrivilege.Enable();
            return ReadVariable();
        }
    }

    public void Apply(FirmwareVariable before, FirmwareVariable after, string backupPath,
        Func<FirmwareWriteReview, bool> confirm)
    {
        lock (Gate)
        {
            MatchBoardAndBios();
            FirmwarePatch.Apply(Read, WriteVariable, before, after, backupPath, confirm);
        }
    }

    private static void MatchBoardAndBios()
    {
        using var key = Registry.LocalMachine.OpenSubKey(FirmwareIdentityKey, writable: false);
        var board = key?.GetValue("BaseBoardProduct") as string;
        var bios = key?.GetValue("BIOSVersion") as string;
        if (board is not (HwmSetupData.Board or "MPG B850M EDGE TI MAX WIFI (MS-7E92)") ||
            !string.Equals(bios, HwmSetupData.FirmwareVersion, StringComparison.Ordinal))
            throw new InvalidOperationException("The running board and full firmware version must match MS-7E92 E7E92AMSI.1A33.");
    }

    private static FirmwareVariable ReadVariable()
    {
        var data = new byte[HwmSetupData.Size];
        var length = GetFirmwareEnvironmentVariableExW(HwmSetupData.VariableName, VariableGuid, data,
            (uint)data.Length, out var attributes);
        if (length == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (length != data.Length)
            throw new InvalidDataException("The firmware variable has an unexpected length.");
        return new FirmwareVariable(data, attributes);
    }

    private static void WriteVariable(FirmwareVariable variable)
    {
        MatchBoardAndBios();
        using var privilege = FirmwarePrivilege.Enable();
        if (!SetFirmwareEnvironmentVariableExW(HwmSetupData.VariableName, VariableGuid, variable.Data,
                (uint)variable.Data.Length, variable.Attributes))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("Kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFirmwareEnvironmentVariableExW(string name, string guid, [Out] byte[] buffer,
        uint size, out uint attributes);

    [DllImport("Kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFirmwareEnvironmentVariableExW(string name, string guid, byte[] buffer,
        uint size, uint attributes);

    private sealed class FirmwarePrivilege : IDisposable
    {
        private const uint TokenAdjustPrivileges = 0x20;
        private const uint TokenQuery = 0x08;
        private const uint SePrivilegeEnabled = 0x02;
        private readonly SafeAccessTokenHandle _token;
        private TokenPrivileges _previous;

        private FirmwarePrivilege(SafeAccessTokenHandle token, TokenPrivileges previous)
        {
            _token = token;
            _previous = previous;
        }

        public static FirmwarePrivilege Enable()
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!LookupPrivilegeValueW(null, "SeSystemEnvironmentPrivilege", out var luid))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var requested = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SePrivilegeEnabled };
                var ok = AdjustTokenPrivileges(token, false, ref requested, (uint)Marshal.SizeOf<TokenPrivileges>(),
                    out var previous, out _);
                var error = Marshal.GetLastWin32Error();
                if (!ok || error != 0)
                    throw new Win32Exception(error);
                return new FirmwarePrivilege(token, previous);
            }
            catch
            {
                token.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                if (_previous.Count != 0)
                    RestoreTokenPrivileges(_token, false, ref _previous, 0, 0, 0);
            }
            finally
            {
                _token.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint Count;
            public Luid Luid;
            public uint Attributes;
        }

        [DllImport("Kernel32.dll", ExactSpelling = true)]
        private static extern nint GetCurrentProcess();

        [DllImport("Advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

        [DllImport("Advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(string? system, string name, out Luid luid);

        [DllImport("Advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)]
            bool disableAll, ref TokenPrivileges requested, uint bufferLength, out TokenPrivileges previous,
            out uint returnLength);

        [DllImport("Advapi32.dll", EntryPoint = "AdjustTokenPrivileges", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RestoreTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)]
            bool disableAll, ref TokenPrivileges requested, uint bufferLength, nint previous, nint returnLength);
    }
}
