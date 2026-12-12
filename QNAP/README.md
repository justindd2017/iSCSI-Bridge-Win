# iSCSI Targets for QNAP QTS (x86-64)

Parallel experimental QPKG build of the Windows iSCSI Targets Service. Intended for a QNAP TS-873 or comparable Intel/AMD x86-64 NAS running QTS 5.x with a supported PCIe SAS HBA and an attached LTO tape drive.

The same iSCSI protocol source is compiled with a separate Linux SG_IO backend. The package does not require Container Station, Entware, a separately installed .NET runtime or changes to the built-in QNAP iSCSI daemon. A static musl NativeAOT executable is built on CI (not on the NAS). Docker is a build-time dependency only.

## Prerequisites and hardware verification

Before installing a card, check PCIe slot fit, power/cooling, SAS cabling and the specific QTS kernel's HBA driver support. QNAP's product specification does not establish support for arbitrary SAS HBAs. This package cannot make an unsupported HBA visible or supply a compatible kernel module.

For example, a SAS HBA using mpt2sas/mpt3sas with an external SAS connection is a candidate, not a tested compatibility claim. Connect a powered SAS tape enclosure, enable SSH temporarily and inspect the NAS as administrator:

~~~sh
uname -m
uname -r
lspci -nnk
ls -l /dev/sg* /dev/nst*
ls /sys/class/scsi_generic
for h in /sys/class/scsi_host/host*/proc_name; do echo "$h: $(cat "$h")"; done
~~~

The NAS must already expose the tape as both a SCSI generic node (/dev/sgN) and a non-rewinding tape node (/dev/nstN). The QTS kernel must include the sg and st drivers. If supported modules are present but not loaded, have the NAS administrator load them using the appropriate QTS procedure; do not load unrelated modules or modify the NAS kernel. No automatic kernel changes are made.

## Install

1. Open [QNAP CI builds](https://github.com/justindd2017/iSCSI-Bridge-Win/actions/workflows/iscsi-targets-qnap.yml).
2. Download the IscsiTargets-QNAP-x86_64 artifact from a successful run, extract the ZIP, and select the .qpkg file.
3. In QTS App Center use Install Manually and select the package. This is a private unsigned development package, not QNAP-certified. QTS may require explicit approval of an unsigned package; review the source and artifact before approval. Restore any temporary App Center policy change afterward.
4. Start/stop through App Center or the service script. No web UI is implemented.

By default the listener binds only to 127.0.0.1:3261 and exports nothing. The alternate port avoids the usual built-in iSCSI port 3260. QNAP's existing storage service and NAS disks are untouched.

## Configure the physical tape export

In an administrator SSH shell:

~~~sh
BASE=$(/sbin/getcfg IscsiTargetsQnap Install_Path -f /etc/config/qpkg.conf)
"$BASE/IscsiTargets" --list
~~~

Copy the exact readable IQN for the supported tape drive from the listing. The device must be reported as available. Edit /etc/config/IscsiTargetsQnap/config.json as administrator, using the NAS's storage-network IP and the intended Windows initiator IP. Example (replace every example address and target name):

~~~json
{
  "BindAddress": "192.168.10.50",
  "Port": 3261,
  "AllowedClients": ["192.168.10.100"],
  "AllowedTargets": [
    "iqn.2026-12.local.iscsitargets:tape.quantum.ultrium-5.example0001.examplehash"
  ],
  "DisabledTargets": [],
  "TraceScsi": false,
  "IdleProbeSeconds": 30,
  "ProbeTimeoutSeconds": 15,
  "IoTimeoutSeconds": 30
}
~~~

Only explicitly allowed eligible tapes can be connected. IQNs use sysfs vendor/model, cached VPD page 80 serial or page 83 identifier, and a hash of SCSI address and identity. A reenumeration can change an IQN; verify the new identity before authorizing it. Original SCSI INQUIRY responses are passed through.

Disconnect all clients before restarting:

~~~sh
"$BASE/IscsiTargetsQnap.sh" restart
"$BASE/IscsiTargetsQnap.sh" status
tail -n 100 /etc/config/IscsiTargetsQnap/service.log
~~~

Restrict TCP 3261 to the authorized client addresses in the NAS firewall/QuFirewall or the dedicated storage network. No CHAP or encryption is implemented. Never expose it to untrusted networks.

On Windows, open iSCSI Initiator, add the NAS IP and TCP **3261** as a discovery portal, select the tape IQN and connect. Install the appropriate vendor tape driver. If necessary follow the [Windows initiator LTFS tuning instructions](../README.md#ltfs-on-windows).

## Exclusivity and disconnects

Before acknowledging a normal login, the backend opens the generic SCSI device with O_RDWR | O_EXCL | O_NONBLOCK and also holds the matching non-rewinding tape device open. This prevents competing sg and ordinary st/nst opens on drivers that honor those semantics. There is no shared-open fallback. Discovery uses sysfs metadata and never claims a tape. The service refuses a tape when the st node is missing, rather than claiming only sg and leaving an unguarded ordinary tape path.

Linux sg exclusivity by itself does not exclude st, bsg, other driver paths, privileged kernel commands or other SAN initiators. This is not a hardware persistent reservation. Do not operate a locally attached tape concurrently via other paths. Physical exclusion has to be verified with the actual QTS drivers.

All shared protocol timeout rules apply: responsive idle sessions are retained, missed heartbeats normally release the claim in 45 seconds, and an outstanding physical command keeps its handle until the kernel returns (180-second SG_IO timeout, subject to driver behavior). Stop sends SIGTERM and waits for active sessions to drain rather than forcibly killing a tape command. No reset or media operation is issued automatically.

## Scope and validation

- First QNAP backend: SAS sequential-access tape devices only. All disks (including NAS storage-pool disks) and medium changers are deliberately excluded pending a separate Linux ownership implementation. Windows disk/changer support is unchanged.
- Transparent SG_IO CDB forwarding, SCSI status/sense and residual reporting; REPORT LUNS describes the virtual single LUN.
- Shared transfer limits: 16 MiB command, 4 MiB burst, 1 MiB PDU; hardware/kernel may impose smaller limits.
- The package is x86-64 only; QTS 5.x is the target, not a claim that all QTS versions/kernels support the runtime or HBA.
- Windows hardware LTFS tests do not establish QNAP compatibility. Validate actual NAS install, HBA discovery, exclusive opens, xTalk interconnect, LTFS format/write/read-back/eject and reconnect on expendable media.
- Root-level SCSI command access is powerful; only trusted clients may be authorized.

## Upgrades and troubleshooting

Unmount/eject and disconnect clients before replacing the package. Config and logs are stored in /etc/config/IscsiTargetsQnap, outside the package directory, and are not intentionally deleted at uninstall. Back them up before upgrades. No storage pool or native iSCSI settings are modified.

For diagnostics set TraceScsi to true, restart with clients disconnected, reproduce, and inspect service.log. startup.log captures launch-time failures. If the listener cannot bind, choose another unused port, change the client portal and restart. If no tape is discovered, inspect the QTS driver and device nodes first.

## Build

On an x86-64 Linux build machine with Docker, binutils and QNAP QDK 2.5.3 installed:

~~~sh
bash Build-Qpkg.sh
~~~

The build compiles the shared protocol with the Linux backend, checks the native SG_IO structure layout and VPD parser, runs the shared synthetic discovery, exclusivity, heartbeat and large-transfer tests, verifies the executable has no dynamic interpreter/dependencies, and calls QDK qbuild to create a genuine QPKG. CI uploads the resulting package without publishing a GitHub release.

References: [QNAP QDK](https://github.com/qnap-dev/QDK), [TS-873 specifications](https://www.qnap.com/en-us/product/ts-873/specs/hardware/ts-873-8g), [Linux SCSI tape driver](https://www.kernel.org/doc/html/latest/scsi/st.html).
