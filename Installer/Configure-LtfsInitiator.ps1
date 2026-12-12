[CmdletBinding(SupportsShouldProcess=$true)]
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$base = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e97b-e325-11ce-bfc1-08002be10318}'
# Enumerate names without opening the protected Properties subkey.
$classKey = Get-Item -LiteralPath $base
try { $names = @($classKey.GetSubKeyNames() | Where-Object { $_ -match '^\d{4}$' }) }
finally { $classKey.Dispose() }
$instances = @(foreach ($name in $names) {
    $key = Get-Item -LiteralPath (Join-Path $base $name)
    if ($key.GetValue('DriverDesc') -eq 'Microsoft iSCSI Initiator' -or $key.GetValue('Service') -eq 'iScsiPrt') {
        $key
    } else { $key.Dispose() }
})
if ($instances.Count -eq 0) { throw 'Microsoft iSCSI Initiator registry instance not found.' }
# Quantum recommends at least 1 MiB transfer size and 1 MiB burst size.
# Do not alter link-down, request-hold or recovery policy.
$desired = [ordered]@{MaxTransferLength=1048576;MaxBurstLength=1048576;FirstBurstLength=1048576;MaxRecvDataSegmentLength=4194304}
foreach ($instance in $instances) {
    $path = Join-Path $instance.PSPath 'Parameters'
    $old = Get-ItemProperty $path -ErrorAction SilentlyContinue
    foreach ($name in $desired.Keys) {
        [pscustomobject]@{Instance=$instance.PSChildName;Setting=$name;Current=$old.$name;Proposed=$desired[$name]}
    }
}
if (-not $Apply) { Write-Host 'Report only. Run with -Apply from elevated PowerShell to set these system-wide initiator parameters.'; return }
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run as administrator.'
}
if ((Get-Service MSiSCSI).Status -eq 'Running') {
    if (@(Get-IscsiSession -ErrorAction Stop).Count -gt 0) { throw 'Disconnect ALL iSCSI sessions before applying settings.' }
}
if ($PSCmdlet.ShouldProcess('Microsoft iSCSI Initiator (all targets)','Back up registry keys and apply LTFS transfer parameters')) {
    $backup = Join-Path $env:USERPROFILE ('IscsiInitiatorBackup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $backup | Out-Null
    foreach ($instance in $instances) {
        $path = Join-Path $instance.PSPath 'Parameters'
        $native = $instance.Name + '\Parameters'
        if (Test-Path -LiteralPath $path) {
            & reg.exe export $native (Join-Path $backup ($instance.PSChildName + '.reg')) /y
            if ($LASTEXITCODE -ne 0) { throw 'Registry backup failed; no changes applied.' }
            $original = Get-Item -LiteralPath $path
            try {
                $missing = @($desired.Keys | Where-Object { $_ -notin $original.GetValueNames() })
            } finally { $original.Dispose() }
        } else {
            $missing = @($desired.Keys)
        }
        [pscustomobject]@{RegistryPath=$native;MissingValues=$missing;ParametersExisted=(Test-Path -LiteralPath $path)} |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $backup ($instance.PSChildName + '.json'))
    }
    foreach ($instance in $instances) {
        $path = Join-Path $instance.PSPath 'Parameters'
        if (!(Test-Path $path)) { New-Item $path | Out-Null }
        foreach ($name in $desired.Keys) {
            New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value $desired[$name] -Force | Out-Null
        }
    }
    Write-Host "Settings saved. Original registry values backed up to $backup. Reboot before testing."
    Write-Host 'To undo, restore original values from backup and remove any newly introduced values that were absent before.'
}
