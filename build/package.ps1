#requires -Version 5.1

[CmdletBinding()]
param(
    [string]$Version = '0.1.0-beta.1',
    [string]$MakeNsis,
    [switch]$SkipInstaller
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-MakeNsis {
    if ($MakeNsis) {
        $tool = Get-Item -LiteralPath $MakeNsis -ErrorAction SilentlyContinue
        if ($tool -is [System.IO.FileInfo]) { return $tool.FullName }
        throw "MakeNSIS was not found at '$MakeNsis'."
    }

    $tool = Get-Command makensis.exe -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($tool) { return $tool.Source }

    foreach ($programFiles in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if ($programFiles) {
            $path = Join-Path $programFiles 'NSIS\makensis.exe'
            if (Test-Path -LiteralPath $path -PathType Leaf) { return $path }
        }
    }
    throw 'MakeNSIS was not found. Specify -MakeNsis <path> or use -SkipInstaller to build only the portable ZIP.'
}

function Remove-PackageDirectory([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    $prefix = $packageRoot + [System.IO.Path]::DirectorySeparatorChar
    if (!$item.PSIsContainer -or !$item.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove '$($item.FullName)' outside the package staging directory."
    }
    if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $item.FullName -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
        throw "Refusing to remove '$($item.FullName)' because it contains a reparse point."
    }
    Remove-Item -LiteralPath $item.FullName -Recurse -Force
}

function Copy-PublishOutput([string]$Source, [string]$Destination, [switch]$TrimAppSdk) {
    $excludedLanguages = @()
    if ($TrimAppSdk) {
        $excludedLanguages = @(Get-ChildItem -LiteralPath $Source -Directory | Where-Object {
            $_.Name -notin @('en-us', 'en-GB') -and
            $_.Name -match '^[a-z]{2,3}(-[a-z0-9]{2,8})+$' -and
            (Get-ChildItem -LiteralPath $_.FullName -File -Filter '*.mui' | Select-Object -First 1)
        } | Select-Object -ExpandProperty Name)
    }

    foreach ($file in Get-ChildItem -LiteralPath $Source -File -Recurse -Force) {
        if ($file.Extension -eq '.pdb') { continue }
        # The Native AOT app starts and connects to its demo service without the WinRT metadata.
        if ($TrimAppSdk -and $file.Extension -eq '.winmd') { continue }
        $relative = $file.FullName.Substring($Source.Length + 1)
        if (($relative -split '[\\/]', 2)[0] -in $excludedLanguages) { continue }

        $target = Join-Path $Destination $relative
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            $existingHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
            $sourceHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            if ($existingHash -ne $sourceHash) {
                throw "Conflicting publish output '$relative' in '$Source'. The binaries need separate dependency directories."
            }
            continue
        }
        [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($target))
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}

function Copy-RuntimeNotices([string]$Project) {
    $assetsFile = Join-Path $repoRoot "src\Fantec.$Project\obj\project.assets.json"
    $assets = Get-Content -LiteralPath $assetsFile -Raw | ConvertFrom-Json
    $packageFolders = $assets.packageFolders.PSObject.Properties.Name
    $packagePaths = @(
        foreach ($target in $assets.targets.PSObject.Properties | Where-Object { $_.Name -like '*/win-x64' }) {
            foreach ($library in $target.Value.PSObject.Properties) {
                if ($library.Value.type -ne 'package') { continue }
                $properties = $library.Value.PSObject.Properties.Name
                if ('runtime' -in $properties -or 'native' -in $properties -or $library.Name -like 'Microsoft.WindowsAppSDK.*') {
                    $assets.libraries.PSObject.Properties[$library.Name].Value.path
                }
            }
        }
        # Microsoft.NET.Sdk restores framework packs separately from regular runtime packages.
        foreach ($framework in $assets.project.frameworks.PSObject.Properties.Value) {
            $downloads = $framework.PSObject.Properties['downloadDependencies']
            if ($null -eq $downloads) { continue }
            foreach ($download in $downloads.Value) {
                if ($download.name -notlike 'Microsoft.NETCore.App.Runtime.*') { continue }
                $packageVersion = $download.version.TrimStart('[').Split(',')[0].TrimEnd(']')
                "$($download.name.ToLowerInvariant())/$packageVersion"
            }
        }
    )
    foreach ($packagePath in $packagePaths | Sort-Object -Unique) {
        foreach ($folder in $packageFolders) {
            $packageDirectory = Join-Path $folder $packagePath
            if (!(Test-Path -LiteralPath $packageDirectory -PathType Container)) { continue }
            $files = @(Get-ChildItem -LiteralPath $packageDirectory -File | Where-Object {
                $_.Name -match '^(license[s]?|eula|notice[s]?|third[._ -]?party[._ -]?notice[s]?|copying)([-_.].+)?$'
            })
            if ($files.Count) {
                $legalDirectory = Join-Path (Join-Path $staging 'licenses') $packagePath
                [void][System.IO.Directory]::CreateDirectory($legalDirectory)
                foreach ($file in $files) {
                    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $legalDirectory $file.Name)
                }
            }
            break
        }
    }
}

function Assert-NoLocalPaths([System.IO.FileInfo[]]$Files, [string]$Root) {
    if (-not ('Fantec.Build.PackagePathScanner' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'PackagePathScanner.cs')
    }
    $userProfile = [Environment]::GetFolderPath('UserProfile')
    if (!$userProfile) { throw 'Cannot determine the current user profile for the package path scan.' }
    $protectedRoots = @($repoRoot, $userProfile.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar))
    foreach ($file in $Files) {
        $encoding = [Fantec.Build.PackagePathScanner]::FindEncoding($file.FullName, $protectedRoots)
        if ($encoding) {
            $relative = $file.FullName.Substring($Root.Length + 1)
            throw "Local build path found in '$relative' ($encoding)."
        }
    }
}

function Invoke-Publish([string]$Project, [string[]]$Properties = @()) {
    $name = "Fantec.$Project"
    $projectFile = Join-Path $repoRoot "src\$name\$name.csproj"
    $output = Join-Path $scratch $Project
    $publishArgs = @(
        'publish', $projectFile, '--configuration', 'Release', '--runtime', 'win-x64',
        '--self-contained', 'true', '--output', $output, "-p:Version=$Version", '-p:NuGetAudit=false'
    ) + $Properties

    Write-Host "Publishing $name"
    & $dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "Publishing $name failed with exit code $LASTEXITCODE." }
    Copy-RuntimeNotices $Project
}

$versionPattern = '^(?<major>0|[1-9][0-9]*)\.(?<minor>0|[1-9][0-9]*)\.(?<patch>0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$'
if ($Version -notmatch $versionPattern) { throw "Invalid version '$Version'. Use a version such as 0.1.0-beta.1." }
$versionParts = @($Matches.major, $Matches.minor, $Matches.patch)
foreach ($part in $versionParts) {
    $parsed = [uint16]0
    if (![uint16]::TryParse($part, [ref]$parsed)) { throw "Version component '$part' is greater than 65535." }
}
$versionQuad = ($versionParts + '0') -join '.'

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$artifacts = Join-Path $repoRoot 'artifacts'
$packageRoot = Join-Path $artifacts 'package'
$target = Join-Path $packageRoot 'Fantec'
$scratch = Join-Path $packageRoot ('.publish-' + [guid]::NewGuid().ToString('N'))
$staging = Join-Path $scratch 'Fantec'
$zipName = "Fantec-$Version-portable.zip"
$zipPath = Join-Path $artifacts $zipName
$installerScript = Join-Path $PSScriptRoot 'installer.nsi'
$setupPath = Join-Path $artifacts "Fantec-$Version-setup.exe"
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    $dotnet = (Get-Command dotnet.exe -CommandType Application).Source
}

$makeNsisPath = $null
if (!$SkipInstaller) {
    $makeNsisPath = Resolve-MakeNsis
    if (!(Test-Path -LiteralPath $installerScript -PathType Leaf)) { throw "Missing installer script '$installerScript'." }
}
$notices = @('LICENSE', 'THIRD-PARTY-NOTICES.md')
foreach ($fileName in $notices) {
    if (!(Test-Path -LiteralPath (Join-Path $repoRoot $fileName) -PathType Leaf)) { throw "Missing $fileName." }
}

foreach ($directory in @($artifacts, $packageRoot)) {
    [void][System.IO.Directory]::CreateDirectory($directory)
    if ((Get-Item -LiteralPath $directory -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw "Package output directory '$directory' is a reparse point."
    }
}
[void][System.IO.Directory]::CreateDirectory($scratch)

$originalPath = $env:Path
Push-Location -LiteralPath $repoRoot
try {
    $vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (Test-Path -LiteralPath (Join-Path $vsInstaller 'vswhere.exe') -PathType Leaf) {
        $env:Path = $vsInstaller + [System.IO.Path]::PathSeparator + $env:Path
    }

    Invoke-Publish 'Service' @('-p:PublishAot=true')
    Invoke-Publish 'Cli' @('-p:PublishAot=true')
    Invoke-Publish 'Tray' @('-p:PublishAot=true')
    Invoke-Publish 'App' @('-p:PublishAot=true', '-p:Platform=x64', '-p:WindowsAppSDKSelfContained=true')
    Invoke-Publish 'Hardware'

    Copy-PublishOutput (Join-Path $scratch 'App') $staging -TrimAppSdk
    foreach ($project in @('Service', 'Cli', 'Tray')) {
        Copy-PublishOutput (Join-Path $scratch $project) $staging
    }
    Copy-PublishOutput (Join-Path $scratch 'Hardware') (Join-Path $staging 'Hardware')
    foreach ($fileName in $notices) {
        Copy-Item -LiteralPath (Join-Path $repoRoot $fileName) -Destination (Join-Path $staging $fileName)
    }
    foreach ($requiredFile in @('Fantec.App.exe', 'Fantec.Tray.exe', 'Fantec.Service.exe', 'fantec.exe',
            'Hardware\Fantec.Hardware.exe', 'Assets\fantec.ico')) {
        if (!(Test-Path -LiteralPath (Join-Path $staging $requiredFile) -PathType Leaf)) {
            throw "Missing file '$requiredFile' in the staged package."
        }
    }

    $stagedDirectory = Get-Item -LiteralPath $staging -Force
    if ($stagedDirectory.FullName -ne $staging -or
        ($stagedDirectory.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid package staging directory '$($stagedDirectory.FullName)'."
    }
    $stagedFiles = @(Get-ChildItem -LiteralPath $stagedDirectory.FullName -File -Recurse -Force)
    Assert-NoLocalPaths -Files $stagedFiles -Root $staging
    Write-Host "Checked $($stagedFiles.Count) package files for local paths"
    [Fantec.Build.PackagePathScanner]::UseBareAppHostPdbName((Join-Path $staging 'Hardware\Fantec.Hardware.exe'))
    Remove-PackageDirectory $target
    Move-Item -LiteralPath $stagedDirectory.FullName -Destination $target

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipTemp = Join-Path $scratch $zipName
    [System.IO.Compression.ZipFile]::CreateFromDirectory($target, $zipTemp, [System.IO.Compression.CompressionLevel]::Optimal, $true)
    Move-Item -LiteralPath $zipTemp -Destination $zipPath -Force
    $outputs = @($zipPath)
    if ($makeNsisPath) {
        Assert-NoLocalPaths -Files (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'installer-helper.ps1')) -Root $PSScriptRoot
        & $makeNsisPath '/V3' "/DVERSION=$Version" "/DVERSION_QUAD=$versionQuad" $installerScript
        if ($LASTEXITCODE -ne 0) { throw "MakeNSIS failed with exit code $LASTEXITCODE." }
        if (!(Test-Path -LiteralPath $setupPath -PathType Leaf)) { throw "MakeNSIS did not create '$setupPath'." }
        Assert-NoLocalPaths -Files (Get-Item -LiteralPath $setupPath) -Root $artifacts
        $outputs += $setupPath
    }

    $checksums = foreach ($outputPath in $outputs) {
        $hash = (Get-FileHash -LiteralPath $outputPath -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $([System.IO.Path]::GetFileName($outputPath))"
        Write-Host "Created $outputPath"
    }
    $manifest = ($checksums -join "`n") + "`n"
    [System.IO.File]::WriteAllText((Join-Path $artifacts 'SHA256SUMS.txt'), $manifest, [System.Text.UTF8Encoding]::new($false))
}
finally {
    $env:Path = $originalPath
    Pop-Location
    Remove-PackageDirectory $scratch
}
