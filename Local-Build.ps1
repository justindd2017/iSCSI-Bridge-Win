[CmdletBinding()]
param([switch]$Pull, [string]$InnoSetupPath)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if ($Pull) {
        $status = @(git status --porcelain)
        if ($LASTEXITCODE -ne 0) { throw 'Not a Git checkout.' }
        if ($status.Count -ne 0) { throw 'Commit or stash changes before pulling.' }
        git pull --ff-only
        if ($LASTEXITCODE -ne 0) { throw 'Fast-forward pull failed.' }
    }
    if ($InnoSetupPath) { & .\Build-Installer.ps1 -InnoSetupPath $InnoSetupPath }
    else { & .\Build-Installer.ps1 }
    $installer = Get-Item .\dist\iSCSI-Bridge-Win-Setup-x64.exe
    Get-FileHash $installer.FullName -Algorithm SHA256 | Format-List
    Write-Host "Installer: $($installer.FullName)"
} finally { Pop-Location }
