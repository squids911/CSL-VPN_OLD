# CSL VPN Windows Installer

The x64 installer packages the .NET 10 Windows Service and Tray plus the pinned SoftEther VPN Client 4.44 Build 9807 prerequisite.

## Install behavior

- Requires an elevated administrator session and Windows x64.
- Installs CSL VPN Service and Tray under Program Files as self-contained applications.
- Installs SoftEther VPN Client if `vpncmd.exe` is not already present. The official SoftEther setup wizard is launched as a prerequisite; choose **SoftEther VPN Client** and complete its wizard.
- Creates the CSL VPN Windows service as LocalSystem with delayed automatic start and service recovery actions.
- Sets machine-level management endpoint, SoftEther endpoint, port, and default TCP transport.
- Optionally accepts a one-time enrollment code bound by the administrator to this computer name. It is stored in ProgramData with an ACL for SYSTEM and local Administrators only; the service removes it after successful enrollment.
- Optionally starts the tray app at interactive logon.
- Removes legacy CSL VPN Agent / CSL VPN Client service registrations and the old Agent program directory.
- Preserves `C:\ProgramData\CSL VPN` identity and state. It does not remove SoftEther on CSL VPN uninstall.

## Important

The SoftEther prerequisite is distributed from the official SoftEtherVPN_Stable v4.44-9807-rtm release. SoftEther VPN is distributed under Apache License 2.0; see the bundled third-party license notice. The upstream installer wizard is interactive; it is not silently automated.

This installer is not code-signed. Windows SmartScreen may show an unknown-publisher warning until CSL has a trusted code-signing certificate.

The service uses the initial SoftEther integration from PR #2. It still requires end-to-end testing against the live VPN host, including driver installation, adapter creation, transport behavior, reconnect, and two-client L2 traffic. Installation success alone does not prove a working VPN session.

## Build

GitHub Actions publishes `cslvpn-windows-installer-x64`, containing the installer EXE and SHA-256 manifest. The SoftEther upstream asset is downloaded from its pinned official release URL during CI.
