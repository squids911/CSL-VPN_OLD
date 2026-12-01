# CSL VPN architecture

## Scope and principles

CSL VPN is a centrally managed VPN for Windows endpoints and remote sites. The first client release targets Windows 10/11 and Windows Server x64. The active implementation branch is `develop` (Go control plane + .NET 10 client); `main` is intentionally outside this workstream.

The control plane manages identity, address allocation, authorization, and provisioning. It is not itself a VPN tunnel. A session lease is not proof that Ethernet traffic is flowing.

## Components

### Control plane

- Go HTTP API for enrollment, device authentication, profiles, session leases, and provisioning jobs.
- PostgreSQL for devices, site metadata, address assignments, session leases, audit events, provisioning outbox, and encrypted per-device VPN secrets.
- IPAM assigns stable addresses from `10.255.0.0/22` and deterministic locally administered MAC addresses.
- Device credentials are generated client-side; the server stores a SHA-256 hash.
- Per-device SoftEther passwords are encrypted at rest with AES-256-GCM. The encryption key is supplied as `CSLVPN_SECRETS_KEY`.

### VPN-host agent

- Runs on the dedicated Linux VPN host.
- Authenticates with a separate provisioner token and claims leased jobs over HTTPS.
- DHCP worker manages a dedicated dnsmasq include file with validation and rollback.
- SoftEther worker is opt-in and uses a fixed `vpncmd` path, a protected hub-admin password file, argv (not a shell), and stdin for account passwords.
- DHCP reservation and SoftEther account jobs are independent prerequisites; device status becomes ready only when all required jobs complete successfully.

### Windows client

- **Service:** owns durable device identity, management credentials, VPN engine lifecycle, session leases, reconnect policy, and privileged adapter operations. It must start before interactive logon.
- **Core:** shared API client, protocol/transport models, and identity helpers.
- **Tray:** UI only. It communicates with Service over restricted local IPC; it must not store device or SoftEther secrets.
- Current implementation has enrollment and profile validation in Service. The VPN engine lifecycle and Service/Tray IPC are not complete.

### Data plane

- First engine target: SoftEther VPN Stable Edition 4.44 Build 9807.
- Intended network interface: isolated Ethernet/L2 adapter.
- Do not bridge the physical LAN, enable SecureNAT, or install a VPN default route.
- The data plane must carry Ethernet frames only between authorized VPN participants and must contain broadcast/multicast traffic appropriately.
- WireGuard is a future alternative engine. Native WireGuard uses UDP; TCP mode requires a separate wrapper around already-encrypted datagrams.

## Addressing and site isolation

- Client pool: `10.255.0.0/22`; no VPN-provided default gateway.
- Assigned device address and MAC remain stable while the registration is retained.
- A registration offline for more than 14 days is eligible for expiry and address reclamation.
- Physical sites with overlapping prefixes must not be merged into one shared L2 broadcast domain.
- Site access needs an explicit site-aware routing/translation model (for example, site-qualified translated prefixes or per-site NAT) and must be validated before implementation is considered supported.

## Enrollment and provisioning lifecycle

1. Service loads or creates a persistent device identity and client-generated credential.
2. Service enrolls over HTTPS using a single-use token bound to the device name.
3. Server validates the bootstrap token, fingerprint, and credential; allocates stable VPN IP/MAC; queues required provisioning jobs transactionally.
4. VPN-host agent claims DHCP and (when enabled/configured) SoftEther jobs using a dedicated provisioner identity.
5. The device remains pending until every required job is completed.
6. Service retrieves the authenticated device profile and verifies device ID, IP, prefix, MAC, active state, and provisioning state.
7. Once ready, Service may retrieve the per-device SoftEther credentials over HTTPS. Credentials must remain in protected service memory/storage and must never be logged or sent to Tray.
8. Service creates a server session lease before/while bringing up the data plane; heartbeats renew it. Disconnect/shutdown releases it.
9. A device offline for 14 days is expired according to server cleanup policy, with audit and IP reclamation.

## Session and engine state

The Service must distinguish at least:
- `Unconfigured`: endpoint/bootstrap configuration absent.
- `Enrolling`: first enrollment in progress.
- `Provisioning`: server-side jobs pending/failed.
- `Ready`: profile and credentials are available, no tunnel yet.
- `Connecting`: engine startup in progress.
- `Connected`: engine reports connected and local adapter state is verified.
- `Reconnecting`: recoverable transport/network interruption.
- `Disconnected`: intentionally disconnected.
- `Error`: unrecoverable error requiring user/admin action.

The server session lease is a control-plane lock, not the source of truth for `Connected`; the Service must verify the engine and adapter state.

## Security boundaries

- Never distribute the server TLS private key.
- Do not embed bootstrap tokens in shared installers.
- Separate admin, provisioner, device, and SoftEther credentials.
- Use HTTPS for control-plane and credential delivery.
- Keep secrets out of logs, command-line arguments, Tray process memory, and repository files.
- Restrict `vpncmd` to a fixed absolute path; validate all job fields before invoking it.
- Store the SoftEther hub admin password in a root-owned file with restrictive permissions.
- Apply device/site authorization independently of network reachability.
- No production deployment until threat model, credential rotation/recovery, adapter security, and packet-flow tests are reviewed.

## Open engineering decisions / validation

- Windows virtual Ethernet adapter and driver strategy.
- Exact SoftEther Windows client command/API invocation and unattended service lifecycle.
- TCP/UDP listener mapping and packet-level transport behavior on pinned release.
- Broadcast/multicast containment and L2 isolation model.
- WireGuard TCP wrapper framing, congestion, MTU, and head-of-line behavior.
- Site-aware access model for overlapping physical prefixes.
- Credential rotation/recovery and administrative revocation semantics.
