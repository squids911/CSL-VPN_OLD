# CSL VPN Windows Client

Windows client is split into:

- **CSLVpn.Service** — privileged Windows service; owns device identity, management enrollment, VPN credentials, connection lifecycle, and engine processes.
- **CSLVpn.Tray** — interactive system-tray shell; it will communicate with the service over restricted local IPC and must not own VPN credentials.
- **CSLVpn.Client.Core** — management API client, protocol/transport models, and device credential helpers.

Target: Windows 10/11 and Windows Server x64, .NET 10 LTS (CI resolves the latest servicing SDK).

## Implemented

- HTTPS-only management API client.
- Client-generated 256-bit device credential and stable random device identity fingerprint.
- Device identity and credential persisted using Windows DPAPI (CurrentUser scope under the Windows service account).
- Service enrollment against the management API; identity is saved before the first network request so retry/reinstall keeps the same device identity.
- Idempotent server enrollment returns the same VPN address for the same fingerprint and credential.
- Authenticated device profile retrieval and validation.
- Ready-only SoftEther credential retrieval through `GET /api/v1/device/vpn-credentials`.
- Service validates that returned credentials belong to the enrolled device, use password authentication, and match the expected username/password formats. Secrets are not logged or sent to Tray.
- Self-contained Windows x64 publish jobs for service and tray.

## Not implemented yet

The Windows Service now has an initial SoftEther Client controller: it creates/updates the VPN2 virtual adapter and CSL VPN connection, applies the IPAM MAC, configures per-device password authentication, selects TCP-only or TCP-with-UDP-acceleration, starts the connection, checks the established session state, and assigns the IPAM IPv4 address with no gateway. It obtains a 90-second control-plane lease before connecting and renews it every 30 seconds while connected.

This is an initial implementation, not yet a production-validated engine. It requires the separately installed SoftEther VPN Client 4.44 Build 9807 and has not yet been verified on the target Windows machine. Automatic transport fallback, adapter lifecycle recovery, Service/Tray IPC, WireGuard, signed installer/updater, and full two-client L2 acceptance remain in progress.

## Management API

The Core API client supports enrollment, device profile retrieval, SoftEther credential retrieval, SoftEther/WireGuard session lease creation, heartbeat renewal, and explicit session disconnect. Session leases are control-plane state only; they do not provision a SoftEther account or establish a data-plane tunnel.

## First enrollment configuration

Create a one-time enrollment code through the admin API for the device name, then set machine-level environment variables before starting the service:

- `CSLVPN_SERVER_URL=https://v.csl.by/`
- `CSLVPN_BOOTSTRAP_TOKEN=<64-character one-time enrollment code>`
- `CSLVPN_VPN_SERVER_HOST=v.csl.by`
- `CSLVPN_VPN_SERVER_PORT=443` (optional; default 443)
- `CSLVPN_TRANSPORT=tcp` or `udp` (optional; default `tcp`; `udp` means SoftEther UDP acceleration with TCP control/session traffic)
- `CSLVPN_VPNCMD_PATH=C:\\Program Files\\SoftEther VPN Client\\vpncmd.exe` (optional override)

The bootstrap token is a single-use, expiring 64-character hex code bound to the device name and is required only for first enrollment. Do not bake it into the MSI or distribute it in a shared client package. The SoftEther controller uses short-lived vpncmd batch files under a directory ACL restricted to the service identity and local Administrators; the password is not placed in process arguments or logs. The assigned IPv4 address is configured on VPN2 with a /22 mask and no gateway. The service runs under its Windows service account and protects the persistent identity with DPAPI.

## Build on Windows

```powershell
dotnet build .\src\CSLVpn.Service\CSLVpn.Service.csproj -c Release
dotnet build .\src\CSLVpn.Tray\CSLVpn.Tray.csproj -c Release
dotnet publish .\src\CSLVpn.Service\CSLVpn.Service.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
dotnet publish .\src\CSLVpn.Tray\CSLVpn.Tray.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
