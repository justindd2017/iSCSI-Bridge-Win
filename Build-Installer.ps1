param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    # Parse shipped scripts without executing administrative or registry operations.
    foreach ($script in @('.\Installer\Manage.ps1','.\Installer\Configure-LtfsInitiator.ps1')) {
        $tokens = $null
        $errors = $null
        $null = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $script).Path,[ref]$tokens,[ref]$errors)
        if ($errors.Count -gt 0) { throw ("PowerShell syntax error in " + $script + ": " + ($errors -join '; ')) }
    }
    dotnet build .\iSCSI_Targets_Service.sln -c $Configuration -p:Platform=x64
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet publish .\IscsiTargets\IscsiTargets.csproj -c $Configuration -r win-x64 --self-contained true -o publish
    if ($LASTEXITCODE) { throw 'Publish failed' }
    & .\publish\IscsiTargets.exe --self-test
    if ($LASTEXITCODE) { throw 'Self-test failed' }
    dotnet publish .\Tray\IscsiTargetsTray.csproj -c $Configuration -r win-x64 --self-contained true -o publish\Tray
    if ($LASTEXITCODE) { throw 'Tray publish failed' }
    if (!(Test-Path .\publish\Tray\IscsiTargetsTray.exe)) { throw 'Missing tray executable' }
    Copy-Item .\Installer\Manage.ps1,.\Installer\Configure-LtfsInitiator.ps1 .\publish\
    $iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    if (-not (Test-Path $iscc)) { throw 'Install Inno Setup 6 first.' }
    & $iscc .\Installer\Setup.iss
    if ($LASTEXITCODE) { throw 'Installer build failed' }
} finally { Pop-Location }
