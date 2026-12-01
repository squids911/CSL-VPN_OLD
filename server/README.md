# CSL VPN Control Plane

Go-based control plane for CSL VPN. It manages identity, IPAM, sessions, and provisioning; it does not carry VPN data-plane traffic.

## Current implementation

- Go HTTP API and PostgreSQL schema/migrations.
- One-time, expiring device enrollment tokens; device-generated credentials and SHA-256 credential hashes.
- Stable VPN IP allocation from `10.255.0.0/22` and deterministic locally administered MAC addresses.
- Authenticated device profile and ready-only SoftEther credential endpoints.
- Exclusive 90-second session leases, heartbeat renewal, and explicit disconnect.
- 14-day inactive-device expiration and IP reclamation.
- Transactional outbox for DHCP reservation and SoftEther account provisioning.
- Dedicated provisioner token and leased job claim/complete API.
- Linux agent supports DHCP jobs by default and SoftEther jobs when explicitly enabled.

A device remains pending until all required provisioning jobs complete. Successful control-plane enrollment or a session lease does not establish a VPN tunnel.

## Configuration

| Variable | Required | Purpose |
|---|---:|---|
| `CSLVPN_LISTEN` | no | Listen address; default `127.0.0.1:8088` |
| `CSLVPN_DATABASE_URL` | yes | PostgreSQL connection URL |
| `CSLVPN_ADMIN_TOKEN` | yes | Admin API bearer secret, minimum 32 characters |
| `CSLVPN_PROVISIONER_TOKEN` | yes | Separate agent bearer secret, minimum 32 characters |
| `CSLVPN_SECRETS_KEY` | yes | 64 hex characters (32 bytes) for AES-256-GCM secret sealing |

Generate a secrets key with `openssl rand -hex 32`. Store it in the server's secret manager/environment file with restrictive permissions. Back it up securely: losing it makes stored SoftEther passwords undecryptable. Never commit it.

Do not expose the API directly to the Internet. Put it behind a TLS reverse proxy, restrict administrative routes, and use HTTPS from clients and the VPN-host agent.

## Run

```sh
cd server
go test ./...
go build ./cmd/cslvpn-server
go build ./cmd/cslvpn-vpn-agent
```

Set the required environment variables before starting the server. Apply SQL migrations in numeric order before deploying a new version.

## API

| Method | Path | Authentication | Description |
|---|---|---|---|
| GET | `/health/live` | none | Process liveness |
| GET | `/health/ready` | none | Database readiness |
| GET | `/api/v1/version` | none | API version/status |
| POST | `/api/v1/admin/enrollment-tokens` | Admin bearer | Issue one-time code bound to a device name |
| POST | `/api/v1/enroll` | One-time bootstrap token in body | Register device; requires 64-hex bootstrap token, device name, 32-byte hex fingerprint, and 32-byte hex device credential |
| GET | `/api/v1/device` | Device bearer | Device profile, IP, MAC, provisioning status |
| GET | `/api/v1/device/vpn-credentials` | Device bearer | Per-device SoftEther credentials; only when device provisioning is ready |
| POST | `/api/v1/sessions` | Device bearer | Create exclusive 90-second session lease; protocol `softether` or `wireguard`, transport `udp` or `tcp` |
| POST | `/api/v1/heartbeat` | Device bearer | Renew lease using `session_token` |
| POST | `/api/v1/sessions/disconnect` | Device bearer | Close lease using `session_token` |
| POST | `/api/v1/agent/provisioning/claim` | Provisioner bearer | Claim a job; optional `job_type`: `dhcp_reservation` or `softether_account` |
| POST | `/api/v1/agent/provisioning/jobs/{id}/complete` | Provisioner bearer | Complete/fail a leased job |

The admin enrollment endpoint returns the plaintext bootstrap token only once. Never put it in a distributable installer or shared configuration.

## Linux VPN-host agent

The agent requires:
- `CSLVPN_SERVER_URL`: HTTPS API base URL.
- `CSLVPN_PROVISIONER_TOKEN`: separate token, at least 32 characters.
- `CSLVPN_WORKER_ID`: stable worker identifier, maximum 64 characters.

### DHCP worker

Defaults to `dhcp_reservation` jobs. It updates only the dedicated dnsmasq include file, validates the configuration, restarts dnsmasq, and rolls back the file if applying the new configuration fails.

Optional paths:
- `CSLVPN_DNSMASQ_CONFIG` (default `/etc/dnsmasq.conf`)
- `CSLVPN_DHCP_RESERVATIONS_FILE` (default `/etc/dnsmasq.d/cslvpn-reservations.conf`)

### SoftEther worker (opt-in)

Set `CSLVPN_SOFTETHER_VPNCMD` to a clean absolute path to enable SoftEther account jobs. Optional:
- `CSLVPN_SOFTETHER_SERVER` (default `127.0.0.1:443`)
- `CSLVPN_SOFTETHER_HUB` (default `CSL`)
- `CSLVPN_SOFTETHER_ADMIN_PASSWORD_FILE` (default `/etc/cslvpn/softether-hub-admin.password`)

The hub-admin password file must not be group/world accessible. The worker validates the job's device ID and deterministic username, validates the password format, invokes `vpncmd` using argv (never a shell), and supplies passwords through stdin. It enforces a single concurrent connection policy. Validate command syntax and stdin behavior on the pinned SoftEther 4.44 Build 9807 binary before production use.

The device's SoftEther username/password are delivered to the worker in the HTTPS claim response and to the authenticated device through `GET /api/v1/device/vpn-credentials` only after all provisioning jobs report ready. Do not log these values.

## Safety and deployment

- Do not enable SecureNAT or bridge the production LAN for the initial isolated L2 prototype.
- Do not add a VPN default route.
- Do not assume port `28457` is the correct shared listener for all engines; verify TCP/UDP sockets and packet captures.
- Run the agent as a dedicated systemd service with protected environment files and least privilege practical for dnsmasq and SoftEther administration.
- Preserve rollback paths and inspect existing services/configuration before deployment.
