# iSCSI-Bridge-QNAP

Experimental native QPKG for QTS 5.x x86-64. This branch includes the Linux SG_IO tape backend, live device mappings, IPv4/IPv6 network configuration, CHAP and a native HTTPS administration screen. NAS storage-pool disks and the built-in QNAP iSCSI service are not modified.

For the current Windows version, use [main](https://github.com/justindd2017/iSCSI-Bridge-Win/tree/main). The Windows source retained on this branch is historical; do not build it for current Windows releases.

## Local builds (no GitHub Actions credits required)

Build on your own computer; neither build requires physical SCSI hardware. Both branches use SHA-256 Git objects. Use a recent Git version supporting SHA-256; keep separate working directories for Windows and QNAP to avoid mixing platform-specific output. All commands below start from the corresponding repository root unless otherwise noted.

| Platform | Branch | Build host | Output |
| --- | --- | --- | --- |
| Windows x64 | main | Windows PowerShell, .NET SDK, Inno Setup 6 | dist/iSCSI-Bridge-Win-Setup-x64.exe |
| QNAP QTS x86-64 | QNAP_Native | Linux or WSL2, Docker, QDK 2.5.3 | QNAP/dist/*.qpkg |

### Windows: build locally

Install missing prerequisites in PowerShell (a compatible .NET 9 SDK already installed is sufficient; the service targets .NET 8):

~~~powershell
winget install --id Git.Git -e
winget install --id Microsoft.DotNet.SDK.8 -e
winget install --id JRSoftware.InnoSetup -e -s winget
# Required only to publish a release:
winget install --id GitHub.cli -e
~~~

Open a new PowerShell window. For a **new checkout only**, run from its parent directory:

~~~powershell
mkdir iSCSI-Bridge-Win
cd iSCSI-Bridge-Win
git init --object-format=sha256 -b main
git remote add origin https://github.com/justindd2017/iSCSI-Bridge-Win.git
git fetch origin
git checkout -B main origin/main
git branch --set-upstream-to=origin/main main
~~~

For an existing checkout, do not initialize again. Use the main branch, with a clean working tree:

~~~powershell
git switch main
git rev-parse --show-object-format
dotnet --list-sdks
git pull --ff-only
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Local-Build.ps1
~~~

The object format should be sha256. For subsequent builds, Local-Build.ps1 -Pull combines the fast-forward pull and build. Omit -Pull to test uncommitted source edits. The build cleans the generated publish and dist directories, compiles the service and tray, runs the self-tests and creates the installer with its SHA-256 checksum. It does not install the service. To specify a nonstandard Inno Setup location:

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Local-Build.ps1 -InnoSetupPath "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
~~~

Installer: **dist\iSCSI-Bridge-Win-Setup-x64.exe**. Run it elevated only when ready to install; disconnect initiators before upgrading. Visual Studio users can open iSCSI-Bridge-Win.sln on main. The repository's global.json allows a compatible newer SDK, and Directory.Build.props disables the SDK's incompatible SHA-256 Git metadata queries.

### Windows: publish a release locally

Only needed when publishing to GitHub, not for ordinary local builds. Authenticate using an account with write access, and configure Git commit identity if needed:

~~~powershell
gh auth login --hostname github.com --git-protocol https
gh auth setup-git
git config user.name "Your Name"
git config user.email "Your GitHub commit email"
~~~

From a clean main checkout, or with reviewed intended changes staged and no unstaged/untracked changes:

~~~powershell
git pull --ff-only
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Local-Release.ps1 -Version 0.1c
~~~

Use an unused version number; 0.1c is an example. If publishing staged changes, omit the pull command (the release script fetches and checks the remote) and supply -CommitMessage. Optional -Prerelease and -Notes parameters are supported. The script rebuilds with the selected version, runs tests, commits/pushes if necessary, creates a tag on the tested commit and uploads the installer, SHA256SUMS.txt and build-info.json. Existing tags/releases are not overwritten. See [detailed Windows build, release and recovery instructions](https://github.com/justindd2017/iSCSI-Bridge-Win/blob/main/LOCAL-BUILD.md).

### QNAP: build a QPKG locally

Run these commands in an x86-64 Linux environment (Ubuntu/Debian or WSL2, not directly on the NAS or in Windows PowerShell). Docker must be installed and running; with Docker Desktop, enable WSL integration for the chosen distribution. Verify docker info succeeds without sudo. Use Python 3.12 or later for the package verifier's tar extraction filter.

Install dependencies and the pinned QNAP Development Kit (QDK 2.5.3) on Debian/Ubuntu:

~~~bash
sudo apt-get update
sudo apt-get install -y git curl python3 binutils
docker info
python3 --version
curl -fL https://github.com/qnap-dev/QDK/releases/download/v2.5.3/qdk_2.5.3_amd64.deb -o /tmp/qdk_2.5.3_amd64.deb
echo '17b3841b7d4590a4ee025844ba583304b5e3c497d9fa8934d5175131d3908022  /tmp/qdk_2.5.3_amd64.deb' | sha256sum -c && sudo apt-get install -y /tmp/qdk_2.5.3_amd64.deb
command -v qbuild
~~~

For a **new checkout only**, preferably in the Linux filesystem rather than /mnt/c in WSL:

~~~bash
mkdir -p ~/src/iSCSI-Bridge-QNAP
cd ~/src/iSCSI-Bridge-QNAP
git init --object-format=sha256 -b QNAP_Native
git remote add origin https://github.com/justindd2017/iSCSI-Bridge-Win.git
git fetch origin
git checkout -B QNAP_Native origin/QNAP_Native
git branch --set-upstream-to=origin/QNAP_Native QNAP_Native
~~~

In an existing QNAP checkout:

~~~bash
git switch QNAP_Native
git pull --ff-only
bash QNAP/Build-Qpkg.sh
~~~

The script uses a .NET 10 Alpine SDK Docker image to build a static musl x64 NativeAOT executable, runs hardware-independent tests, verifies the binary's static linkage, builds the QPKG using QDK and verifies/exercises the extracted package. No separate .NET SDK is required on the Linux host or QNAP. The first build requires Internet access to download the image and build dependencies.

Output: **QNAP/dist/*.qpkg**. Identify the newly built package by version and timestamp; older outputs may remain. Install it manually through QTS App Center. For NAS setup, HTTPS administration, authentication, firewall/IPsec requirements and hardware limitations, see [QNAP instructions](https://github.com/justindd2017/iSCSI-Bridge-Win/blob/QNAP_Native/QNAP/README.md).

Windows Local-Release.ps1 is not a QNAP release script. QNAP packaging is local; publishing a QNAP release separately requires a distinct tag and the tested QPKG. Hosted builds are manual-only on both branches. A successful build is not proof of actual QTS/Windows hardware, CHAP/IPsec, or upgrade interoperability.

## QNAP installation and configuration

See the [QNAP-specific documentation](QNAP/README.md) for installation, HTTPS management access, supported SAS hardware, security configuration, and troubleshooting. Disconnect initiators and unmount LTFS before upgrading. QNAP build and device interoperability require local verification.
