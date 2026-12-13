# Installer-only helper. Preserve the existing SCM registration except for the one-time legacy name migration.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare','Install','Resume','Uninstall')][string]$Mode,
    [Parameter(Mandatory)][string]$InstallDir,
    [Parameter(Mandatory)][string]$StateDir
)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$name='iSCSI-Bridge-Win'
$legacyName='IscsiTargets'
$exe=Join-Path $InstallDir 'iSCSI-Bridge-Win.exe'
$tray=Join-Path $InstallDir 'Tray\iSCSI-Bridge-Win-Tray.exe'
$legacyExe=Join-Path $InstallDir 'IscsiTargets.exe'
$legacyTray=Join-Path $InstallDir 'Tray\IscsiTargetsTray.exe'
$servicePaths=@($exe,$legacyExe)
$trayPaths=@($tray,$legacyTray)
$state=Join-Path $StateDir 'iscsi-upgrade-state.json'
$diagnostic=Join-Path $StateDir 'iscsi-installer-error.txt'
function Get-NamedService([string]$ServiceName) {
    Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
}
function Get-BridgeService {
    $current=Get-NamedService $name
    $legacy=Get-NamedService $legacyName
    if ($null -ne $current -and $null -ne $legacy) {
        throw 'Both the new and legacy service registrations exist. Resolve the conflicting registration before continuing.'
    }
    if ($null -ne $current) { return $current }
    return $legacy
}
function Assert-OwnedService($service) {
    if ($null -eq $service) { return }
    $path=$service.PathName.Trim()
    if ($path.StartsWith('"')) {
        $end=$path.IndexOf('"',1)
        if ($end -lt 0) { throw 'Invalid existing service command line.' }
        $path=$path.Substring(1,$end-1)
    }
    $expected=if ($service.Name -eq $legacyName) { $legacyExe } else { $exe }
    if (-not [string]::Equals([IO.Path]::GetFullPath($path),[IO.Path]::GetFullPath($expected),[StringComparison]::OrdinalIgnoreCase)) {
        throw 'An existing bridge service uses a different executable path. Select its current installation directory or remove the conflicting service manually.'
    }
    if ($service.StartName -notin @('LocalSystem','NT AUTHORITY\SYSTEM')) {
        throw 'The existing service does not run as LocalSystem. Review its custom service configuration before upgrading.'
    }
}
function Get-BridgeProcesses {
    Get-CimInstance Win32_Process -Filter "Name='iSCSI-Bridge-Win.exe' OR Name='iSCSI-Bridge-Win-Tray.exe' OR Name='IscsiTargets.exe' OR Name='IscsiTargetsTray.exe'" |
        Where-Object { $_.ExecutablePath -and ($_.ExecutablePath -in $servicePaths -or $_.ExecutablePath -in $trayPaths) }
}
function Stop-BridgeService($service) {
    if ($null -eq $service) { $service=Get-BridgeService }
    if ($null -eq $service) { return }
    Assert-OwnedService $service
    $controller=Get-Service -Name $service.Name
    if ($controller.Status -eq 'StartPending') {
        $controller.WaitForStatus('Running',[TimeSpan]::FromSeconds(120))
    }
    $controller.Refresh()
    $service=Get-NamedService $service.Name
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
    if (@(Get-BridgeProcesses | Where-Object { $_.ExecutablePath -in $servicePaths }).Count -ne 0) {
        throw 'A bridge service or command-line configuration process is still running. Close it before installing.'
    }
}
function Close-BridgeTray {
    $processes=@(Get-BridgeProcesses | Where-Object { $_.ExecutablePath -in $trayPaths })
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
function Start-Bridge([string]$ServiceName=$name) {
    $controller=Get-Service -Name $ServiceName
    if ($controller.Status -eq 'Stopped') { $controller.Start() }
    $controller.WaitForStatus('Running',[TimeSpan]::FromSeconds(150))
    Start-Sleep -Seconds 2
    $controller.Refresh()
    if ($controller.Status -ne 'Running') { throw 'The updated service did not remain running. Check the service log.' }
}
function Get-StartupArgument($service) {
    switch ($service.StartMode) {
        'Auto' {
            $key=Get-ItemProperty -LiteralPath ("HKLM:\SYSTEM\CurrentControlSet\Services\"+$service.Name)
            if ($key.DelayedAutoStart -eq 1) { return 'delayed-auto' }
            return 'auto'
        }
        'Manual' { return 'demand' }
        'Disabled' { return 'disabled' }
        default { throw 'Unsupported service startup mode.' }
    }
}
function Set-Startup([string]$ServiceName,[string]$Startup) {
    Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('config',$ServiceName,'start=',$Startup)
}
function Initialize-BridgeData([bool]$LegacyMigration) {
    $data=Join-Path $env:ProgramData $name
    $oldData=Join-Path $env:ProgramData $legacyName
    # Protect the new directory before copying any credentials or logs.
    if (-not (Test-Path -LiteralPath $data)) {
        $acl=New-Object System.Security.AccessControl.DirectorySecurity
        $acl.SetAccessRuleProtection($true,$false)
        foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
            $id=[System.Security.Principal.SecurityIdentifier]::new($sid)
            $rule=[System.Security.AccessControl.FileSystemAccessRule]::new($id,[System.Security.AccessControl.FileSystemRights]::FullControl,([System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit),[System.Security.AccessControl.PropagationFlags]::None,[System.Security.AccessControl.AccessControlType]::Allow)
            $acl.AddAccessRule($rule)
        }
        [void][IO.Directory]::CreateDirectory($data,$acl)
    }
    $item=Get-Item -LiteralPath $data -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid bridge configuration directory.' }
    Invoke-Checked (Join-Path $env:SystemRoot 'System32\icacls.exe') @($data,'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)F','*S-1-5-32-544:(OI)(CI)F')
    if (Test-Path -LiteralPath $oldData -PathType Container) {
        if ((Get-Item -LiteralPath $oldData -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid legacy configuration directory.' }
        foreach ($file in @('config.json','service.log','service.log.old')) {
            $source=Join-Path $oldData $file
            $dest=Join-Path $data $file
            if ((Test-Path -LiteralPath $source -PathType Leaf) -and ($LegacyMigration -or -not (Test-Path -LiteralPath $dest))) {
                if ((Test-Path -LiteralPath $dest) -and ((Get-Item -LiteralPath $dest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid destination configuration file.' }
                if ((Get-Item -LiteralPath $source -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid legacy configuration file.' }
                Copy-Item -LiteralPath $source -Destination $dest -Force
            }
        }
    }
    # The still-registered legacy service is authoritative on a migration retry.
    # Otherwise import only when no new key exists, retaining explicit empty selections.
    $root=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
    try {
        $newKey=$root.OpenSubKey('SOFTWARE\iSCSI-Bridge-Win')
        $hadNewKey=$null -ne $newKey
        if ($hadNewKey) { $newKey.Dispose() }
        if ($LegacyMigration -or -not $hadNewKey) {
            $oldKey=$root.OpenSubKey('SOFTWARE\IscsiTargets')
            try {
                $newKey=$root.CreateSubKey('SOFTWARE\iSCSI-Bridge-Win')
                try {
                    if ($null -ne $oldKey -and 'EnabledTargets' -in $oldKey.GetValueNames()) {
                        if ($oldKey.GetValueKind('EnabledTargets') -ne [Microsoft.Win32.RegistryValueKind]::MultiString) { throw 'Invalid legacy device mappings.' }
                        $newKey.SetValue('EnabledTargets',[string[]]$oldKey.GetValue('EnabledTargets'),[Microsoft.Win32.RegistryValueKind]::MultiString)
                    } elseif ($LegacyMigration) { $newKey.DeleteValue('EnabledTargets',$false) }
                } finally { $newKey.Dispose() }
            } finally { if ($null -ne $oldKey) { $oldKey.Dispose() } }
        }
    } finally { $root.Dispose() }
}
function Remove-LegacyBinaries {
    foreach ($file in @('IscsiTargets.exe','IscsiTargets.dll','IscsiTargets.deps.json','IscsiTargets.runtimeconfig.json','IscsiTargets.pdb',
        'Tray\IscsiTargetsTray.exe','Tray\IscsiTargetsTray.dll','Tray\IscsiTargetsTray.deps.json','Tray\IscsiTargetsTray.runtimeconfig.json','Tray\IscsiTargetsTray.pdb')) {
        $path=Join-Path $InstallDir $file
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
    }
}
try {
    switch ($Mode) {
        'Prepare' {
            $service=Get-BridgeService
            Assert-OwnedService $service
            # Record whether to recover the old service if Setup cancels before copying.
            if (-not (Test-Path -LiteralPath $state)) {
                @{ existed=($null -ne $service); serviceName=if ($null -ne $service) { $service.Name } else { $name }; wasRunning=($null -ne $service -and $service.State -ne 'Stopped') } |
                    ConvertTo-Json | Set-Content -LiteralPath $state -Encoding UTF8
            }
            if (@(Get-BridgeProcesses | Where-Object { $_.ExecutablePath -in $trayPaths -and $_.CommandLine -match '--apply|--security-edit' }).Count -ne 0) {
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
            $legacy=($null -ne $service -and $service.Name -eq $legacyName)
            Initialize-BridgeData $legacy
            Invoke-Checked $exe @('--init')
            $previous=if (Test-Path -LiteralPath $state) { Get-Content -LiteralPath $state -Raw | ConvertFrom-Json } else { $null }
            $shouldStart=($null -eq $previous -or -not $previous.existed -or $previous.wasRunning)
            if ($legacy) {
                $startup=Get-StartupArgument $service
                $dependents=@((Get-Service -Name $legacyName).DependentServices)
                if ($dependents.Count -gt 0) { throw 'Other Windows services depend on the legacy service name. Resolve these dependencies before migrating.' }
                $dependencies=@((Get-Service -Name $legacyName).ServicesDependedOn | ForEach-Object Name)
                $created=$false
                Set-Startup $legacyName 'disabled'
                try {
                    $params=@{Name=$name;BinaryPathName=('"'+$exe+'"');DisplayName='iSCSI-Bridge-Win';Description='Exports eligible local SCSI and SAS devices over iSCSI.';StartupType='Manual'}
                    if ($dependencies.Count -gt 0) { $params.DependsOn=$dependencies }
                    New-Service @params | Out-Null
                    $created=$true
                    Set-Startup $name $startup
                    if ($shouldStart) { Start-Bridge }
                    Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('delete',$legacyName)
                } catch {
                    $original=$_
                    if ($created) {
                        Stop-BridgeService (Get-NamedService $name)
                        Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('delete',$name)
                    }
                    Set-Startup $legacyName $startup
                    if ($shouldStart) { Start-Bridge $legacyName }
                    throw $original
                }
                Remove-LegacyBinaries
                Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'IscsiTargetsTray' -ErrorAction SilentlyContinue
            } else {
                if ($null -eq $service) {
                    New-Service -Name $name -BinaryPathName ('"'+$exe+'"') -DisplayName 'iSCSI-Bridge-Win' -Description 'Exports eligible local SCSI and SAS devices over iSCSI.' -StartupType Automatic | Out-Null
                    Set-Startup $name 'delayed-auto'
                }
                if ($shouldStart) { Start-Bridge }
            }
        }
        'Resume' {
            if (Test-Path -LiteralPath $state) {
                $previous=Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
                if ($previous.existed -and $previous.wasRunning) {
                    Assert-OwnedService (Get-BridgeService)
                    Start-Bridge $previous.serviceName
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
            $service=Get-BridgeService
            if ($null -ne $service) {
                Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('delete',$service.Name)
            }
        }
    }
    exit 0
} catch {
    # No config or credentials are printed or copied.
    try { Set-Content -LiteralPath $diagnostic -Value $_.Exception.Message -Encoding UTF8 } catch {}
    exit 1
}
