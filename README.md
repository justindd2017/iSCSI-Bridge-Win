# iSCSI-Bridge-Win

<img src="Assets/iSCSI-Bridge-Win.png" alt="iSCSI-Bridge-Win icon: geometric bridge and two connected nodes" width="128" height="128" />

A Windows 11 x64 service that exports physical SCSI/SAS devices over iSCSI, including LTO tape drives and medium changers. Uses native Windows SCSI pass-through rather than emulating a disk image.

**Experimental — version 0.1c-dev.** Intended for trusted storage networks and testing. Do not use for irreplaceable data without validating the complete workflow.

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

## Download and install

Download an installer from the [Releases page](https://github.com/justindd2017/iSCSI-Bridge-Win/releases), or build the latest main branch locally using the [local Windows workflow](LOCAL-BUILD.md). Run iSCSI-Bridge-Win-Setup-x64.exe as administrator. GitHub Actions is manual-only on main while CI credits are exhausted.

The installer is self-contained; Visual Studio, .NET SDK and Inno Setup are not required on the target computer. The 0.1a baseline remains available on its [release page](https://github.com/justindd2017/iSCSI-Bridge-Win/releases/tag/0.1a). Local development builds are generated in dist; the local release script publishes new tagged releases. See [0.1b release notes](RELEASE-NOTES-0.1b.md).

The installer creates the delayed-automatic LocalSystem service **iSCSI-Bridge-Win** (display name **iSCSI-Bridge-Win**), starts it, and adds the Start menu shortcut **iSCSI-Bridge-Win → Configure and list targets**. Default installation directory: C:\Program Files\iSCSI-Bridge-Win.

### In-place upgrade

1. Unmount LTFS and other filesystems, finish physical I/O, and disconnect all iSCSI initiators. Close or save any open settings windows.
2. Run the newer iSCSI-Bridge-Win-Setup-x64.exe as administrator. No manual uninstall is required. Setup recognizes the existing service, retains its installation directory and, for already-renamed installations, its SCM registration, closes the installed tray and waits for the old service process to exit before replacing files. An already-running service is restarted; an intentionally stopped service remains stopped. Fresh installs start automatically.
3. Reopen the tray and reconnect initiators when installation is complete.

For an unattended deployment, after coordinating downtime:

    iSCSI-Bridge-Win-Setup-x64.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG

Setup checks the existing service executable path and account, refuses a conflicting installation or a busy configuration helper, and never force-terminates a service executing physical I/O. A stop or startup failure is reported. If installation is canceled before copying, Setup attempts to resume the previously running service. If file replacement or startup fails, rerun Setup after correcting the error; automatic binary rollback is not implemented.

The installer retains the existing AppId, device mappings, configuration, logs, DPAPI credentials and initiator settings. For upgrades from 0.1a/0.1b, the old IscsiTargets service is stopped, its startup mode and dependencies carried to the new iSCSI-Bridge-Win service, and the old registration removed after the replacement starts (or remains stopped if it was stopped before). Custom SCM ACLs, failure actions and other advanced service settings are not migrated. Setup refuses to rename a service with dependent services. The existing installation directory is retained; fresh installs use C:\Program Files\iSCSI-Bridge-Win. Legacy config and registry mappings are copied into the new ProgramData and registry locations when absent, and the old copies are retained as backups. The original iSCSI target IQNs are intentionally unchanged so saved initiator connections remain valid. The service reconciles its own firewall/IPsec rules at startup. The tray starts at sign-in, and interactive Setup offers to launch it immediately.

### Uninstall

Disconnect all initiators and unmount filesystems first, then uninstall through Windows Settings → Apps → Installed apps. Setup stops the service before removing its managed firewall policy and service registration. Configuration, credentials and mappings remain available for reinstall.

**Upgrading from 0.1.6 or earlier:** IQNs now include readable device identity, so old hash-only target connections must be rediscovered. SATA disks are no longer exported.

## Supported devices

| Device | Eligibility |
| --- | --- |
| SCSI/SAS tape drives | Supported transport |
| SCSI/SAS medium changers | Supported transport |
| SCSI/SAS disks | Only while offline on the target host |
| SATA/ATA disks, including behind SAS/RAID | Excluded when reported as SATA/ATA |
| USB, NVMe, iSCSI and RAID-only devices | Excluded |

Devices whose bus type is unavailable or unknown may qualify through a confirmed SCSI/SAS adapter descriptor. Eligibility depends on what the Windows storage stack reports. Hardware and driver compatibility must still be tested.

The service requires a read/write native Windows device handle with no sharing before acknowledging a successful normal iSCSI login. If the device is already in use or the driver refuses an exclusive open, login fails; there is no shared-open fallback. Discovery does not reserve hardware. The handle is retained throughout the session and released on logout or connection failure after any in-flight physical command returns. This policy applies equally to disks, tape drives and changers.

The service discovers devices automatically using SetupAPI and DOS device aliases, deduplicates by SCSI address when available, and publishes selected eligible targets. It does not offline disks automatically. Never bring an exported disk online on the target host while connected.

## Tray application and persistent device mappings

The installer adds the iSCSI-Bridge-Win tray at Windows sign-in and Start menu shortcuts. The same custom icon is embedded in the service and tray executables, notification-area icon, settings windows, installer and installed-app entry. The local build checks that the embedded tray icon decodes correctly before packaging. Double-click the tray icon or choose **Manage device mappings**. Both settings windows open without elevation. Review and edit locally, then Apply requests administrator approval for the specific change. Canceling UAC leaves unsaved edits intact. Network settings are displayed from a read-only registry projection; the private configuration and logs remain administrator/SYSTEM-only.

- Check devices to advertise them as iSCSI targets. Checked but disconnected devices remain unreserved.
- Uncheck devices to remove their export. If connected, unmount and disconnect first. The manager warns before forcibly removing a connected mapping; the service closes its session and releases the native handle when outstanding physical I/O returns. This can interrupt an active filesystem and should not be used as a normal eject procedure.
- Apply saves an atomic REG_MULTI_SZ value named EnabledTargets under HKLM\SOFTWARE\iSCSI-Bridge-Win (64-bit registry). The value persists across reboot, service restart and uninstall/reinstall. Missing value preserves the pre-upgrade automatic export policy and legacy DisabledTargets; applying creates an explicit allowlist, including an empty list if no devices are checked. The explicit list replaces the old JSON DisabledTargets policy, but never bypasses hardware eligibility checks.
- New devices are not exported automatically after an explicit selection is saved. A missing/offline selected device remains in the list until removed. Hardware reenumeration can change an IQN; review and select the new identity rather than automatically mapping different hardware.
- The service checks mappings before login and physical commands, and polls active mappings every 500 ms. There is no service restart for mapping changes. A physical SCSI command in progress is not canceled.
- The read-only tray status uses a service-published registry inventory; a stale inventory is marked unavailable. Only administrators/SYSTEM can modify the mapping key under normal Windows registry permissions.
- Exiting the tray does not stop the Windows service or change the saved mappings. Uninstall removes the tray startup entry but preserves device mappings.

## Connect to a target

### Same computer (loopback)

1. Open the tray device mapping manager, check the desired devices and apply. The existing command-line management shortcut can also list physical targets.
2. Open Windows **iSCSI Initiator** (iscsicpl.exe). Start the Microsoft iSCSI Initiator service if prompted.
3. On the Discovery tab, add the portal 127.0.0.1, TCP port 3260.
4. On the Targets tab, refresh, select the desired IQN and connect.
5. Verify the device appears in Device Manager.

The original physical device remains visible locally. **Do not mount or operate the physical tape and its iSCSI instance concurrently.** They are the same mechanism. For disks, keep the target-side physical disk offline.

### Separate initiator computer

Open **Network and firewall settings** in the tray (administrator approval only on Apply). Check one or more local interface/IP entries, or check **All interfaces** to listen on IPv4 and IPv6 wildcards, including addresses added after startup. Multiple addresses on the same adapter can be selected individually. Selected non-wildcard addresses must remain assigned; at startup the service waits up to 45 seconds for them. Use stable IPs/DHCP reservations or the explicit all-interface mode. Corresponding loopback listeners remain available.

Enter exact IPv4/IPv6 initiator addresses, CIDR prefixes (192.168.10.0/24, fd00:1234::/64), or IPv4 address/dotted netmask (192.168.10.0/255.255.255.0). Mixed families are supported; /0 allows all addresses of its family. **Allow any initiator IP** explicitly removes the source-IP restriction for both families. An empty allowlist without Any IP denies remote initiators. IPv6 link-local local bindings require the Windows scope ID; enter remote IPv6 addresses without zone IDs. Link-local initiator policies apply across the selected listening interfaces. Use the remote client's interface scope ID in a link-local discovery portal. The service omits its machine-local scope ID from advertised target addresses; link-local initiator support may require manually specifying the scoped portal. Routable IPv6 addresses are preferred.

The application maintains a Windows Firewall inbound TCP allow rule scoped to the service executable, configured port, selected local addresses (or all for wildcard mode) and authorized remote addresses/networks (or any when explicitly chosen). Domain and Private profiles are enabled by default; Public is opt-in. Other firewall rules and Group Policy may still block access. Local-only/empty remote settings remove the managed allow rule. Do not expose the service on untrusted networks; authentication and encryption are independently configurable.

Settings persist in config.json; the original BindAddress remains a migration fallback for older single-address configurations, and explicit BindAddresses/BindAllInterfaces take precedence. Apply starts or restarts the service; unmount and disconnect initiators first.

Elevated command-line examples (replace example addresses with actual values):

    iSCSI-Bridge-Win.exe --configure-network "192.168.10.50,fd00:1234::50" 3260 private 192.168.10.0/24 fd00:1234::/64
    iSCSI-Bridge-Win.exe --configure-network "*" 3260 private 192.168.10.0/255.255.255.0 fd00:1234::/64
    iSCSI-Bridge-Win.exe --configure-network "*" 3260 private "*"

Quote a comma-separated binding list or wildcard in PowerShell. The last example accepts any initiator; use only on an isolated trusted network. Use all instead of private to deliberately include Public firewall profiles.

From the remote Windows host:

    Test-NetConnection 192.168.10.50 -Port 3260
    Test-NetConnection fd00:1234::50 -Port 3260

Then add the selected IP and port as a discovery portal. The iSCSI discovery response brackets IPv6 addresses. Check tray device mappings if the portal connects but no targets are listed.

The default bind address is loopback only. IP allowlisting alone is not authentication. Do not expose the service to the Internet.

### CHAP and IPsec (Windows Initiator)

Open Network and firewall settings without elevation; the saved CHAP and IPsec modes are visible. Edit CHAP / IPsec requests elevation only for editing credentials and applying privileged changes.

- None, OneWay and Mutual CHAP (RFC 7143, algorithm 5) are supported. Configure a forward CHAP username and a 12–15 printable ASCII secret. Mutual requires a separate reverse username and different reverse secret. On the Windows initiator, select Advanced on the target connection, enable CHAP, enter the forward name/secret, and for mutual authentication configure the reverse secret in Configuration → CHAP and enable mutual authentication. Configure matching discovery CHAP in Add Target Portal → Advanced if discovery authentication is required. Unauthenticated discovery is the default even when normal-session CHAP is enabled.
- IPsec Off, Psk (IKEv1 PSK) or SystemPolicy (Windows default machine authentication policy) are supported as independent options. Psk creates scoped native Windows transport IPsec policy and encrypted/authenticated inbound firewall rules, with ESP AES256/SHA256 or AES128/SHA1 proposals. Enter the matching key in Windows iSCSI Initiator Configuration → IPsec, select IPsec when adding the portal, or configure matching Windows IPsec connection-security policy on the initiator. SystemPolicy requires compatible domain/certificate or other Windows machine authentication on both hosts. No iSCSI payload encryption or TLS extension is invented.
- CHAP secrets and the bridge's copy of the IPsec PSK are protected at rest with Windows machine-scope DPAPI inside the private administrator/SYSTEM-only config.json (not in the readable registry projection or process arguments). Back up secrets separately before moving configuration to a different Windows machine. Windows IPsec PSK policy can store PSKs in plaintext; prefer machine authentication when available. Do not disclose config.json or export policy without protecting it.
- Required IPsec creates scoped inbound/outbound Require rules and an encryption-required firewall allow rule; existing domain policies and firewall settings can interfere. Validate with Get-NetIPsecQuickModeSA and a negative plaintext connection test. Loopback is not an encrypted network path. Uninstall removes the bridge's own rules and sets.
- Authentication is required before claiming a device. Applying security restarts the service; disconnect initiators first. The required-IPsec modes are service-only; console mode refuses to start rather than bypassing the installed policy. Actual Windows CHAP/mutual and IPsec interoperability must be tested on hardware before use.

### Target names and device identity

Example IQN:

    iqn.2026-12.local.iscsitargets:tape.quantum.ultrium-5.example0001.0123456789abcdef01234567

The name includes device class, vendor, model, serial number (or cached VPD page 83 logical-unit identifier when serial is unavailable), and a 24-character path hash to distinguish duplicates. Missing identity fields are tolerated. Hardware reenumeration or changes in available metadata may change the IQN.

SCSI INQUIRY and VPD responses are passed through unchanged. This preserves vendor-specific driver matching but means local and loopback tape instances can have identical descriptions and serials in LTFS. For reliable differentiation, use a separate initiator computer or software that can select a specific Windows tape device path. Do not disable the native device in Device Manager; the bridge needs it.

## LTFS on Windows

The Windows iSCSI initiator may require larger transfer limits for LTO/LTFS. A Quantum ULTRIUM 5 passed xTalk LTFS_HBA_Ready on both native SAS and loopback iSCSI after the following settings were applied and Windows rebooted.

| Initiator registry parameter | Value (decimal) | Size |
| --- | ---: | --- |
| MaxTransferLength | 1048576 | 1 MiB |
| MaxBurstLength | 1048576 | 1 MiB |
| FirstBurstLength | 1048576 | 1 MiB |
| MaxRecvDataSegmentLength | 4194304 | 4 MiB |

Run the installed utility on the **initiator**, in elevated PowerShell. For an upgraded installation, substitute the retained installation directory in the examples. Report existing settings first:

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:ProgramFiles\iSCSI-Bridge-Win\Configure-LtfsInitiator.ps1"
~~~

For a separate initiator, copy the script to that computer and substitute its local path; the target service does not need to be installed there.

Disconnect **all** iSCSI sessions before applying the settings:

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:ProgramFiles\iSCSI-Bridge-Win\Configure-LtfsInitiator.ps1" -Apply
~~~

The utility backs up affected Parameters registry keys and records originally absent values under an IscsiInitiatorBackup-* directory in the current user's profile. Settings are system-wide, not per target. Reboot Windows, rediscover/connect, and repeat xTalk LTFS_HBA_Ready. The installer never applies these changes automatically.

To undo, disconnect sessions, restore the saved registry values, remove values recorded as originally absent, and reboot. For additional guidance see [Quantum iSCSI installation documentation](https://qsupport.quantum.com/kb/flare/content/Scalar_i6/docCenter/iSCSI_Install.htm).

## Management and troubleshooting

Open the Start menu management shortcut for listing devices, configuring network access, starting/stopping the service, viewing configuration and logs, or toggling SCSI tracing.

Alternatively, use elevated PowerShell:

~~~powershell
$exe = "$env:ProgramFiles\iSCSI-Bridge-Win\iSCSI-Bridge-Win.exe"
& $exe --list
& $exe --diagnose
Get-Service iSCSI-Bridge-Win
~~~

Discovery diagnostics include device and adapter buses, SCSI addresses, metadata query failures, duplicate suppression and offline status. The list describes physical eligibility; disabled targets in configuration are not published.

Configuration: C:\ProgramData\iSCSI-Bridge-Win\config.json

~~~json
{
  "BindAddress": "127.0.0.1",
  "Port": 3260,
  "AllowedClients": [],
  "IdleProbeSeconds": 30,
  "ProbeTimeoutSeconds": 15,
  "IoTimeoutSeconds": 30,
  "TraceScsi": false,
  "DisabledTargets": []
}
~~~

### Connection timeout and reservation release

All exported devices use the same timeout policy. Normal sessions receive an iSCSI NOP-In heartbeat after IdleProbeSeconds of inactivity (default 30 seconds). A responding initiator remains connected indefinitely; if no complete incoming PDU arrives within ProbeTimeoutSeconds (default 15 seconds), the session is closed and exclusive ownership is released. TCP keepalive also detects failed network paths (idle interval configured above, 5-second interval, 3 retries). Login, discovery, individual Data-Out reads and network writes use IoTimeoutSeconds (default 30 seconds). A network write that stalls while sending a heartbeat may extend the nominal 45-second idle detection time. Clean logout and detected TCP closure release ownership without waiting for the heartbeat.

An active synchronous physical SCSI command is not interrupted by the idle timer. The existing physical command timeout is 180 seconds, subject to driver behavior; a dead connection cannot release the handle until the command returns. No device reset or automatic media operation is performed on timeout. These values are configurable in config.json and take effect after restarting the service. Older configurations use defaults for missing fields.

Add IQNs to DisabledTargets to suppress individual exports. Legacy hash-only disabled IQNs remain recognized. Restart the service after changing configuration, with clients disconnected.

For a failed command or LTFS operation, disconnect clients, enable tracing and restart the service:

~~~powershell
& $exe --trace on
Restart-Service iSCSI-Bridge-Win
~~~

Reconnect, reproduce the issue, then inspect:

~~~powershell
Get-Content "$env:ProgramData\iSCSI-Bridge-Win\service.log" -Tail 200
~~~

The log contains login stages and negotiation, device-open failures, CDBs, transfer lengths, SCSI status/sense, pass-through Win32 errors and elapsed times. Tape payloads are not logged. Errors are logged even with command tracing disabled. Logs rotate at approximately 4 MiB into service.log.old.

After diagnosis, disconnect clients and run:

~~~powershell
& $exe --trace off
Restart-Service iSCSI-Bridge-Win
~~~

### Known issues and validation

- xTalk LTFS_HBA_Ready passed on native SAS and loopback iSCSI for Quantum ULTRIUM 5 after initiator tuning.
- Earlier xTalk SCSI_Interconnect_LTO5 failed because WRITE BUFFER was rejected by an opcode denylist. That denylist has been removed; physical retest is still required.
- HPE StoreOpen 3.5.0 successfully formatted, mounted, wrote several GB to and ejected an LTFS cartridge over loopback iSCSI. Read-back integrity, sustained performance, remote operation and recovery remain to be validated. Use expendable media for tests.

## Protocol and safety limitations

SCSI commands are not filtered by opcode or purpose. REPORT LUNS is generated locally for the virtual single-LUN target. Other supported CDBs are forwarded to the Windows physical-device driver using IOCTL_SCSI_PASS_THROUGH_DIRECT. Authorized initiators can issue firmware, erase, format and security commands if supported by the device. Restrict access accordingly.

- Maximum command transfer: 16 MiB, further limited by the physical adapter.
- Negotiated burst: up to 4 MiB; individual PDU data segments: up to 1 MiB. Initiators may negotiate smaller limits.
- Up to 16-byte CDBs; no splitting of physical tape records.
- One normal session per exported target; no multipath or concurrent access to the same mechanism.
- CHAP is supported; optional IPsec uses Windows policy. No iSCSI TLS extension, bidirectional commands, AHS, digests, discovery continuation, task abort/reset or recovery beyond ERL0.
- Disconnecting an initiator cannot cancel an in-flight synchronous physical SCSI command. Native exclusive handles are enforced by the Windows driver; they are not a SCSI persistent reservation and cannot guarantee exclusion of kernel or alternate adapter paths. Disks whose drivers reject exclusive opens are not connected.

Implementation references: [RFC 7143](https://www.rfc-editor.org/rfc/rfc7143) and [Windows SCSI pass-through](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddscsi/ni-ntddscsi-ioctl_scsi_pass_through_direct).
