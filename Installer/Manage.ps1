$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'IscsiTargets.exe'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList ('-NoExit -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"')
    exit
}
while ($true) {
    Write-Host "`niSCSI Targets Service"
    Write-Host '1. List physical targets'
    Write-Host '2. Configure listener and allowed clients'
    Write-Host '3. Start service'
    Write-Host '4. Stop service'
    Write-Host '5. View configuration'
    Write-Host '6. View service log'
    Write-Host '7. Enable SCSI command tracing (restart required)'
    Write-Host '8. Disable SCSI command tracing (restart required)'
    Write-Host '0. Exit'
    try {
        switch (Read-Host 'Select') {
            '1' { & $exe --list }
            '2' {
                $bind = Read-Host 'Local bind IP (127.0.0.1 for local only)'
                $clients = (Read-Host 'Allowed remote IP addresses, separated by spaces') -split '\s+' | Where-Object { $_ }
                & $exe --configure $bind @clients
                if ($LASTEXITCODE -ne 0) { throw 'Configuration failed' }
                Restart-Service IscsiTargets
                Write-Host 'For remote use, create a TCP 3260 inbound firewall rule scoped to those client IPs.'
            }
            '3' { Start-Service IscsiTargets }
            '4' { Stop-Service IscsiTargets }
            '5' { Get-Content "$env:ProgramData\IscsiTargets\config.json" }
            '6' { Get-Content "$env:ProgramData\IscsiTargets\service.log" -Tail 50 }
            '7' { & $exe --trace on }
            '8' { & $exe --trace off }
            '0' { exit }
        }
    } catch { Write-Warning $_ }
}
