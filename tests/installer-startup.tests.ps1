$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Load only the argument builder and interop definitions. The installer actions require elevation.
$path = Join-Path $PSScriptRoot '../build/installer-helper.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ($errors -join [Environment]::NewLine) }
foreach ($name in @('Get-ServiceRegistrationArguments', 'Add-NativeMethods')) {
    $definition = $ast.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    . ([scriptblock]::Create($definition.Extent.Text))
}

$image = '"C:\Program Files\Fantec\Fantec.Service.exe" --service --hardware --user-sid S-1-5-4'
$create = @(Get-ServiceRegistrationArguments $false $image)
$startIndex = [Array]::IndexOf($create, 'start=')
if ($create[0] -ne 'create' -or $startIndex -lt 0 -or $create[$startIndex + 1] -ne 'demand' -or $image -notin $create) {
    throw 'New service registration must use demand start and the correct image.'
}
$upgrade = @(Get-ServiceRegistrationArguments $true $image)
if ($upgrade[0] -ne 'config' -or 'start=' -in $upgrade -or $image -notin $upgrade) {
    throw 'Service upgrades must preserve the start type and use the correct image.'
}

Add-NativeMethods
$sddl = 'D:(D;;WP;;;BU)(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;WP;;;IU)(A;;CCLCSWLOCRRC;;;SU)'
$original = [Security.AccessControl.RawSecurityDescriptor]::new($sddl)
$bytes = [byte[]]::new($original.BinaryLength)
$original.GetBinaryForm($bytes, 0)
$updated = [Fantec.Setup.NativeMethods]::WithInteractiveServiceStart($bytes)
$descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($updated, 0)
$rules = @($descriptor.DiscretionaryAcl | Where-Object SecurityIdentifier -EQ ([Security.Principal.SecurityIdentifier]::new('S-1-5-4')))
if ($rules.Count -ne 1 -or $rules[0].AceQualifier -ne 'AccessAllowed' -or $rules[0].AccessMask -ne 0x14) {
    throw 'The INTERACTIVE ACE must grant exactly SERVICE_START and SERVICE_QUERY_STATUS.'
}
$descriptor.DiscretionaryAcl.RemoveAce($descriptor.DiscretionaryAcl.Count - 1)
$expected = 'D:(D;;WP;;;BU)(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;SU)'
if ($descriptor.GetSddlForm('Access') -cne $expected) { throw 'Other service ACEs must be preserved.' }
$repeated = [Fantec.Setup.NativeMethods]::WithInteractiveServiceStart($updated)
if ([Convert]::ToHexString($updated) -cne [Convert]::ToHexString($repeated)) {
    throw 'Applying service permissions on upgrade must be idempotent.'
}
Write-Output 'Installer startup checks passed.'
