[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+[a-z]?(?:\.\d+)*(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')][string]$Version,
    [string]$CommitMessage,
    [string]$Notes,
    [switch]$Prerelease,
    [string]$InnoSetupPath
)
$ErrorActionPreference = 'Stop'
$repo = 'justindd2017/iSCSI-Bridge-Win'
function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed (exit $LASTEXITCODE): $($Arguments -join ' ')" }
}
function Git-Text {
    param([string[]]$Arguments)
    return ((Invoke-Native git $Arguments) -join [Environment]::NewLine).Trim()
}
Push-Location $PSScriptRoot
try {
    Get-Command git,dotnet,gh -ErrorAction Stop | Out-Null
    if ((Git-Text @('rev-parse','--show-object-format')) -ne 'sha256') { throw 'SHA-256 Git checkout required.' }
    if ((Git-Text @('branch','--show-current')) -ne 'main') { throw 'Publish Windows releases from main only.' }
    $origin = Git-Text @('remote','get-url','origin')
    if ($origin -notmatch '^(https://github\.com/|git@github\.com:|ssh://git@github\.com/)justindd2017/iSCSI-Bridge-Win(?:\.git)?/?$') {
        throw "Unexpected origin: $origin"
    }
    Invoke-Native gh @('auth','status','--hostname','github.com')
    Invoke-Native git @('fetch','origin','main','--tags')
    $status = @(Invoke-Native git @('status','--porcelain'))
    if ($status.Count -eq 0) {
        Invoke-Native git @('merge','--ff-only','origin/main')
    } else {
        if (-not $CommitMessage) { throw 'Stage intended changes with git add and supply -CommitMessage, or use a clean checkout.' }
        Invoke-Native git @('diff','--quiet')
        if (Git-Text @('ls-files','--others','--exclude-standard')) { throw 'Untracked files present. Stage intended files or remove them.' }
    }
    Invoke-Native git @('merge-base','--is-ancestor','origin/main','HEAD')
    if (Git-Text @('ls-remote','--tags','origin',"refs/tags/$Version")) { throw "Tag $Version exists remotely. Use an unused version." }
    if (Git-Text @('tag','--list',$Version)) { throw "Local tag $Version already exists. Inspect it before proceeding." }

    $setup = Join-Path $PSScriptRoot 'Installer\Setup.iss'
    $old = [IO.File]::ReadAllText($setup)
    $rx = [regex]'(?m)^AppVersion=[^\r\n]+'
    if ($rx.Matches($old).Count -ne 1) { throw 'Expected exactly one installer AppVersion.' }
    $new = $rx.Replace($old, "AppVersion=$Version")
    if ($new -ne $old) { [IO.File]::WriteAllText($setup,$new,[Text.UTF8Encoding]::new($false)) }
    $readme = Join-Path $PSScriptRoot 'README.md'
    $oldReadme = [IO.File]::ReadAllText($readme)
    $rxReadme = [regex]'(?m)^\*\*Experimental \u2014 version [^\r\n]+?\.\*\*'
    if ($rxReadme.Matches($oldReadme).Count -ne 1) { throw 'Expected exactly one README version banner.' }
    $newReadme = $rxReadme.Replace($oldReadme,("**Experimental " + [char]0x2014 + " version $Version.**"))
    if ($newReadme -ne $oldReadme) { [IO.File]::WriteAllText($readme,$newReadme,[Text.UTF8Encoding]::new($false)) }
    Invoke-Native git @('add','--','Installer/Setup.iss','README.md')
    Invoke-Native git @('diff','--cached','--check')
    Invoke-Native git @('diff','--quiet')
    $tree = Git-Text @('write-tree')
    if (Git-Text @('ls-files','--others','--exclude-standard')) { throw 'Untracked files present.' }

    if ($InnoSetupPath) { & .\Build-Installer.ps1 -InnoSetupPath $InnoSetupPath }
    else { & .\Build-Installer.ps1 }
    Invoke-Native git @('diff','--quiet')
    if ((Git-Text @('write-tree')) -ne $tree) { throw 'Staged sources changed during build.' }
    if (Git-Text @('ls-files','--others','--exclude-standard')) { throw 'Build created untracked source files.' }
    $installer = Get-Item .\dist\iSCSI-Bridge-Win-Setup-x64.exe
    if ($installer.Length -le 0) { throw 'Installer is empty.' }

    if (Git-Text @('diff','--cached','--name-only')) {
        if (-not $CommitMessage) { $CommitMessage = "Release Windows $Version" }
        Invoke-Native git @('commit','-m',"$CommitMessage [skip ci]")
    }
    $sha = Git-Text @('rev-parse','HEAD')
    if ((Git-Text @('rev-parse','HEAD^{tree}')) -ne $tree) { throw 'Commit does not match built source tree.' }
    if (Git-Text @('status','--porcelain')) { throw 'Working tree changed after commit.' }
    Invoke-Native git @('push','origin','HEAD:refs/heads/main')
    $hash = (Get-FileHash $installer.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksum = Join-Path $PSScriptRoot 'dist\SHA256SUMS.txt'
    [IO.File]::WriteAllText($checksum,"$hash  $($installer.Name)" + [char]10,[Text.UTF8Encoding]::new($false))
    $manifest = Join-Path $PSScriptRoot 'dist\build-info.json'
    $info = [ordered]@{ version=$Version; commit=$sha; tree=$tree; configuration='Release'; sha256=$hash; builtUtc=[DateTime]::UtcNow.ToString('o'); dotnetSdk=(Invoke-Native dotnet @('--version') | Out-String).Trim() }
    [IO.File]::WriteAllText($manifest,($info | ConvertTo-Json),[Text.UTF8Encoding]::new($false))
    if (-not $Notes) {
        $versionNotes = Join-Path $PSScriptRoot "RELEASE-NOTES-$Version.md"
        if (Test-Path -LiteralPath $versionNotes -PathType Leaf) {
            $Notes = [IO.File]::ReadAllText($versionNotes)
        } else {
            $Notes = 'Windows x64 local build. Service and tray installer; automated local self-tests passed.'
        }
    }
    $Notes = @($Notes,'',"Source commit: $sha","Installer SHA-256: $hash",'Experimental; physical device and interactive tray testing are separate.') -join [Environment]::NewLine
    $notesPath = Join-Path $PSScriptRoot 'dist\release-notes.txt'
    [IO.File]::WriteAllText($notesPath,$Notes,[Text.UTF8Encoding]::new($false))
    # Create the remote lightweight tag explicitly on the tested commit, with no force.
    Invoke-Native git @('push','origin',"$($sha):refs/tags/$Version")
    $actual = ((Invoke-Native gh @('api',"repos/$repo/git/ref/tags/$Version",'--jq','.object.sha')) -join '').Trim()
    if ($actual -ne $sha) { throw "Release tag mismatch: expected $sha, got $actual. No release published." }
    $arguments = @('release','create',$Version,$installer.FullName,$checksum,$manifest,'--repo',$repo,'--verify-tag','--title',"iSCSI-Bridge-Win $Version",'--notes-file',$notesPath)
    if ($Prerelease) { $arguments += '--prerelease' }
    Invoke-Native gh $arguments
    $published = ((Invoke-Native gh @('release','view',$Version,'--repo',$repo,'--json','url,tagName,isDraft,assets')) -join [Environment]::NewLine) | ConvertFrom-Json
    if ($published.tagName -ne $Version -or $published.isDraft) { throw 'Release was not published as requested.' }
    $names = @($published.assets | ForEach-Object { $_.name })
    foreach ($asset in @($installer.Name,'SHA256SUMS.txt','build-info.json')) {
        if ($names -notcontains $asset) { throw "Release asset missing: $asset" }
    }
    Write-Host $published.url
    Write-Host "Published $Version from $sha"
} finally { Pop-Location }
