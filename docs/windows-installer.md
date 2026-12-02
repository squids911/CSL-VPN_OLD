# CSL VPN Windows installer

## What the installer contains

The x64 CSL-VPN-Setup EXE is a single setup package containing:

- the self-contained .NET 10 Windows Service;
- the self-contained Windows Tray application;
- the pinned SoftEther VPN Client 4.44 Build 9807 RTM Windows x64 payload;
- install and uninstall scripts;
- third-party notices and the SoftEther Apache 2.0 license.

The build downloads the SoftEther client from the official SoftEther download mirror, checks its Authenticode signature, extracts the signed package with 7-Zip, expands the length-prefixed zlib DATAFILE payloads using SoftEther's own buffer-capacity semantics, validates the resulting x64 PE headers for vpnclient and vpncmd, and embeds the verified client payload in the setup EXE. The installer repeats the PE validation before registering any service, so a malformed payload is rejected before installation. The end-user does not need to download or install SoftEther separately.

## Install behavior

- Requires 64-bit Windows 10/11 or Windows Server and administrator privileges.
- Installs CSL VPN under Program Files and SoftEther under the CSL VPN installation directory.
- Registers SoftEther as the automatic SEVPNCLIENT Windows service.
- Registers CSL VPN Agent as LocalSystem / Automatic, dependent on SEVPNCLIENT, with service recovery actions.
- Enables the SoftEther tunnel in the installed service configuration. The tunnel uses v.csl.by:5555, hub CSL, and the control-plane-assigned static IPv4 address with no default gateway.
- Removes the legacy CSL VPN Client service and replaces an existing CSL VPN Agent registration. Existing ProgramData device identity is preserved.
- Does not ask for credentials during setup. On first Windows logon, the tray prompts for the shared network password configured by the administrator in `/admin/ui`; the service sends it to the API over HTTPS and automatically registers the device.
- Starts the Tray at user logon. The Tray reads the non-secret status file; device credentials remain protected to SYSTEM and Administrators.
- Uninstall removes the CSL VPN and its bundled SoftEther service but preserves device identity and state by default.

## Build locally on Windows

Install .NET 10 SDK, 7-Zip, and Inno Setup 6, then run from the repository root:

~~~powershell
./packaging/Build-Bundle.ps1 -Version 1.0.0
~~~

Output:

- packaging/out/CSL-VPN-Setup-1.0.0.exe
- packaging/out/SHA256SUMS.txt

The build pins the upstream SoftEther package filename and release. Update the version and download URL together when deliberately upgrading SoftEther.

## Validation boundary

CI builds the actual installer and verifies the output size and checksums. A successful build does not prove a successful real Windows installation or a working VPN session. Before production rollout, run the installer on a clean Windows 10/11 x64 VM and verify:

1. both services start automatically as LocalSystem;
2. the tray can read the status file as a standard user;
3. the tray accepts the network password and the server automatically registers the device, assigns a static IP, and returns a per-device credential;
4. SoftEther creates the CSLVPN adapter and connects to the CSL hub;
5. the VPN adapter receives the assigned /22 address and has no default gateway;
6. reconnect after network loss and reboot works;
7. uninstall removes both services and keeps ProgramData identity; reinstall preserves device identity.

The installer is not code-signed by CSL. SmartScreen may show an unknown-publisher warning until CSL obtains a trusted code-signing certificate.
