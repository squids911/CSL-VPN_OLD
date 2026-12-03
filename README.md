# CSL VPN — Project Guide for AI Assistants and Developers

> **Purpose:** This document is a technical hand-off for another AI assistant or engineer who must understand, maintain, debug, extend, build, or deploy CSL VPN. Read it before changing code. The current source and automated tests are authoritative if implementation details differ from this guide.

## 1. Project summary

CSL VPN is a centrally managed private Ethernet-style VPN for Windows computers. The product goal is a Radmin VPN-like private network with centralized enrollment and administration. The Windows VPN agent must operate as a service before an interactive user signs in.

The architecture has two separate planes:

1. **Control plane:** ASP.NET Core API and PostgreSQL. It enrolls devices, issues individual credentials, allocates private IPv4 addresses, tracks heartbeats and sessions, enforces device lifecycle rules, and provides operator administration.
2. **Data plane:** SoftEther VPN Server and the bundled SoftEther VPN Client on Windows. It carries VPN traffic and provides the virtual Ethernet adapter.

The Windows client contains:
- **Agent service** (Windows service name: CSL VPN Agent): runs as LocalSystem, starts automatically, maintains device identity, talks to the API, sends heartbeats, and optionally configures/maintains the SoftEther tunnel.
- **Tray application** (CSL.Vpn.WindowsTray.exe): runs in the signed-in user's session, displays status, collects the initial network password, and requests update checks.
- **SoftEther VPN Client payload:** bundled in the installer and driven by the agent through vpncmd.

The repository also contains the control-plane API, PostgreSQL migrations, RADIUS facade, optional SoftEther per-device IP ACL reconciliation, server-rendered admin UI, Docker Compose deployment, host updater, Windows packaging, tests, and GitHub Actions workflows.

Repository: https://github.com/squids911/CSL-VPN

## 2. Product goals and invariants

These are product-level constraints. Do not casually change them while fixing an implementation bug.

- Windows is the initial client platform.
- The agent must work as a Windows service before user logon. The tray is not responsible for keeping the VPN tunnel alive.
- The VPN is intended to behave as a private L2/Ethernet network, not as a full-tunnel Internet VPN.
- Client VPN addresses belong to 10.255.0.0/22, mask 255.255.252.0.
- The SoftEther hub name is CSL.
- The VPN client must not receive or install a default gateway through the VPN adapter. The VPN must not hijack normal Internet routing.
- Each enrolled installation has a stable device GUID, unique display name, unique VPN address, and individual high-entropy credential.
- The shared network password authorizes enrollment. It is not the ongoing VPN credential and is not required again during ordinary operation.
- Device credentials are individual and revocable. Never replace them with a shared VPN credential.
- Device identity should survive normal upgrades and reinstalls because it is stored under ProgramData.
- A device inactive for more than 14 days is eligible for expiry and address release. It may enroll again using the network password and receive a new address.
- An administrator-revoked device must not self-reactivate merely by entering the network password.
- A device must have at most one active control-plane session.
- The API/database must not store raw network passwords, raw device credentials, or raw admin keys.
- PostgreSQL must not be casually deleted, recreated, or rolled back during an API deployment.
- A healthy API does not prove that the SoftEther tunnel or L2 traffic works.

### Transport requirement

The product design calls for both TCP and UDP transport paths because some networks block one or the other. SoftEther supports TCP transport and UDP acceleration. Do not claim that independent selectable TCP-only and UDP-only client modes are complete unless the current client/server configuration and tests prove it. Verify the actual SoftEther listener, client account settings, firewall/NAT rules, and deployment configuration before changing or documenting transport behaviour.

## 3. Technology stack

| Area | Technology |
|---|---|
| Deployed server OS | Ubuntu Server 26.04 LTS |
| Control plane | ASP.NET Core / .NET 10 |
| Database | PostgreSQL 17 |
| Containers | Docker Compose |
| VPN server | SoftEther VPN Server |
| Windows VPN engine | SoftEther VPN Client 4.44 Build 9807 RTM |
| Windows agent | .NET 10 Worker Service + Windows Service integration |
| Windows tray | .NET 10 Windows Forms |
| Installer | Inno Setup |
| CI | GitHub Actions on Windows and Ubuntu runners |
| Release distribution | Stable GitHub Releases + SHA-256 verification |

The current source version is defined in Directory.Build.props. Do not assume the current version from a historical README line, an Inno Setup fallback, or an old installer filename. Check Directory.Build.props, packaging/CSL-VPN.iss, and the release workflow together.

## 4. Architecture

~~~text
                  ADMINISTRATOR
                       |
                Browser / HTTPS
                       |
                 Reverse proxy
                       |
                Control Plane API
                ASP.NET Core :8080
                 /      |       \
                /       |        \
          PostgreSQL  Admin UI   RADIUS facade
                                   UDP/1812
                                      |
                                SoftEther VPN Server
                                  hub "CSL"
                                      |
                              SoftEther VPN protocol
                                      |
                         Windows SoftEther VPN Client
                                      |
                              VPN virtual adapter
                                      |
                         Windows service + tray app
~~~

This is a conceptual diagram. The API container publishes its HTTP API on a configured host bind address/port and publishes the RADIUS UDP port on host loopback only. SoftEther normally runs on the VPN server host and sends RADIUS requests to that loopback listener.

### Control-plane responsibilities

- Validate the shared network password during enrollment.
- Create or reactivate a device identity subject to lifecycle policy.
- Allocate a unique IPv4 address from the pool.
- Generate an individual device credential and persist only its hash.
- Authenticate device heartbeats and disconnect requests.
- Maintain device last-seen timestamps and session leases.
- Expire inactive devices and release their addresses.
- Revoke devices administratively.
- Authenticate SoftEther RADIUS requests against active device credentials.
- Optionally reconcile per-device SoftEther access rules binding a device GUID to its allocated IP.
- Expose authenticated operator endpoints and the HTML admin UI.
- Apply database migrations before accepting traffic.

### Data-plane responsibilities

- Establish the SoftEther connection to hub CSL.
- Authenticate using the device GUID as the RADIUS user name and the individual device credential as the RADIUS password.
- Attach the Windows virtual adapter to the private network.
- Configure the allocated IPv4 address and subnet mask.
- Do not configure a default gateway.
- Recover from disconnects and service restarts.

## 5. Enrollment and device lifecycle

### First enrollment

1. Installer deploys the Windows agent, tray, and SoftEther payload.
2. Windows service starts as LocalSystem and creates or loads a persistent device GUID.
3. With no valid device credential, the agent enters waiting_for_network_password.
4. Tray observes this state and prompts the user for the shared network password.
5. Tray sends the password to the service over the local named pipe CSL.Vpn.NetworkEnrollment. The password must not be written to a file, command line, or log.
6. Service sends HTTPS POST /enroll with the password, display name, and device GUID.
7. API validates the password against the stored PBKDF2-SHA256 verifier.
8. API allocates an address, creates/updates the device record, generates a unique device credential, stores only its hash, and returns the credential once.
9. Service stores the credential locally in the protected ProgramData identity file.
10. Service begins heartbeats. If the SoftEther tunnel is enabled, it configures the SoftEther client and applies the allocated address.

The normal initial display name is the Windows machine name. Duplicate display names must be resolved without creating duplicates; current client/server logic may use a GUID suffix as a fallback.

### Persistent Windows identity

Default data directory: C:\ProgramData\CSL VPN\

Important files:
- device-id.txt — persistent device GUID;
- identity.json — device GUID and individual credential;
- revoked-device-id.txt — local revocation marker;
- state.json — status consumed by the tray;
- updates\ — updater status and last-check metadata.

The identity store applies restrictive Windows ACLs to the data directory and credential file, intended to limit access to SYSTEM and Administrators. Preserve this protection when changing storage or installer logic. Never log the credential or include it in diagnostic output.

### Heartbeats and session leases

- Default heartbeat interval: 60 seconds; configurable, with a code-enforced minimum of 10 seconds.
- Successful heartbeat refreshes device last-seen and the active session heartbeat.
- A partial unique database index enforces at most one active session per device.
- Heartbeat response supplies the allocated VPN address and session information.
- Agent retries transient failures rather than treating every network failure as revocation.

### Expiry and revocation

- Inactivity expiry policy is 14 days.
- Expiry releases the old IP address and invalidates the old credential/session.
- An expired device can re-enroll using the shared network password and may receive a different IP.
- Administrative revocation is distinct from inactivity expiry and must remain permanent until an administrator explicitly takes a recovery action.
- When the service learns that a device was revoked, it disconnects the local tunnel, clears local address/status, and marks the device locally revoked.
- Preserve the distinction between inactive and admin revocation reasons.

## 6. Addressing and routing

- VPN subnet: 10.255.0.0/22.
- Mask: 255.255.252.0.
- SoftEther-side gateway/TAP address used by the deployment: 10.255.0.1.
- 10.255.0.1 is excluded from client allocation by migration 0002_exclude_gateway.sql.
- Initial pool is generated from the /22 host range; after excluding the gateway, clients are allocated unique remaining addresses.
- Client configuration must use gateway=none (or its equivalent) unless the product owner explicitly changes the isolation requirement.
- Do not add a default route, DNS route, or Internet gateway as an incidental side effect of tunnel setup.
- VPN adapter must not replace the machine's physical LAN default route.

When troubleshooting, inspect both the SoftEther virtual adapter and the Windows routing table. A successful API heartbeat does not prove the adapter has the right IP, mask, route, or L2 connectivity.

## 7. Control-plane API

Implementation: src/CSL.Vpn.ControlPlane/. Shared request/response DTOs: src/CSL.Vpn.Shared/.

### Device-facing routes

| Method | Route | Purpose | Authentication |
|---|---|---|---|
| POST | /enroll | Enroll/reactivate a device using shared network password | Password in request body; rate-limited |
| POST | /session/heartbeat | Refresh device/session liveness and obtain allocated address | Bearer device credential |
| POST | /session/disconnect | End the device's active session | Bearer device credential |
| GET | /device/status | Read device status | Device-oriented route; verify current implementation before use |

The agent's typed HTTP wrapper is ControlPlaneClient.cs. Keep DTOs and API contract synchronized; update tests when request/response fields change.

### Operator API

Operator API is grouped under /admin and guarded by the X-Admin-Key header.

| Method | Route | Purpose |
|---|---|---|
| GET | /admin/devices | List devices and current status |
| POST | /admin/devices/{deviceId}/revoke | Revoke a device |

The API key is configured server-side as AdminApiKey (Docker Compose maps it from ADMIN_API_KEY). Never put the key in source control, documentation examples, shell history, screenshots, or logs.

### Health endpoints

| Route | Meaning |
|---|---|
| GET /health/live | API process is running; does not test dependencies |
| GET /health/ready | API can execute a trivial PostgreSQL query |

Use readiness, not liveness, when deciding whether a deployment is ready to receive traffic.

### Rate limits

Current fixed-window limits:
- enrollment: 30 requests per minute per client IP;
- session operations: 120 requests per minute per client IP;
- admin UI login: 10 requests per minute per client IP.

Forwarded client IP information is trusted only when the request comes from the explicitly configured trusted proxy. Do not blindly trust arbitrary X-Forwarded-For headers.

## 8. Administrator UI

URL: /admin/ui/

Implementation:
- src/CSL.Vpn.ControlPlane/AdminUi/AdminUiEndpoints.cs
- src/CSL.Vpn.ControlPlane/AdminUi/AdminUiAuth.cs

Capabilities:
- sign in with the server admin key;
- list registered devices, addresses, session state, last-seen time, and enrollment time;
- rename a device;
- revoke/block a device;
- download an RDP connection file for a device address;
- view control-plane session/heartbeat history;
- configure or rotate the shared network password;
- request a server update;
- sign out.

Security:
- stateless HMAC-SHA256 cookie session, keyed by the admin API key;
- 12-hour cookie lifetime;
- cookie is HttpOnly and SameSite=Strict;
- Secure is set for direct HTTPS requests or HTTPS terminated by the explicitly trusted reverse proxy;
- CSRF token is HMAC-bound to the admin cookie and required on state-changing forms;
- login is rate-limited;
- UI responses use restrictive Content Security Policy and anti-framing/content-type headers;
- user-supplied values must be HTML-encoded before rendering.

### Important HTTP/HTTPS behaviour

When accessing the UI directly over plain HTTP on a trusted internal network, the session cookie is not marked Secure, otherwise the browser will not send it over HTTP. For HTTPS behind a reverse proxy, configure the trusted proxy address and ensure it sets X-Forwarded-Proto: https. API trusts this header for cookie security decisions only when the TCP peer address matches the configured trusted proxy.

Do not “fix” cookie login by globally disabling Secure cookies. Preserve the explicit trusted-proxy logic in AdminUiAuth.IsSecureRequest.

## 9. SoftEther and RADIUS

The control plane contains a minimal RADIUS PAP facade used by SoftEther.

Expected authentication model:
- SoftEther hub: CSL;
- wildcard SoftEther user: *, configured for RADIUS authentication;
- RADIUS User-Name: device GUID;
- RADIUS User-Password: per-device credential;
- API looks up the device and credential hash and rejects revoked/invalid identities.

Security notes:
- RADIUS is UDP and must be bound/published only to loopback or a tightly controlled private interface. Compose publishes host UDP port 1812 on 127.0.0.1, not all interfaces.
- RADIUS shared secret is separate from the per-device credential.
- PAP uses the RADIUS packet password-obfuscation mechanism, not end-to-end TLS. The design relies on the RADIUS path remaining local to the VPN server host. Do not expose this listener to untrusted networks.
- The control-plane credential is high entropy and must never be written to logs or process command-line arguments.
- Windows tunnel manager passes the credential to vpncmd through standard input rather than embedding it in the command line.

### Optional SoftEther IP-binding enforcement

SoftEtherIpBindingService can reconcile per-device access-list rules. When enabled:
- each active device GUID is associated with its reserved address;
- an allow rule permits that device identity only from its assigned /32;
- a deny rule prevents that identity from using other addresses;
- reconciler invalidates policy readiness before changing rules and restores readiness only after successful synchronization;
- RADIUS remains fail-closed for devices whose policy has not been synchronized.

Administrator-created SoftEther ACL rules must not conflict with reserved priorities. Current service reserves priorities 1 and 2; move unrelated administrator rules to priority 3 or higher. Check current implementation and tests before changing rule ordering or reconciliation semantics.

## 10. Windows client internals

### Windows service

Project: src/CSL.Vpn.WindowsService/

Service name: CSL VPN Agent.

It hosts:
- Worker — enrollment/heartbeat/revocation/tunnel lifecycle loop;
- ControlPlaneClient — typed API client;
- ClientIdentityStore — persistent identity and ACL handling;
- ClientState — tray-facing state;
- NetworkPasswordPipe — receives enrollment password from tray;
- SoftEtherTunnelManager — manages SoftEther service, adapter, account, credential, and IP configuration;
- ClientUpdateService — scheduled and manually requested GitHub Release updates.

The service content root is set to the executable directory because Windows services normally start with System32 as their working directory. Do not remove this behaviour without replacing it with a robust configuration path.

### Agent states

State names used by agent/tray include:
- waiting_for_network_password;
- connected;
- heartbeat_failed;
- credential_rejected;
- device_revoked;
- error.

Tray reads state JSON periodically (currently every five seconds). Keep state names and JSON field meanings synchronized between service and tray.

### SoftEther tunnel manager

File: src/CSL.Vpn.WindowsService/Tunnel/SoftEtherTunnelManager.cs

Responsibilities:
- locate architecture-appropriate vpncmd executable;
- ensure SoftEther VPN Client service is available;
- ensure configured virtual NIC exists;
- create/update account for hub CSL;
- set RADIUS authentication mode and individual device credential;
- connect and wait for link status;
- configure assigned IPv4 address and mask;
- ensure no default gateway is installed;
- disconnect on revocation/shutdown.

Default values visible in source:
- server: v.csl.by:5555;
- hub: CSL;
- NIC name: CSLVPN;
- account name: CSLVPN;
- gateway: none;
- subnet mask: 255.255.252.0;
- SoftEther directory: C:\Program Files\CSL VPN\softether.

Tunnel is optional and controlled by Tunnel:Enabled. Do not assume it is enabled in every build/deployment; inspect actual appsettings and installer output.

### Tray application

Project: src/CSL.Vpn.WindowsTray/

The tray:
- displays agent status and assigned address;
- prompts for the shared network password when agent waits for enrollment;
- sends password to service over a named pipe;
- exposes a manual update-check action;
- displays update status;
- provides an Exit action for the tray process only.

Exiting the tray must not be treated as stopping or uninstalling the agent service.

## 11. Windows installer and SoftEther payload

Main packaging files:
- packaging/Build-Bundle.ps1;
- packaging/CSL-VPN.iss;
- packaging/Install-CslVpn.ps1 (staged into installer);
- packaging/Uninstall-CslVpn.ps1 (staged into installer).

Bundle build:
1. publishes service for win-x64, self-contained, single-file;
2. publishes tray for win-x64, self-contained, single-file;
3. downloads pinned SoftEther VPN Client 4.44 Build 9807 package;
4. validates expected package size and SHA-256;
5. validates Authenticode signature;
6. extracts actual SoftEther payload from installer resources;
7. stages files and third-party notices/license;
8. compiles Inno Setup installer;
9. generates SHA-256 checksum file.

Build requirements on Windows:
- .NET 10 SDK;
- 7-Zip;
- Inno Setup compiler (ISCC);
- PowerShell;
- network access to official SoftEther/GitHub download endpoints.

Typical command (set intended version explicitly):

~~~powershell
./packaging/Build-Bundle.ps1 -Version 1.0.2
~~~

Typical output:
- packaging/out/CSL-VPN-Setup-<version>.exe;
- packaging/out/SHA256SUMS.txt.

Installer:
- requires administrator privileges;
- supports 64-bit Windows 10 build 17763+ and Windows 11 / supported Windows Server versions;
- installs agent and tray;
- registers service and startup behaviour through the PowerShell helper;
- includes a checked post-install “Launch CSL VPN” option (silent installs skip interactive launch);
- preserves bundled SoftEther directory across upgrades/uninstall according to Inno Setup file flags;
- leaves the shared SoftEther client service running during preparation because other VPN software may use it.

Do not modify uninstall/upgrade behaviour without checking how service, tray, SoftEther client, ProgramData identity, and shared SoftEther installation interact.

## 12. Server deployment

### Compose layout

File: deploy/compose.yaml

Services:
- db: PostgreSQL 17 Alpine, persistent named volume postgres_data;
- api: ASP.NET Core control plane built from repository Dockerfile.

API container:
- listens internally on port 8080;
- publishes HTTP API on API_BIND_ADDRESS:API_PORT (deployment default: 10.254.100.252:8088);
- publishes RADIUS UDP on host loopback (default: 127.0.0.1:1812);
- connects to PostgreSQL using environment variables;
- receives admin key, RADIUS secret, optional SoftEther settings, trusted proxy IP, and updater paths through environment configuration;
- runs with no-new-privileges and all Linux capabilities dropped.

Persistent PostgreSQL data is in the named volume. SQL files mounted into /docker-entrypoint-initdb.d execute only when PostgreSQL initializes an empty data directory. They do not update an existing database. New schema changes require a new migration embedded in the API and applied by MigrationRunner.

### Environment file

Production secrets and deployment-specific values belong in deploy/.env. This file must not be committed.

Variables used by Compose include:
- POSTGRES_DB;
- POSTGRES_USER;
- POSTGRES_PASSWORD;
- ADMIN_API_KEY;
- RADIUS_SHARED_SECRET;
- API_BIND_ADDRESS;
- API_PORT;
- RADIUS_PORT;
- SOFTETHER_IP_BINDING_ENABLED;
- SOFTETHER_API_URL;
- SOFTETHER_HUB_NAME;
- SOFTETHER_ADMIN_PASSWORD;
- TRUSTED_PROXY_IP.

Check current compose.yaml and any .env.example for exact required/default values. Never request or print production .env contents in chat.

### Common server commands

Run from repository root:

~~~bash
# Validate Compose syntax without changing containers
docker compose --env-file deploy/.env -f deploy/compose.yaml config -q

# Show services
docker compose --env-file deploy/.env -f deploy/compose.yaml config --services

# Show status
docker compose --env-file deploy/.env -f deploy/compose.yaml ps

# Follow API logs
docker compose --env-file deploy/.env -f deploy/compose.yaml logs --tail=100 -f api

# Check API readiness
curl --noproxy '*' -fsS http://10.254.100.252:8088/health/ready

# Build only API from the current checkout
docker compose --env-file deploy/.env -f deploy/compose.yaml build api

# Recreate only API; do not restart PostgreSQL
docker compose --env-file deploy/.env -f deploy/compose.yaml up -d --no-deps --force-recreate --no-build api
~~~

**Critical deployment rule:** understand which source tree a Compose build uses. The normal repository Compose file builds from its configured local context. The production GitHub updater downloads a tagged release archive into a separate release directory and builds from that archive. Running the updater does not deploy uncommitted changes in /opt/csl-vpn.

For a narrow local API change, build from the intended checkout and recreate only api. Never use docker compose down -v, delete the PostgreSQL volume, or rebuild the database container as a routine API deployment step.

### Known deployment layout (environment-specific)

The production host has been observed with:
- checkout: /opt/csl-vpn;
- Compose file: /opt/csl-vpn/deploy/compose.yaml;
- env file: /opt/csl-vpn/deploy/.env;
- API container: deploy-api-1;
- database container: deploy-db-1;
- API LAN endpoint: http://10.254.100.252:8088;
- public service hostname: v.csl.by.

These are deployment facts, not universal defaults. Confirm the current host/configuration before using them. Never put actual secret values in this document.

## 13. Database and migration discipline

Schema migrations are under db/migrations/, embedded in the control-plane assembly and applied by MigrationRunner at API startup.

Rules:
- 0001_initial.sql creates the initial schema and address pool.
- 0002_exclude_gateway.sql removes 10.255.0.1 from the client pool.
- Initial Docker entrypoint SQL files execute only when PostgreSQL initializes an empty data directory. They are not a migration mechanism for an existing database.
- Never edit a migration that has already been applied to a real environment. Add a new ordered migration.
- Make migrations safe for the deployed state and compatible with repeated API starts.
- Review migration ordering and startup behaviour before publishing a release.
- Never casually drop tables, truncate device records, recreate the named volume, or use a database restore as an API rollback.
- Server updater rollback is API-image rollback; PostgreSQL is intentionally left untouched.

Initial schema concepts:
- devices: identity, display name, enrollment, last seen, revocation;
- device_credentials: hashed per-device credentials;
- address_pool: unique reserved IPv4 addresses;
- sessions: session leases and heartbeat timestamps, one active session per device;
- enrollment_codes: one-time enrollment code support in initial schema;
- network_settings: shared network password verifier;
- later migrations add further columns/tables, including policy-readiness metadata.

Inspect the full current migration list before writing schema documentation or changing data access code.

## 14. Automatic updates

See docs/github-updates.md.

### Windows client

- Agent checks stable GitHub Releases, normally no more often than once every seven days.
- It polls its persisted schedule and supports a manual tray command over protected local pipe CSL.Vpn.Updates.
- It downloads the installer and checksum manifest from the release.
- It verifies SHA-256 before launching installer silently as LocalSystem.
- It writes status under ProgramData for the tray to display.
- Failed downloads or checksum verification must not modify the installed client.
- Device identity under ProgramData must survive client upgrade.

### Server

Scripts:
- deploy/install-updater.sh
- deploy/update-server.sh

The updater uses stable GitHub Releases, not arbitrary branch heads or CI artifacts. It:
1. checks latest stable release tag;
2. refuses invalid tags and prevents version downgrades;
3. downloads that release's source archive;
4. validates required deployment files;
5. creates a PostgreSQL custom-format backup before deployment;
6. builds a versioned API image from release source;
7. recreates only the API container;
8. waits for /health/ready;
9. rolls back to previous API image if deployment/readiness fails;
10. leaves PostgreSQL untouched during API rollback;
11. updates host updater/systemd units after successful deployment.

The host updater is triggered by a weekly systemd timer and an authenticated admin UI request file. The API container receives only a narrow bind mount for updater request/status files; it must not receive the Docker socket or arbitrary host command execution access.

Do not run the release updater to deploy uncommitted source edits. Publish a reviewed stable release, or explicitly build from the desired checkout using the local Compose context.

## 15. Build, tests, and CI

Main projects:
- src/CSL.Vpn.Shared/
- src/CSL.Vpn.ControlPlane/
- src/CSL.Vpn.WindowsService/
- src/CSL.Vpn.WindowsTray/

Test projects:
- tests/CSL.Vpn.Shared.Tests/
- tests/CSL.Vpn.ControlPlane.Tests/
- tests/CSL.Vpn.WindowsService.Tests/
- tests/CSL.Vpn.IntegrationTests/

### Local .NET commands

~~~powershell
dotnet test tests/CSL.Vpn.Shared.Tests/CSL.Vpn.Shared.Tests.csproj --configuration Release
dotnet test tests/CSL.Vpn.ControlPlane.Tests/CSL.Vpn.ControlPlane.Tests.csproj --configuration Release
dotnet test tests/CSL.Vpn.WindowsService.Tests/CSL.Vpn.WindowsService.Tests.csproj --configuration Release
dotnet build src/CSL.Vpn.ControlPlane/CSL.Vpn.ControlPlane.csproj --configuration Release
dotnet build src/CSL.Vpn.WindowsService/CSL.Vpn.WindowsService.csproj --configuration Release
dotnet build src/CSL.Vpn.WindowsTray/CSL.Vpn.WindowsTray.csproj --configuration Release
~~~

Integration tests require PostgreSQL and CSLVPN_TEST_DB. Example used by CI:

~~~text
Host=localhost;Port=5432;Database=cslvpn_test;Username=postgres;Password=postgres;Timeout=5;Command Timeout=15
~~~

CI workflow: .github/workflows/ci.yml. It runs shared, control-plane, and Windows service tests; builds API/service/tray; builds the complete Windows installer; checks installer size and SHA-256 manifest; validates updater shell syntax; and runs API integration tests against PostgreSQL.

A successful CI run proves only what its jobs exercise. It does not prove a real SoftEther session or end-to-end Ethernet traffic.

## 16. Required end-to-end validation

Before claiming production readiness, validate on clean Windows VMs and the real server:

1. Fresh install on supported 64-bit Windows.
2. Installer elevation and service creation.
3. Post-install launch checkbox behaviour.
4. Tray starts in the logged-in user session.
5. Service starts before user logon and continues after tray exits.
6. First-run network-password prompt and successful enrollment.
7. Unique device GUID, display name, and VPN address.
8. Device identity survives reboot, normal upgrade, and repair/reinstall.
9. Heartbeat recovers after temporary API/network outage.
10. SoftEther service/account/adapter setup and reconnection.
11. Correct VPN IP and /22 mask.
12. No default gateway or unwanted default route on VPN adapter.
13. Two or more clients exchange intended L2 traffic.
14. TCP/UDP behaviour tested on networks where one transport is blocked.
15. Device revocation disconnects or prevents VPN authentication as intended.
16. Inactive-device expiry releases old address and permits password-authorized re-enrollment.
17. Admin UI login, CSRF-protected operations, rename, revoke, RDP download, and logs.
18. Server API update succeeds with a database backup.
19. Failed server API update restores previous API image without altering PostgreSQL.
20. Windows update verifies checksum and preserves identity.

The installer may not be signed with the organization's production code-signing certificate. Check the latest release/build before making claims about publisher trust or SmartScreen reputation.

## 17. Security requirements

Mandatory review points for any change:

- Never commit secrets, production environment files, private keys, passwords, bearer credentials, RADIUS shared secrets, admin API keys, or device identity exports.
- Never log raw enrollment passwords, device credentials, admin keys, RADIUS passwords, or secret-bearing request bodies.
- Store only password verifiers/hashes on the server; use constant-time comparisons for secret verification.
- Keep per-device credentials unique and revocable.
- Keep RADIUS listener loopback/private-only. Never expose UDP/1812 to public Internet.
- Keep Docker socket access away from API container.
- Preserve API container capability restrictions.
- Keep admin UI CSRF protection, HMAC cookie validation, rate limiting, and security headers.
- Trust forwarded headers only from explicitly configured proxy peer.
- Escape HTML output in server-rendered UI.
- Do not put credentials in process command-line arguments; use stdin or protected IPC where appropriate.
- Protect Windows ProgramData identity material with restrictive ACLs.
- Verify third-party binaries by pinned hash and Authenticode signature.
- Verify downloaded client installers against release checksum before execution.
- Preserve fail-closed behaviour when SoftEther IP-binding policy is enabled but not synchronized.
- Treat administrator revocation as distinct from inactivity expiry.
- Do not claim a control-plane heartbeat proves data-plane connectivity.

Potential security areas for future review (verify against current code before changing):
- Whether administrative revocation actively disconnects already-established SoftEther sessions, not merely denying subsequent authentication/heartbeats.
- Whether every SoftEther ACL reconciliation comparison checks all security-relevant rule fields.
- Whether policy changes invalidate readiness before any interval in which a stale ACL could be used.
- Whether RADIUS source restrictions, packet validation, shared-secret handling, and rate limits are adequate for deployment threat model.
- Whether installer upgrade/uninstall semantics preserve only intended state and do not leave credentials or stale services behind.

## 18. Repository map

~~~text
.
├── .github/workflows/              # CI and release automation
├── db/migrations/                  # Ordered PostgreSQL migrations
├── deploy/
│   ├── compose.yaml                # PostgreSQL + API
│   ├── install-updater.sh          # Install host update units
│   ├── update-server.sh            # Stable-release server updater
│   └── csl-vpn-server-update.*     # systemd service/timer/path units
├── docs/
│   └── github-updates.md           # Update architecture and release process
├── packaging/
│   ├── Build-Bundle.ps1             # Build Windows bundle and verify SoftEther
│   └── CSL-VPN.iss                 # Inno Setup installer
├── src/
│   ├── CSL.Vpn.Shared/             # Shared contracts and common types
│   ├── CSL.Vpn.ControlPlane/        # API, admin UI, RADIUS, policy
│   ├── CSL.Vpn.WindowsService/     # LocalSystem agent and tunnel manager
│   └── CSL.Vpn.WindowsTray/        # Interactive status/password/update UI
└── tests/
    ├── CSL.Vpn.Shared.Tests/
    ├── CSL.Vpn.ControlPlane.Tests/
    ├── CSL.Vpn.WindowsService.Tests/
    └── CSL.Vpn.IntegrationTests/
~~~

This is a conceptual map, not an exhaustive listing. Inspect the current repository tree for additional projects, migrations, scripts, and workflows.

## 19. Working instructions for future AI assistants

### Before changing code

1. Read this guide and the relevant source files.
2. Inspect current GitHub main, not an old chat summary or stale local checkout.
3. Check recent commits and current CI state.
4. Inspect the working tree before editing. Preserve all unrelated modifications, untracked files, and user work.
5. Identify the smallest safe change and the tests that prove it.
6. Check whether a change affects API contracts, migrations, installer payloads, release automation, or deployed configuration.

### Git workflow preferences

- Work directly on main for repository changes.
- Do not create feature/fix branches or pull requests unless the project owner explicitly changes this instruction.
- Do not force-push or rewrite history.
- Fetch current file/blob SHA immediately before using GitHub contents API to update an existing file.
- Never overwrite a newer main version with content from an older checkout.
- Keep commits narrowly scoped and use descriptive commit messages.
- Do not commit generated installers, secrets, production configuration, logs, database backups, or build output.

### Server workflow preferences

- Production checkout may contain uncommitted changes that are intentional. Never run git reset --hard, git clean -fd, broad stash/pop operations, or destructive checkout commands without explicit approval.
- Do not assume production checkout and GitHub main are identical.
- Before a Docker build, inspect Compose file and build context.
- Prefer rebuilding/recreating only API for control-plane changes.
- Do not restart or recreate PostgreSQL for an API-only deployment.
- Never run docker compose down -v against production.
- Do not run GitHub Release updater to deploy uncommitted local code; it downloads a release archive into a separate directory.
- Verify readiness and inspect logs after deployment.
- Test authentication with a cookie jar when diagnosing browser session behaviour; inspect cookie attributes without printing cookie values or secrets.

### Coding principles

- Keep nullable reference types and warnings-as-errors intact.
- Use cancellation tokens for asynchronous I/O.
- Use parameterized SQL; never concatenate user-controlled values into SQL.
- Keep device credential handling out of logs and command-line arguments.
- Add tests for lifecycle edge cases: duplicate enrollments, concurrent heartbeats, duplicate names, IP allocation/release, expiry, revocation, and policy readiness.
- Preserve no-default-gateway invariant in all tunnel code and tests.
- Do not infer successful L2 connectivity from a successful API response.
- Update this guide and focused docs when architecture, configuration, lifecycle, or deployment behaviour changes.

### Reporting work

When handing work back, state:
- exact files changed;
- behaviour changed and why;
- tests/builds run and actual results;
- whether changes were committed to main;
- whether production was deployed;
- what was verified live and what remains unverified.

Never claim a test, deployment, release, or live VPN validation succeeded unless it actually ran and the result was observed.

## 20. Source-of-truth hierarchy

If sources disagree, use this order:

1. Current code and automated tests on GitHub main.
2. Current ordered database migrations and release/deployment scripts.
3. Current checked-in configuration and documentation.
4. Current production configuration and observed runtime state (for deployment-specific facts).
5. This guide.
6. Old chat transcripts, memory summaries, or assumptions.

This guide is intentionally detailed, but it can become stale. When changing a feature, verify the implementation before relying on any statement here.
