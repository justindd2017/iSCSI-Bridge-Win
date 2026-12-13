# iSCSI-Bridge-QNAP (QTS x86-64)

Experimental QPKG for QTS 5.x on x86-64 NAS hardware such as TS-873 with a supported SAS HBA and tape drive. This port incorporates the Windows listener, device mapping/revocation, dead-peer detection and CHAP improvements. The Linux SG_IO backend deliberately exports only eligible SAS tape devices, not NAS disks or medium changers. Existing QNAP built-in iSCSI and storage pools are not modified.

## Install and open the configuration screen

Install the locally built .qpkg from App Center > Install Manually; review unsigned-package warnings. The package retains its original internal ID IscsiTargetsQnap so configuration and QPKG upgrade detection remain intact. Display name: iSCSI-Bridge-QNAP.

The embedded HTTPS administration page defaults to 127.0.0.1:8448, separate from the default iSCSI listener 127.0.0.1:3261. No remote tape export is enabled by default.

In an administrator SSH shell on the NAS:

~~~sh
BASE=$(/sbin/getcfg IscsiTargetsQnap Install_Path -f /etc/config/qpkg.conf)
"$BASE/IscsiTargetsQnap.sh" admin-token
~~~

The random token is the password for user admin. Do not share it. For safe initial access from a computer, use an SSH tunnel:

~~~sh
ssh -L 8448:127.0.0.1:8448 admin@NAS-IP
~~~

Browse to https://localhost:8448/ and verify the self-signed TLS certificate fingerprint against service.log (HTTPS administration endpoint line) before entering the token. The package declares an HTTPS App Center link on port 8448. To open the screen directly from the NAS address instead, explicitly select a trusted management interface using SSH, after disconnecting clients:

~~~sh
"$BASE/IscsiTargetsQnap.sh" admin-bind 192.168.10.50
"$BASE/IscsiTargetsQnap.sh" restart
~~~

Substitute the actual NAS management IP; no wildcard admin binding is accepted. Use HTTPS only, restrict 8448 to administrator hosts in QuFirewall, and verify the certificate. The App Center link should open that endpoint when the selected address matches the NAS address used in QTS. It is a separate authenticated web UI, not QTS single sign-on. App Center URL behavior needs testing on QTS.

## Configuration screen

- Physical tape list with current eligibility, selected mappings and reservation state. Check eligible devices to export; uncheck to revoke the mapping live. Disconnect and unmount first to avoid interrupting physical I/O.
- Check one or more IPv4/IPv6 addresses, or All interfaces. TCP port defaults to 3261 to avoid the built-in service on 3260. Set exact remote client IPs, CIDRs, IPv4 dotted netmasks, or explicit any-IP. Empty client list denies remote initiators.
- CHAP None, OneWay, Mutual, optional discovery CHAP; matching Windows initiator credentials, 12–15 printable ASCII secret characters, distinct forward and reverse secrets. Blank password fields retain current credentials. Authentication precedes physical reservation.
- Required IPsec transport ESP option. This uses Linux socket-level XFRM policies on the iSCSI listeners and accepted connections, not an invented iSCSI encryption extension. **External IKE configuration is required.** Provision matching encrypted AES ESP transport-mode policies/SAs with a compatible QTS-supported IPsec implementation or separately installed strongSwan and configure Windows initiator IPsec accordingly. A Windows-compatible IKEv1 PSK may be provisioned there; the QPKG does not install an IKE daemon or modify NAS VPN configuration. This mode fails listener startup if the kernel refuses policy installation. Test actual encrypted and rejected plaintext connections before use. Kernel/driver availability and negotiated cipher enforcement must be verified on the NAS.
- Apply mappings without restarting the listener; apply networking/security after disconnecting clients, which drains and restarts the iSCSI listener with rollback on bind/policy failure. HTTPS administration remains available while the data listener restarts. Configuration survives reboot and QPKG upgrades. External manual edits to network settings require restart.

The QPKG does not alter QuFirewall, QTS firewall rules, routing or native iSCSI configuration. Restrict both the iSCSI port and administration port using QuFirewall or an isolated network. The application's source-address allowlist is enforced independently. No Internet exposure.

Configuration, CHAP secrets, token, TLS key and logs reside in /etc/config/IscsiTargetsQnap (directory mode 0700; private files mode 0600). CHAP secrets are stored in root-only config.json, not DPAPI, which is Windows-specific. Protect backups. Do not copy the admin token or certificate private key into Git. To rotate the admin credential, stop the package, remove admin.token as root, start it and retrieve the replacement token. Keep the certificate stable unless intentionally rotating it.

## Hardware and operation

Check uname -m, lspci -nnk, /dev/sg*, /dev/nst*, and /sys/class/scsi_host/host*/proc_name. The supported Linux sg and st drivers must already be available. The package cannot supply NAS kernel modules. Both matching sg and non-rewinding tape nodes must exist. Exclusive sg and st opens are required before normal login succeeds. This does not protect against every alternate driver path, privileged kernel commands or other SAN initiators; do not access the same tape locally while mapped.

~~~sh
"$BASE/iSCSI-Bridge-QNAP" --list
"$BASE/IscsiTargetsQnap.sh" status
tail -n 100 /etc/config/IscsiTargetsQnap/service.log
~~~

Windows: add the NAS storage IP and configured port (default 3261) as a discovery portal. Select the tape target; install the vendor tape driver. Existing IQNs are unchanged. Reenumeration may change the identity; verify before authorizing.

Stop via App Center or the service script. SIGTERM drains sessions and waits for physical I/O rather than killing the process. Disconnect all initiators before upgrading or uninstalling; back up configuration. QDK package lifecycle is unchanged and real QTS upgrade behavior requires verification.

## Local build (no CI credits)

On x86-64 Linux or WSL2 with Docker, Python 3, binutils and QDK 2.5.3 installed (the following installs the pinned QDK on Debian/Ubuntu; Docker must already be running):

~~~sh
sudo apt-get install -y curl python3 binutils
curl -fL https://github.com/qnap-dev/QDK/releases/download/v2.5.3/qdk_2.5.3_amd64.deb -o /tmp/qdk_2.5.3_amd64.deb
echo '17b3841b7d4590a4ee025844ba583304b5e3c497d9fa8934d5175131d3908022  /tmp/qdk_2.5.3_amd64.deb' | sha256sum -c && sudo apt-get install -y /tmp/qdk_2.5.3_amd64.deb
~~~

Hosted QNAP builds are now manual-only. Build locally:

~~~sh
git switch QNAP_Native
git pull --ff-only
bash QNAP/Build-Qpkg.sh
~~~

The static NativeAOT binary has no separately installed .NET runtime dependency. The builder checks SG_IO and XFRM layouts, discovery, IPv4/IPv6 listeners, mapping revocation, CHAP, exclusive opens, transfers and heartbeat. It verifies exact QPKG payload extraction and runs the packaged executable including HTTPS auth/CSRF and configuration tests. Output: QNAP/dist/*.qpkg.

Actual QTS install, HTTPS certificate compatibility, App Center link, IPsec, tape/HBA and LTFS interoperability are not verified by synthetic Linux tests.

References: [QNAP QDK](https://github.com/qnap-dev/QDK), [Linux SCSI tape driver](https://www.kernel.org/doc/html/latest/scsi/st.html).
