# Control Plane API reference

Base URL: `https://v.csl.by` (via NPM). All errors are JSON: `{"error":"<code>"}`.

## Public / device endpoints

### `POST /enroll`

Automatically registers a new device using the shared network password configured in the admin UI. The server verifies the submitted password against a PBKDF2-SHA256 salt/hash; it never stores or logs the raw password. Registration is transactional: it creates the device, reserves a unique address from `10.255.0.0/22` (excluding `10.255.0.1`), and returns a random per-device bearer credential whose SHA-256 hash is stored at rest.

Request:
```json
{ "networkPassword": "<shared network password>", "displayName": "laptop-01", "deviceId": "persistent-guid" }
```

Response `200`:
```json
{ "deviceId": "…", "displayName": "…", "address": "10.255.0.2", "credential": "<per-device bearer token>" }
```

Errors: `invalid_network_password` (403), `network_not_configured` (503), `device_revoked` (403), `display_name_in_use` (409), `invalid_display_name`, `invalid_device_id`, `pool_exhausted` (503), `rate_limited` (429). `display_name_in_use` is produced only by the case-insensitive display-name index (`devices_display_name_lower_uq`); any other unique violation is a server error (500), not a name conflict.

The endpoint authenticates the shared password, not the caller: whoever knows
it may create an identity with any GUID it supplies. See the enrollment trust
model in `docs/architecture.md`.

The Windows client persists its device GUID and credential under ProgramData. On subsequent starts it authenticates with the per-device credential and does not re-enroll. Reinstall preserves these files by default. Rotating the shared network password affects new registrations only; existing device credentials continue to work.

### `POST /session/heartbeat`

Bearer-authenticated. Refreshes (or starts) the device's single active session and updates `last_seen_at`. Response: `sessionId`, `startedAt`, `lastHeartbeat`, `address`, `status`.

### `POST /session/disconnect`

Bearer-authenticated. Ends the active session. Response: `{"status":"disconnected"}`.

### `GET /device/status`

Bearer-authenticated. Returns `deviceId`, `displayName`, `enrolledAt`, `lastSeenAt`, `address`, `sessionActive`.

### `GET /health/live`, `GET /health/ready`

Liveness and liveness+PostgreSQL readiness checks.

## Admin endpoints

Header authentication: `X-Admin-Key: <ADMIN_API_KEY>`.

- `GET /admin/devices` — lists devices, addresses, session state and timestamps.
- `POST /admin/devices/{deviceId}/revoke` — revokes a device, invalidates credentials and sessions, and returns its address to the pool.

## Operator UI (`/admin/ui`)

Sign in with the admin key. The dashboard lists all registered devices, heartbeat-based online/offline status, VPN addresses, and connection history. Administrators can rename a device, copy its IP, download an RDP file, inspect connection logs, revoke a device, and set/rotate the shared network password. The password is write-only and stored as a PBKDF2-SHA256 verifier. Every state-changing form is CSRF-protected; login is rate-limited; cookies are HttpOnly, Secure and SameSite=Strict.

There is no pending approval queue: a new device is automatically registered after presenting the current shared network password.

## Background cleanup

`CleanupService` sweeps hourly: devices with no activity for 14 days are revoked and their addresses return to the pool.
