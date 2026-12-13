param([string]$Configuration = 'Release', [string]$InnoSetupPath)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    Get-Command dotnet -ErrorAction Stop | Out-Null
    if (-not $InnoSetupPath) {
        $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($command) { $InnoSetupPath = $command.Source }
        else {
            $candidates = @(
                (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6\ISCC.exe'),
                (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
                (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
            )
            $InnoSetupPath = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        }
    }
    if (-not $InnoSetupPath -or -not (Test-Path -LiteralPath $InnoSetupPath -PathType Leaf)) {
        throw 'Install Inno Setup 6 or pass -InnoSetupPath with the full path to ISCC.exe.'
    }
    foreach ($directory in @('publish','dist')) {
        if (Test-Path -LiteralPath $directory) {
            $item = Get-Item -LiteralPath $directory -Force
            if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Refusing to remove unexpected output path: $directory"
            }
            Remove-Item -LiteralPath $directory -Recurse -Force
        }
    }
    # Parse shipped scripts without executing administrative or registry operations.
    foreach ($script in @('.\Installer\Manage.ps1','.\Installer\Configure-LtfsInitiator.ps1','.\Installer\Configure-Ipsec.ps1','.\Installer\Service-Lifecycle.ps1','.\Local-Build.ps1','.\Local-Release.ps1')) {
        $tokens = $null
        $errors = $null
        $null = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $script).Path,[ref]$tokens,[ref]$errors)
        if ($errors.Count -gt 0) { throw ("PowerShell syntax error in " + $script + ": " + ($errors -join '; ')) }
    }
    dotnet build .\iSCSI-Bridge-Win.sln -c $Configuration -p:Platform=x64
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet publish .\Service\iSCSI-Bridge-Win.csproj -c $Configuration -r win-x64 --self-contained true -o publish
    if ($LASTEXITCODE) { throw 'Publish failed' }
    & .\publish\iSCSI-Bridge-Win.exe --self-test
    if ($LASTEXITCODE) { throw 'Self-test failed' }
    dotnet publish .\Tray\iSCSI-Bridge-Win-Tray.csproj -c $Configuration -r win-x64 --self-contained true -o publish\Tray
    if ($LASTEXITCODE) { throw 'Tray publish failed' }
    if (!(Test-Path .\publish\Tray\iSCSI-Bridge-Win-Tray.exe)) { throw 'Missing tray executable' }
    # A WinExe does not reliably block the caller in interactive PowerShell.
    # Explicitly wait for the embedded icon decoding test before packaging.
    $iconTest = Start-Process -FilePath (Resolve-Path .\publish\Tray\iSCSI-Bridge-Win-Tray.exe).Path -ArgumentList '--self-test-icon' -Wait -PassThru
    if ($iconTest.ExitCode -ne 0) { throw 'Tray embedded icon self-test failed' }
    Copy-Item .\Installer\Manage.ps1,.\Installer\Configure-LtfsInitiator.ps1,.\Installer\Configure-Ipsec.ps1 .\publish\
    & $InnoSetupPath .\Installer\Setup.iss
    if ($LASTEXITCODE) { throw 'Installer build failed' }
} finally { Pop-Location }
