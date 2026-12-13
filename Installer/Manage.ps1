$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'iSCSI-Bridge-Win.exe'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList ('-NoExit -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"')
    exit
}
while ($true) {
    Write-Host "`niSCSI-Bridge-Win"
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
                $bind = Read-Host 'Local bind IPs, comma-separated, or * for all (127.0.0.1 for local only)'
                $clients = (Read-Host 'Allowed remote IPs, CIDRs, or address/netmask, separated by spaces; * alone for any') -split '\s+' | Where-Object { $_ }
                $port = Read-Host 'TCP port (default 3260)'
                if (-not $port) { $port = '3260' }
                $profile = Read-Host 'Allow listed clients on Public profile too? (y/N)'
                $scope = if ($profile -eq 'y') { 'all' } else { 'private' }
                Write-Warning 'This restarts a running service. Unmount filesystems and disconnect all initiators first.'
                if ((Read-Host 'Continue? (y/N)') -eq 'y') {
                    & $exe --configure-network $bind $port $scope @clients
                    if ($LASTEXITCODE -ne 0) { throw 'Configuration failed' }
                }
            }
            '3' { Start-Service iSCSI-Bridge-Win }
            '4' { Stop-Service iSCSI-Bridge-Win }
            '5' { Get-Content "$env:ProgramData\iSCSI-Bridge-Win\config.json" }
            '6' { Get-Content "$env:ProgramData\iSCSI-Bridge-Win\service.log" -Tail 50 }
            '7' { & $exe --trace on }
            '8' { & $exe --trace off }
            '0' { exit }
        }
    } catch { Write-Warning $_ }
}
