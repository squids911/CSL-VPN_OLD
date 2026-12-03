# Windows client

CSL VPN installs a Windows service, an interactive tray application, and the bundled SoftEther VPN Client. The service runs as LocalSystem before user logon; the tray is used only for the first-time network password entry and status display.

## First start and enrollment

1. The installer preserves existing identity files under `C:\ProgramData\\CSL VPN` and does not ask for an enrollment code.
2. On first Windows logon, the tray prompts for the shared CSL VPN network password. The administrator sets or rotates this password in `/admin/ui`.
3. The tray sends the password to the LocalSystem service over a local named pipe with an ACL. The service sends it to `POST /enroll` over HTTPS with the persistent device GUID and Windows computer name.
4. The control plane verifies the password using a PBKDF2-SHA256 verifier, creates the device, reserves a unique static address, and returns a per-device credential. The raw network password is not stored or logged.
5. The service stores the device GUID and credential under `C:\ProgramData\\CSL VPN\\identity.json` (ACL restricted to SYSTEM and Administrators) and heartbeats every 60 seconds.
6. Subsequent service starts use the saved device credential; they do not prompt for the shared password or re-enroll. Changing the shared password affects only future registrations, not already enrolled devices.

If the shared password is rejected, the tray prompts again. If the device credential is revoked, the service discards that credential and the device must be handled by the administrator.

## Components

- `CSL.Vpn.WindowsService` — LocalSystem agent, identity persistence, enrollment, heartbeat and tunnel orchestration.
- `CSL.Vpn.WindowsTray` — interactive password prompt and status display.
- Bundled SoftEther VPN Client 4.44 Build 9807 RTM — Ethernet/L2 tunnel implementation.

## Data plane

The SoftEther tunnel is enabled by default (payload `Tunnel.Enabled: true`). The installer records the administrator's choice in `C:\ProgramData\CSL VPN\tunnel-enabled.txt`: keep that file at `false` to keep the tunnel disabled across upgrades and reinstalls. Upgrades from 1.0.2 and earlier, which shipped `false` but never connected the tunnel, enable it once. The service creates virtual NIC `CSLVPN` and connection account `CSLVPN`, authenticates to hub `CSL` using the device GUID and per-device credential through RADIUS, then configures the control-plane-assigned IPv4 address with no default gateway. The tunnel and its network behavior still require real Windows hardware validation, including reconnects, adapter lifecycle, MTU, and two-client L2 traffic.

## Reinstall behaviour

The installer and uninstaller preserve `device-id.txt` and `identity.json` by default. A reinstall therefore reuses the same device identity, VPN address, and credential without asking for the shared network password again. Do not delete these files unless you intend to retire the existing device registration.
