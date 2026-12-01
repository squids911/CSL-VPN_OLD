# Implementation status

Updated: 2026-12-01  
Active branch: `develop`  
Reviewed base HEAD: `690c6ba839ee9321ca1f2d05c8d25a8d1675a3f0`

This document describes code present in the repository. It does not imply that a component has been deployed or validated against the live VPN host.

## Implemented in source

### Control plane (Go + PostgreSQL)

- HTTP lifecycle, structured request logging, security headers, liveness/readiness/version endpoints.
- PostgreSQL schema for sites, devices, address assignments, exclusive session leases, audit events, provisioning jobs, and per-device VPN secrets.
- Single-use, expiring enrollment tokens bound to a device name; admin-protected token issuance.
- Device enrollment with fingerprint/credential validation, stable VPN IP allocation from the configured `10.255.0.0/22` pool, deterministic locally administered MAC assignment, and idempotent re-enrollment for the same identity/credential.
- Device credential authentication; server stores a SHA-256 hash rather than the plaintext credential.
- Exclusive session leases, heartbeat renewal, explicit disconnect, and stale lease handling.
- Background expiration of registrations inactive for 14 days, with audit event and address reclamation.
- Transactional provisioning outbox for DHCP reservation and SoftEther account jobs.
- Dedicated provisioner bearer credential; leased jobs, worker ownership checks, completion/failure acknowledgement, and audit events.
- Authenticated device profile endpoint: `GET /api/v1/device`.
- Authenticated VPN credential endpoint: `GET /api/v1/device/vpn-credentials`; returns per-device SoftEther credentials only when provisioning state is `ready`.
- SoftEther passwords are generated per device and encrypted at rest using AES-256-GCM with device UUID as associated data. The server requires `CSLVPN_SECRETS_KEY` (32 bytes encoded as 64 hex characters).

### Linux VPN-host agent

- Polls the control plane over HTTPS and claims explicitly allowed job types.
- DHCP reservation worker validates UUID/IP/MAC, updates only the dedicated dnsmasq include file atomically, validates configuration, restarts dnsmasq, and restores the previous file on failure.
- SoftEther account worker is present and opt-in. It is enabled only when `CSLVPN_SOFTETHER_VPNCMD` is configured; it validates job payload/device identity/credentials and invokes a fixed `vpncmd` binary without a shell.
- SoftEther hub admin password is read from a protected file; account passwords are passed through stdin and redacted from error output.
- Worker polls every five seconds; job operation timeout is 30 seconds; server-side job lease is 60 seconds.

### Windows client (.NET 10)

- Separate `CSLVpn.Client.Core`, `CSLVpn.Service`, and `CSLVpn.Tray` projects.
- HTTPS-only management API client for enrollment, device profile, ready-only SoftEther credentials, session start, heartbeat, and disconnect.
- Client-generated persistent device identity and 256-bit credential protected with Windows DPAPI.
- Windows Service performs first enrollment and validates device ID, assigned address, VPN prefix, MAC, active status, and provisioning-ready status.
- After provisioning becomes ready, Service retrieves the per-device SoftEther username/password over HTTPS and validates device ownership, auth type, username, and password format. Secrets remain inside the Service process and are not logged or sent to Tray.
- Tray application is currently a shell; restricted Service/Tray IPC is not implemented.

## Not implemented / not verified

- Initial SoftEther Windows controller now configures the VPN2 adapter and CSL VPN account, stores the per-device password through a restricted short-lived vpncmd batch file (not process arguments), selects TCP-only vs TCP+UDP acceleration, connects, checks AccountStatusGet for an established session, and assigns the IPAM IPv4 address with no default gateway.
- The initial Windows SoftEther controller has not yet been validated on the target Windows host; adapter and packet forwarding behavior remain unverified.
- No completed end-to-end L2 connectivity test between two Windows clients.
- The Service now has a basic reconnect loop and 30-second heartbeat against the 90-second lease; automatic transport selection/fallback and full adapter recovery remain unimplemented.
- No WireGuard Windows integration and no WireGuard-over-TCP adapter.
- No Service/Tray IPC contract or authorization boundary.
- No device recovery/re-enrollment flow for lost/corrupt local identity.
- No admin web UI, signed installer/updater, code signing, or production packaging.
- No production threat-model review, load test, or recovery test evidence.
- The CI workflow exists; its latest run must be checked before treating these changes as build-verified.
- The pinned SoftEther `vpncmd` command syntax and stdin behavior still require validation against the installed 4.44 Build 9807 binary.

## API contract snapshot

| Method | Path | Purpose |
|---|---|---|
| GET | `/health/live` | Process liveness |
| GET | `/health/ready` | PostgreSQL readiness |
| GET | `/api/v1/version` | API version/status |
| POST | `/api/v1/admin/enrollment-tokens` | Issue one-time device enrollment token |
| POST | `/api/v1/enroll` | Enroll a device |
| GET | `/api/v1/device` | Authenticated device profile |
| GET | `/api/v1/device/vpn-credentials` | Ready-only SoftEther credentials |
| POST | `/api/v1/sessions` | Create exclusive session lease |
| POST | `/api/v1/heartbeat` | Renew session lease |
| POST | `/api/v1/sessions/disconnect` | Close session lease |
| POST | `/api/v1/agent/provisioning/claim` | Claim DHCP/SoftEther provisioning job |
| POST | `/api/v1/agent/provisioning/jobs/{id}/complete` | Acknowledge job result |

## Transport decisions

- Engine and underlay transport are separate settings.
- SoftEther TCP mode: disable UDP acceleration and verify the actual packet flow.
- SoftEther UDP-accelerated mode: UDP data acceleration plus required TCP control/session traffic; never label it pure UDP-only.
- WireGuard UDP: native protocol transport.
- WireGuard TCP: future outer adapter carrying encrypted WireGuard datagrams; not native WireGuard functionality.
- Port `28457` is a deployment target, not a verified common listener for all engines. Inspect sockets and packet captures before firewall changes.
- Do not assign a VPN default gateway or bridge the production LAN.

## Next implementation milestones

1. **Target-host validation:** install the pinned SoftEther VPN Client 4.44 Build 9807 on Windows, run the Service, and validate vpncmd command behavior, account state, adapter MAC/IP, no default route, and safe cleanup.
2. **Data-plane acceptance:** test two Windows clients, L2 broadcast/unicast, TCP-only and TCP+UDP-acceleration packet captures, MTU, sleep/resume, server restart, and provisioning failure recovery.
3. **Restricted IPC + Tray:** define a versioned named-pipe protocol, ACL it to the service identity and interactive user, and keep secrets inside the Service.
4. **Hardening:** ensure vpncmd timeouts kill child processes, handle partial connection failures, recover adapter state, and rotate credentials safely.
5. **WireGuard, admin UI, signed packaging, security review, and release gates.**

## Build baselines

- Go module: see `server/go.mod`.
- Windows target: .NET 10.
- SoftEther: Stable Edition `4.44-9807-rtm`.
- Linux worker target: linux/amd64.
