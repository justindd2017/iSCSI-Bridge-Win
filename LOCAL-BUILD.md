# Local Windows build and release (no Actions credits)

Run these commands in PowerShell on x64 Windows. The service and tray are built together. You do not need administrator access to build; installing the service requires elevation.

## One-time prerequisites

Install recent Git for Windows with SHA-256 support, a .NET 8 or newer compatible stable SDK, Inno Setup 6 and GitHub CLI. If .NET 9 is already installed, the separate .NET 8 SDK installation is optional; the project still targets .NET 8 and restores the appropriate targeting/runtime packs. For example:

~~~powershell
winget install --id Git.Git -e
winget install --id Microsoft.DotNet.SDK.8 -e
winget install --id JRSoftware.InnoSetup -e
winget install --id GitHub.cli -e
~~~

Open a new PowerShell window. Configure Git identity if necessary and authenticate with an account that has repository write access.

~~~powershell
git --version
dotnet --list-sdks
gh auth login --hostname github.com --git-protocol https
gh auth setup-git
git config --global user.name "Your Name"
git config --global user.email "Your GitHub commit email"
~~~

The repository uses SHA-256 Git objects. Explicit initialization avoids assuming clone can autodetect the object format.

~~~powershell
mkdir iSCSI-Bridge-Win
cd iSCSI-Bridge-Win
git init --object-format=sha256 -b main
git remote add origin https://github.com/justindd2017/iSCSI-Bridge-Win.git
git fetch origin
git checkout -B main origin/main
git branch --set-upstream-to=origin/main main
~~~

For an existing checkout simply open the repository root. Check the object format with git rev-parse --show-object-format (must report sha256).

## Pull and build

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Local-Build.ps1 -Pull
~~~

Without -Pull, build the current working tree, including local edits. Pull is fast-forward-only and refuses a dirty tree. The build runs existing service self-tests (including registry mapping and live revocation), builds the tray, creates the Inno Setup installer and prints its SHA-256. Previous generated publish and dist directories are cleaned to avoid stale binaries.

Installer: dist\IscsiTargets-Setup-x64.exe

For a nonstandard Inno Setup location, pass -InnoSetupPath 'C:\path\ISCC.exe' to either script. The process-scoped execution-policy override does not permanently relax Windows policy.

## Commit and publish a release

Review git status and git diff, then stage only the source changes you intend to publish. For example:

~~~powershell
git status
git diff
git add -- IscsiTargets Tray
git diff --cached
~~~

From a clean checkout or with reviewed/staged changes:

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Local-Release.ps1 -Version 0.1b -CommitMessage "Release Windows tray and device mappings"
~~~

Use -Prerelease if desired, and optionally -Notes "Release notes". The version is explicit; the example publishes a normal release named 0.1b.

The script checks authentication, fetches main and tags, fast-forwards a clean checkout, refuses divergent branches, unstaged/untracked files and existing tags, stamps the installer and README, builds and runs self-tests locally, commits the exact staged tree and pushes main without force. It creates a GitHub release and tag on the exact tested commit, uploads the installer, SHA256SUMS.txt and build-info.json, and verifies the remote tag. No Actions job is required.

A build failure does not create a release or commit the staged changes. Version edits remain staged. If a push or upload fails, inspect git status, the remote tag and release page before retrying. The script never overwrites a published release or deletes a tag. If push succeeded but release and tag were not created, rerun the same version from a clean checkout. If GitHub already created a tag or draft, inspect it and finish a matching incomplete release manually, or choose a new version.

Only main is accepted for Windows releases. QNAP_Native and the existing 0.1a release are unaffected. Windows CI on main is now manual-only.

## Validation scope

Local automated tests do not substitute for installation, interactive tray testing, or physical tape/disk/changer interoperability. Building neither installs the service nor changes machine-wide mappings. The registry self-test uses a temporary HKCU key.
