# CSL VPN

CSL VPN is a centrally managed Ethernet/L2 VPN for Windows clients, built around an Ubuntu control-plane server and SoftEther VPN Client.

## Current release

**Version: 1.0.2**

The release version is defined once in [`Directory.Build.props`](Directory.Build.props). The installer build derives its own version from that file or from the release tag.

The repository contains the ASP.NET Core control plane, PostgreSQL migrations, Windows LocalSystem agent, tray application, SoftEther client payload builder, administration UI, and Windows x64 installer.

## Main behaviour

- A new Windows client asks for the shared network password in the tray application.
- The administrator configures or rotates that password in `/admin/ui`.
- The client sends the password over HTTPS; the server verifies its PBKDF2-SHA256 verifier, automatically registers the device, allocates a unique static IPv4 address from `10.255.0.0/22`, and returns an individual VPN credential.
- The device identity and credential are preserved under ProgramData across normal upgrades/reinstalls. Existing devices do not need the shared password again.
- The Windows service runs as LocalSystem / Automatic, before user logon, and maintains a heartbeat.
- The admin UI shows all registered computers, VPN IP, online/offline status, editable unique display name, RDP file, connection history, and device revocation.

## Architecture

- Server: Ubuntu Server 26.04, ASP.NET Core on .NET 10, PostgreSQL.
- API: `https://v.csl.by`, normally behind Nginx Proxy Manager.
- VPN data plane: SoftEther VPN, hub `CSL`; Windows clients use the bundled SoftEther 4.44 Build 9807 RTM.
- Client subnet: `10.255.0.0/22`; `10.255.0.1` is excluded from client allocation.
- No default gateway is configured on the VPN adapter.

## Build and test

Requires .NET 10 SDK, 7-Zip, and Inno Setup 6 on Windows.

```powershell
$version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
./packaging/Build-Bundle.ps1 -Version $version
```

Output: `packaging/out/CSL-VPN-Setup-<version>.exe` and `SHA256SUMS.txt`.

CI runs shared/control-plane/Windows service tests, API integration tests against PostgreSQL, and a complete Windows installer build. Tagging `v1.0.2` (or any newer `v*` tag) triggers the release workflow.

## Production validation boundary

CI success verifies compilation, automated tests, and installer packaging. It does not prove a successful live VPN connection. A clean Windows VM install/upgrade/uninstall test, real SoftEther connection, no-default-gateway check, reconnect/reboot test, and two-client L2 traffic test are still required before production rollout. The installer is not yet signed with a CSL code-signing certificate.


## Updates

See [GitHub-based updates](docs/github-updates.md) for weekly automatic updates and manual update actions in the server admin UI and Windows tray.
