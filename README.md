# CSL VPN

CSL VPN is a centrally managed VPN project for Windows endpoints and remote sites. The active development line is **`develop`**. The `main` branch is not part of this implementation stream and must not be used as a source for unreviewed merges.

> **Development status:** control-plane enrollment, device IP/MAC allocation, session leases, DHCP reservation provisioning, and opt-in SoftEther account provisioning are present in code. The Windows service currently validates management-plane enrollment/profile state; it does **not** yet establish a VPN tunnel. No production-ready client, installer, or verified end-to-end L2 service is claimed.

## Architecture

- **Control plane:** Go HTTP API + PostgreSQL.
- **VPN-host agent:** Linux service that claims provisioning jobs over HTTPS.
- **Windows client:** .NET 10 projects split into Core, Windows Service, and Tray.
- **L2 engine:** SoftEther VPN Stable 4.44 Build 9807 is the first implementation target.
- **Secondary engine:** WireGuard is a planned engine; its Windows integration and TCP encapsulation are not implemented.
- **Administration UI:** planned; current admin API supports enrollment-token issuance only.

## Product and network requirements

- Windows 10/11 and Windows Server x64 are the initial client targets.
- VPN address pool: `10.255.0.0/22`; assigned addresses are stable for a registered device.
- Registrations inactive for more than 14 days are eligible for expiry and IP reclamation.
- Client connection lifecycle belongs to the Windows Service and must work before interactive user logon.
- The Tray is an unprivileged user interface; it must not own long-lived VPN credentials.
- No default gateway is assigned through the VPN.
- The intended VPN data plane is Ethernet/L2, isolated from the physical LAN.
- Product transport preference is Automatic / UDP / TCP. Protocol selection (SoftEther / WireGuard) is a separate setting.
- SoftEther's UDP acceleration is **not** a pure UDP-only tunnel: TCP control/session traffic remains required.
- WireGuard is natively UDP; TCP requires a separate adapter that transports already-encrypted WireGuard datagrams.
- Physical site networks with overlapping prefixes must not be blindly bridged together. Site access needs an explicit isolation and addressing design.

## Security requirements

- Per-device identity and credentials; the server's TLS private key is never distributed.
- Enrollment codes are single-use, expiring, and bound to the intended device name.
- Device credentials are generated client-side; only a SHA-256 hash is stored for management authentication.
- SoftEther passwords are unique per device and sealed at rest using AES-256-GCM.
- Provisioner credentials are separate from device and administrator credentials.
- The device remains blocked until all required provisioning jobs complete.
- Do not enable SecureNAT, bridge the production LAN, or change host forwarding/routing as part of the isolated prototype.

## Repository layout

- `server/`: Go control plane, PostgreSQL migrations, Linux VPN-host agent.
- `client/`: .NET 10 Windows Service, Tray, and shared Core library.
- `deploy/`: Linux service and SoftEther deployment assets.
- `docs/`: architecture, transport decisions, provisioning, prototype safety, and implementation status.
- `.github/workflows/build.yml`: CI build/test/publish workflow.

## Current development sequence

1. Keep the API contract and docs synchronized with server behavior.
2. Finish Windows Service lifecycle: durable identity, enrollment recovery, provisioning wait, VPN credentials, and session lifecycle.
3. Integrate SoftEther 4.44 Build 9807 on the Windows client and validate the isolated L2 path.
4. Implement restricted Service/Tray IPC and the Tray controls.
5. Add WireGuard and its separately tested TCP encapsulation adapter.
6. Add administration UI, signed installer/updater, operational hardening, and end-to-end tests.

See [implementation status](docs/IMPLEMENTATION-STATUS.md), [architecture](docs/ARCHITECTURE.md), [transport matrix](docs/TRANSPORT-MATRIX.md), and [SoftEther provisioning](docs/SOFTETHER-PROVISIONING.md).

## Development policy

- Active branch: `develop`; leave `main` untouched.
- Prefer focused, reviewable commits and keep generated secrets/configuration out of Git.
- Do not describe a control-plane session lease as a connected VPN tunnel.
- A feature is complete only after automated tests and the relevant integration evidence exist.
