# Implementation status

## Implemented

- ASP.NET Core control plane, PostgreSQL schema migrations, transactional address allocation, per-device bearer credentials stored as hashes, session heartbeat/disconnect, revocation and 14-day inactivity cleanup.
- Automatic first-time enrollment protected by a shared network password configured in the web admin UI. The server stores a PBKDF2-SHA256 verifier, not the raw password. There is no pending administrator approval.
- Windows LocalSystem service, persistent device identity, tray password prompt, heartbeat, status reporting, and bundled SoftEther VPN Client 4.44 Build 9807 RTM.
- Admin UI: device list, IP, heartbeat-based online/offline status, unique display-name editing, context menu (copy IP, RDP file, logs), revoke, and network password management.
- Windows x64 installer and CI/release workflows.
- Integration tests against PostgreSQL and Windows build/test jobs.

## Validation still required before production rollout

- Execute the installer on a clean Windows 10/11 VM and validate upgrade/uninstall, LocalSystem service startup before logon, tray-to-service password handoff, automatic enrollment, and identity preservation.
- Validate live SoftEther connectivity, static address/no default gateway, reconnect after network loss/reboot, MTU, adapter lifecycle, and two-client L2 traffic on real Windows machines.
- Validate the deployed HTTPS route and server-side SoftEther/RADIUS/IP-binding configuration end to end.
- Complete security review of L2 anti-spoofing and overlapping physical site subnet isolation.
- Sign the installer with a trusted CSL code-signing certificate.

The installer and automated tests are not substitutes for the live Windows/L2 validation above.
