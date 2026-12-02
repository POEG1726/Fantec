param(
    [Parameter(Mandatory)]
    [ValidateSet('Prepare', 'Register', 'RemoveService', 'RemoveSettings', 'AddPath', 'RemovePath', 'Launch')]
    [string]$Action,
    [Parameter(Mandatory)]
    [string]$InstallDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$install = [IO.Path]::GetFullPath($InstallDirectory)
$expectedInstall = Join-Path $programFiles 'Fantec'
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Fantec'
$serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\Fantec'
$runKey = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run'
$productKey = 'Software\Fantec'
$serviceExe = Join-Path $install 'Fantec.Service.exe'
$trayExe = Join-Path $install 'Fantec.Tray.exe'

function Assert-PlainItem([IO.FileSystemInfo]$Item) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Fantec cannot manage a reparse point at '$($Item.FullName)'."
    }
}

function Assert-PlainTree([IO.FileSystemInfo]$Item) {
    Assert-PlainItem $Item
    if ($Item -is [IO.DirectoryInfo]) {
        foreach ($child in @(Get-ChildItem -LiteralPath $Item.FullName -Force)) {
            Assert-PlainTree $child
        }
    }
}

function Invoke-ServiceControl([string[]]$Arguments) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
    # Escape for the Windows argv parser, including the quotes inside the service image path.
    $info.Arguments = ($Arguments | ForEach-Object {
        '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
    }) -join ' '
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) {
            throw "Service control command '$($Arguments[0])' failed with exit code $($process.ExitCode)."
        }
    } finally {
        $process.Dispose()
    }
}

function Test-OwnedService {
    if (!(Test-Path -LiteralPath $serviceKey)) { return $false }
    $image = Get-ItemPropertyValue -LiteralPath $serviceKey -Name 'ImagePath'
    if ($image -notmatch '^"([^"]+)"(?:\s|$)' -or $Matches[1] -ine $serviceExe) {
        throw 'A service named Fantec points to a different installation. Its configuration was preserved.'
    }
    return $true
}

function Stop-OwnedService {
    if (!(Test-OwnedService)) { return }
    $service = Get-Service -Name Fantec
    try {
        if ($service.Status -eq 'StartPending') {
            $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(35))
        }
        if ($service.Status -notin @('Stopped', 'StopPending')) {
            Invoke-ServiceControl @('stop', 'Fantec')
        }
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(35))
    } finally {
        $service.Dispose()
    }
}

function Start-OwnedService {
    $service = Get-Service -Name Fantec
    try {
        if ($service.Status -notin @('Running', 'StartPending')) {
            $service.Start()
        }
        $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(35))
    } finally {
        $service.Dispose()
    }
}

function Stop-InstalledProcesses {
    $targets = @('Fantec.App', 'Fantec.Tray', 'Fantec.Service', 'Fantec.Hardware')
    foreach ($name in $targets) {
        foreach ($process in @(Get-Process -Name $name -ErrorAction SilentlyContinue)) {
            try {
                $path = $null
                try { $path = $process.MainModule.FileName } catch { continue }
                if (!$path -or ![IO.Path]::GetFullPath($path).StartsWith($install + '\', [StringComparison]::OrdinalIgnoreCase)) {
                    continue
                }
                if ($name -in @('Fantec.Service', 'Fantec.Hardware')) {
                    if (!$process.WaitForExit(12000)) {
                        throw "Close the running $name process and try again. The installer waits for it to restore fan control."
                    }
                } elseif (!$process.HasExited) {
                    if (!$process.CloseMainWindow() -or !$process.WaitForExit(2500)) {
                        if (!$process.HasExited) { $process.Kill() }
                        if (!$process.WaitForExit(5000)) { throw "The installed $name process could not be closed." }
                    }
                }
            } finally {
                $process.Dispose()
            }
        }
    }
}

function Set-DataPermissions([IO.FileSystemInfo]$Item) {
    Assert-PlainItem $Item
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $isDirectory = $Item -is [IO.DirectoryInfo]
    $acl = if ($isDirectory) { New-Object Security.AccessControl.DirectorySecurity } else {
        New-Object Security.AccessControl.FileSecurity
    }
    $acl.SetOwner($administrators)
    $acl.SetAccessRuleProtection($true, $false)
    $inheritance = if ($isDirectory) { 'ContainerInherit, ObjectInherit' } else { 'None' }
    foreach ($sid in @($administrators, $system)) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid, 'FullControl', $inheritance, 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Item.FullName -AclObject $acl
    if ($isDirectory) {
        foreach ($child in @(Get-ChildItem -LiteralPath $Item.FullName -Force)) {
            Set-DataPermissions $child
        }
    }
}

function Remove-DataTree([IO.FileSystemInfo]$Item) {
    Assert-PlainItem $Item
    if ($Item -is [IO.DirectoryInfo]) {
        foreach ($child in @(Get-ChildItem -LiteralPath $Item.FullName -Force)) {
            Remove-DataTree $child
        }
    }
    Remove-Item -LiteralPath $Item.FullName -Force
}

function Remove-TrayAutostart {
    $run = Get-ItemPropertyValue -LiteralPath $runKey -Name Fantec -ErrorAction SilentlyContinue
    if ($run -ieq ('"' + $trayExe + '" --autostart')) {
        Remove-ItemProperty -LiteralPath $runKey -Name Fantec
    }
}

function Add-NativeMethods {
    Add-Type @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Fantec.Setup
{
    public static class NativeMethods
    {
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint rights, bool inherit, uint process);
        [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, uint rights, out IntPtr token);
        [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token, int kind, out int value,
            int length, out int returned);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string service, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ChangeServiceConfig2(IntPtr service, int infoLevel, ref int enabled);
        [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(
            IntPtr window, uint message, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

        public static bool HasUnelevatedShell()
        {
            var window = GetShellWindow();
            uint processId;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out processId) == 0) return false;
            var process = OpenProcess(0x1000, false, processId);
            if (process == IntPtr.Zero) return false;
            try
            {
                IntPtr token;
                if (!OpenProcessToken(process, 0x8, out token)) return false;
                try
                {
                    int elevation, length;
                    return GetTokenInformation(token, 20, out elevation, 4, out length) && elevation == 0;
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }

        public static void NotifyEnvironmentChange()
        {
            UIntPtr result;
            SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "Environment", 2, 3000, out result);
        }

        public static void ClearDelayedStart()
        {
            var manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
            if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var service = OpenService(manager, "Fantec", 2); // SERVICE_CHANGE_CONFIG
                if (service == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    int enabled = 0;
                    if (!ChangeServiceConfig2(service, 3, ref enabled)) // SERVICE_CONFIG_DELAYED_AUTO_START_INFO
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { CloseServiceHandle(service); }
            }
            finally { CloseServiceHandle(manager); }
        }
    }
}
'@
}

function Update-MachinePath([bool]$Add) {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
    try {
        $product = $root.CreateSubKey($productKey)
        $environment = $root.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment', $true)
        try {
            $options = [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames
            $current = $environment.GetValue('Path', $null, $options)
            $owned = $product.GetValue('PathEntry', $null, $options)
            $entries = [Collections.Generic.List[string]]::new()
            if ($null -ne $current) {
                if ($current -isnot [string]) { throw 'The machine PATH is not a string.' }
                $entries.AddRange($current.Split([char]';'))
            }
            $changed = $false
            if ($Add) {
                $present = $false
                foreach ($entry in $entries) {
                    $expanded = [Environment]::ExpandEnvironmentVariables($entry.Trim().Trim('"')).TrimEnd('\')
                    if ($expanded -ieq $install) { $present = $true; break }
                }
                if (!$present) {
                    $entries.Add($install)
                    $changed = $true
                }
            } elseif ($owned -ieq $install) {
                for ($i = $entries.Count - 1; $i -ge 0; $i--) {
                    if ($entries[$i] -ieq $owned) {
                        $entries.RemoveAt($i)
                        $changed = $true
                        break
                    }
                }
            }
            if ($changed) {
                $kind = if ($null -eq $current) { 'ExpandString' } else { $environment.GetValueKind('Path') }
                $environment.SetValue('Path', [string]::Join(';', $entries), $kind)
                if ($Add) { $product.SetValue('PathEntry', $install, 'String') }
                Add-NativeMethods
                [Fantec.Setup.NativeMethods]::NotifyEnvironmentChange()
            }
            if (!$Add) { $product.DeleteValue('PathEntry', $false) }
        } finally {
            $environment.Dispose()
            $product.Dispose()
        }
    } finally {
        $root.Dispose()
    }
}

try {
    if (![Environment]::Is64BitProcess -or $install -ine $expectedInstall) {
        throw "Expected the native 64-bit Windows process and installation directory '$expectedInstall'."
    }
    if (Test-Path -LiteralPath $install) { Assert-PlainItem (Get-Item -LiteralPath $install -Force) }

    switch ($Action) {
        'Prepare' {
            if (Test-Path -LiteralPath $install) { Assert-PlainTree (Get-Item -LiteralPath $install -Force) }
            Stop-OwnedService
            Stop-InstalledProcesses
        }
        'Register' {
            if (!(Test-Path -LiteralPath $data)) { New-Item -ItemType Directory -Path $data | Out-Null }
            $directory = Get-Item -LiteralPath $data -Force
            if ($directory -isnot [IO.DirectoryInfo]) { throw 'The Fantec settings path must be a directory.' }
            Set-DataPermissions $directory
            $verb = if (Test-OwnedService) { 'config' } else { 'create' }
            $image = '"' + $serviceExe + '" --service --hardware --user-sid S-1-5-4'
            Invoke-ServiceControl @($verb, 'Fantec', 'type=', 'own', 'start=', 'auto', 'obj=', 'LocalSystem',
                'displayname=', 'Fantec fan control', 'binpath=', $image)
            Add-NativeMethods
            [Fantec.Setup.NativeMethods]::ClearDelayedStart()
            Invoke-ServiceControl @('description', 'Fantec', 'Controls fans and publishes live sensor readings.')
            Invoke-ServiceControl @('failure', 'Fantec', 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/30000')
            Invoke-ServiceControl @('failureflag', 'Fantec', '1')
            Set-ItemProperty -LiteralPath $runKey -Name Fantec -Value ('"' + $trayExe + '" --autostart') -Type String
            $startAttempt = [DateTime]::UtcNow
            try {
                Start-OwnedService
            } catch {
                Write-Warning "The Fantec service could not start. $($_.Exception.GetBaseException().Message)"
                $serviceLog = Join-Path $data 'service-error.log'
                $log = Get-Item -LiteralPath $serviceLog -ErrorAction SilentlyContinue
                if ($log -and $log.LastWriteTimeUtc -ge $startAttempt) {
                    $entry = Get-Content -LiteralPath $serviceLog -Tail 100 -ErrorAction SilentlyContinue |
                        Select-String '^\d{4}-\d{2}-\d{2}T' | Select-Object -Last 1
                    if ($entry) { Write-Warning $entry.Line }
                }
                Write-Warning "Fantec logs service errors in '$serviceLog'."
                exit 2
            }
        }
        'RemoveService' {
            if (Test-OwnedService) {
                Stop-OwnedService
                Invoke-ServiceControl @('delete', 'Fantec')
            }
            Remove-TrayAutostart
        }
        'RemoveSettings' {
            if (Test-Path -LiteralPath $data) {
                $directory = Get-Item -LiteralPath $data -Force
                if ($directory -isnot [IO.DirectoryInfo]) { throw 'The Fantec settings path must be a directory.' }
                Set-DataPermissions $directory
                Remove-DataTree $directory
            }
        }
        'AddPath' { Update-MachinePath $true }
        'RemovePath' { Update-MachinePath $false }
        'Launch' {
            Add-NativeMethods
            if (![Fantec.Setup.NativeMethods]::HasUnelevatedShell()) {
                throw 'An unelevated Windows desktop shell was not found.'
            }
            $shell = New-Object -ComObject Shell.Application
            $window = 0
            $desktop = $shell.Windows().FindWindowSW(0, $null, 8, [ref]$window, 1)
            if ($null -eq $desktop) { throw 'The Windows desktop could not be opened.' }
            $desktop.Document.Application.ShellExecute((Join-Path $install 'Fantec.App.exe'), '', $install, 'open', 1)
        }
    }
    exit 0
} catch {
    Write-Error -ErrorAction Continue $_.Exception.Message
    # A silent install shows no details, so keep the reason where it can be found afterwards.
    if (Test-Path -LiteralPath $data -PathType Container) {
        try { Add-Content -LiteralPath (Join-Path $data 'setup-error.log') -Value "$([DateTime]::UtcNow.ToString('o')) ${Action}: $($_.Exception.Message)" } catch { }
    }
    exit 1
}
