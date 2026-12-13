# Installer-only helper; never uninstall/recreate an existing service during upgrade.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare','Install','Resume','Uninstall')][string]$Mode,
    [Parameter(Mandatory)][string]$InstallDir,
    [Parameter(Mandatory)][string]$StateDir
)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$name='IscsiTargets'
$exe=Join-Path $InstallDir 'IscsiTargets.exe'
$tray=Join-Path $InstallDir 'Tray\IscsiTargetsTray.exe'
$state=Join-Path $StateDir 'iscsi-upgrade-state.json'
$diagnostic=Join-Path $StateDir 'iscsi-installer-error.txt'
function Get-BridgeService {
    Get-CimInstance Win32_Service -Filter "Name='IscsiTargets'"
}
function Assert-OwnedService($service) {
    if ($null -eq $service) { return }
    $path=$service.PathName.Trim()
    if ($path.StartsWith('"')) {
        $end=$path.IndexOf('"',1)
        if ($end -lt 0) { throw 'Invalid existing service command line.' }
        $path=$path.Substring(1,$end-1)
    }
    if (-not [string]::Equals([IO.Path]::GetFullPath($path),[IO.Path]::GetFullPath($exe),[StringComparison]::OrdinalIgnoreCase)) {
        throw 'An existing IscsiTargets service uses a different executable path. Select its current installation directory or remove the conflicting service manually.'
    }
    if ($service.StartName -notin @('LocalSystem','NT AUTHORITY\SYSTEM')) {
        throw 'The existing service does not run as LocalSystem. Review its custom service configuration before upgrading.'
    }
}
function Get-BridgeProcesses {
    Get-CimInstance Win32_Process -Filter "Name='IscsiTargets.exe' OR Name='IscsiTargetsTray.exe'" |
        Where-Object { $_.ExecutablePath -and ($_.ExecutablePath -eq $exe -or $_.ExecutablePath -eq $tray) }
}
function Stop-BridgeService {
    $service=Get-BridgeService
    if ($null -eq $service) { return }
    Assert-OwnedService $service
    $controller=Get-Service -Name $name
    if ($controller.Status -eq 'StartPending') {
        $controller.WaitForStatus('Running',[TimeSpan]::FromSeconds(120))
    }
    $controller.Refresh()
    $service=Get-BridgeService
    $oldProcess=$null
    if ($service.ProcessId -gt 0) {
        $oldProcess=Get-Process -Id $service.ProcessId -ErrorAction SilentlyContinue
    }
    if ($controller.Status -ne 'Stopped' -and $controller.Status -ne 'StopPending') {
        $controller.Stop()
    }
    $controller.WaitForStatus('Stopped',[TimeSpan]::FromMinutes(5))
    # Older service versions may report STOPPED before their process actually exits.
    if ($null -ne $oldProcess -and -not $oldProcess.WaitForExit(300000)) {
        throw 'The old service process has not exited. No service process was forcibly terminated; retry after physical I/O completes.'
    }
    if (@(Get-BridgeProcesses | Where-Object ExecutablePath -eq $exe).Count -ne 0) {
        throw 'A bridge service or command-line configuration process is still running. Close it before installing.'
    }
}
function Close-BridgeTray {
    $processes=@(Get-BridgeProcesses | Where-Object ExecutablePath -eq $tray)
    # Never interrupt an elevated settings apply operation or credential editor.
    if (@($processes | Where-Object { $_.CommandLine -match '--apply|--security-edit' }).Count -ne 0) {
        throw 'Finish or close the elevated bridge settings operation before upgrading.'
    }
    foreach ($entry in $processes) {
        $p=Get-Process -Id $entry.ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $p) { continue }
        if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
            [void]$p.CloseMainWindow()
            if (-not $p.WaitForExit(10000)) {
                throw 'Close the open bridge settings window (save or discard edits), then retry.'
            }
        } else {
            # Only the exact installed tray executable, never the service or an I/O process.
            Stop-Process -InputObject $p -ErrorAction Stop
            if (-not $p.WaitForExit(10000)) { throw 'The tray process did not exit.' }
        }
    }
}
function Invoke-Checked([string]$Path,[string[]]$Arguments) {
    & $Path @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($Path)) failed (exit $LASTEXITCODE)." }
}
function Start-Bridge {
    $controller=Get-Service -Name $name
    if ($controller.Status -eq 'Stopped') { $controller.Start() }
    $controller.WaitForStatus('Running',[TimeSpan]::FromSeconds(150))
    Start-Sleep -Seconds 2
    $controller.Refresh()
    if ($controller.Status -ne 'Running') { throw 'The updated service did not remain running. Check the service log.' }
}
try {
    switch ($Mode) {
        'Prepare' {
            $service=Get-BridgeService
            Assert-OwnedService $service
            # Record whether to recover the old service if Setup cancels before copying.
            if (-not (Test-Path -LiteralPath $state)) {
                @{ existed=($null -ne $service); wasRunning=($null -ne $service -and $service.State -ne 'Stopped') } |
                    ConvertTo-Json | Set-Content -LiteralPath $state -Encoding UTF8
            }
            if (@(Get-BridgeProcesses | Where-Object { $_.ExecutablePath -eq $tray -and $_.CommandLine -match '--apply|--security-edit' }).Count -ne 0) {
                throw 'Finish the elevated bridge settings operation before upgrading.'
            }
            Close-BridgeTray
            Stop-BridgeService
            if (@(Get-BridgeProcesses).Count -ne 0) { throw 'A bridge process restarted during preparation. Close it and retry.' }
        }
        'Install' {
            $service=Get-BridgeService
            Assert-OwnedService $service
            if (@(Get-BridgeProcesses).Count -ne 0) { throw 'A bridge process restarted during installation. Close it and rerun Setup.' }
            if ($null -ne $service -and $service.State -ne 'Stopped') {
                throw 'The existing service restarted during installation. Stop it and rerun Setup.'
            }
            $data=Join-Path $env:ProgramData 'IscsiTargets'
            if (-not (Test-Path -LiteralPath $data)) { New-Item -ItemType Directory -Path $data | Out-Null }
            # Keep the private configuration and logs protected; do not grant Users access.
            Invoke-Checked (Join-Path $env:SystemRoot 'System32\icacls.exe') @($data,'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)F','*S-1-5-32-544:(OI)(CI)F')
            Invoke-Checked $exe @('--init')
            if ($null -eq $service) {
                New-Service -Name $name -BinaryPathName ('"'+$exe+'"') -DisplayName 'iSCSI Targets Service' -Description 'Exports eligible local SCSI and SAS devices over iSCSI.' -StartupType Automatic | Out-Null
            }
            # Keep the SCM service identity and existing security/description/dependencies.
            # Preserve custom startup type for upgrades; fresh installations use delayed auto.
            if ($null -eq $service) {
                Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('config',$name,'start=','delayed-auto')
            }
            $previous=if (Test-Path -LiteralPath $state) { Get-Content -LiteralPath $state -Raw | ConvertFrom-Json } else { $null }
            if ($null -eq $previous -or -not $previous.existed -or $previous.wasRunning) { Start-Bridge }
        }
        'Resume' {
            if (Test-Path -LiteralPath $state) {
                $previous=Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
                if ($previous.existed -and $previous.wasRunning) {
                    Assert-OwnedService (Get-BridgeService)
                    Start-Bridge
                }
            }
        }
        'Uninstall' {
            Close-BridgeTray
            Stop-BridgeService
            if (Test-Path -LiteralPath $exe) {
                # Remove only this application's firewall policy, after the listener stops.
                Invoke-Checked $exe @('--remove-firewall')
            }
            if ($null -ne (Get-BridgeService)) {
                Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('delete',$name)
            }
        }
    }
    exit 0
} catch {
    # No config or credentials are printed or copied.
    try { Set-Content -LiteralPath $diagnostic -Value $_.Exception.Message -Encoding UTF8 } catch {}
    exit 1
}
