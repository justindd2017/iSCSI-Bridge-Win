# iSCSI Bridge 0.1b

Experimental Windows x64 release, following 0.1a.

- Dead-peer detection and bounded network I/O timeouts for exported devices.
- Windows tray with persistent per-device registry mappings and reservation status; disabling a mapping releases its exclusive handle after outstanding physical I/O drains.
- Unelevated device and network configuration views; elevation only for privileged changes or editing protected credentials.
- Multiple IPv4/IPv6 interface bindings or all interfaces; exact client IPs, CIDR prefixes, dotted IPv4 masks and explicit any-IP mode.
- Managed Windows Firewall rules, including optional Public-profile access.
- One-way and mutual CHAP with optional discovery authentication; DPAPI-protected credentials.
- Native Windows IPsec configuration options (PSK or system machine authentication policy).
- In-place installer upgrade retaining service registration, configuration, mappings and credentials. A previously running service restarts; an intentionally stopped service remains stopped.
- Local build and release scripts; SHA-256 Git and newer .NET SDK compatibility. No hosted CI required.

## Upgrade

Unmount filesystems and disconnect initiators before running the new installer. No manual uninstall is required. Setup waits for the old service to stop and does not force-terminate physical I/O. Automatic binary rollback is not implemented.

## Validation

The local release workflow must complete compilation, service self-tests, tray publication and Inno Setup packaging before creating the release tag and uploading the installer. Windows Initiator CHAP/IPsec interoperability, actual hardware operation, and in-place upgrade behavior require separate verification. Keep the previous installer and a backup of configuration and credentials.

The release includes the x64 installer, SHA256SUMS.txt and build-info.json.
