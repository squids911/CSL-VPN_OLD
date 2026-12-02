# Windows client identity and recovery

## Normal lifecycle

- The CSL VPN Agent runs as a Windows service before interactive logon.
- The tray asks for the shared network password only when a device needs enrollment.
- The server assigns the device a static address from `10.255.0.0/22`; the VPN adapter is configured without a default gateway.
- The administrator-assigned display name is stored on the server and is preserved during re-enrollment and software upgrades.
- The device identity and credential are stored under `%ProgramData%\CSL VPN`; normal uninstall preserves this directory.

## Inactivity longer than 14 days

The server automatically expires an inactive device, revokes its old credential, ends its session, and releases its address. If that device later returns:

1. The heartbeat receives `device_expired`.
2. The Windows service discards only the old credential; it preserves the device ID.
3. The tray asks for the shared network password.
4. Successful enrollment reactivates the same device identity and allocates an available address. It may be different from the previous address if another device has taken it.

No manual reinstall or deletion of ProgramData is required.

## Administrator revocation

An explicit administrator revocation is permanent for that device identity. The client records a protected local revocation marker, disconnects the tunnel, and stops repeatedly prompting for the network password. The tray displays **device revoked — contact administrator** and disables the password-entry action.

An administrator can see the difference between an expired device (address released automatically) and a permanently revoked device. An expired device can be blocked permanently from the device list.

## Name changes

The display name shown in the admin UI is authoritative. Renaming a device in the admin UI is not overwritten by a later heartbeat, re-enrollment, or client upgrade.
