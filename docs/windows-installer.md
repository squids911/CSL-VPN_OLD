# CSL VPN Windows installer

## Package contents

The x64 setup package contains the self-contained .NET 10 Windows Service, the Windows Tray application, the pinned SoftEther VPN Client 4.44 Build 9807 RTM x64 payload, install/uninstall scripts, third-party notices, and the SoftEther Apache 2.0 license.

The build verifies the downloaded SoftEther package, extracts its client payload, and validates the resulting x64 executables before packaging.

## Why the SoftEther VPN Client stays pinned to 4.44 Build 9807 RTM

Two upstream channels were evaluated on 2026-12-03 by inspecting the actual packages in CI:

| Package | Size | Authenticode | Payload |
| --- | --- | --- | --- |
| `softether-vpnclient-v4.44-9807-rtm-...-intel.exe` (SoftEtherVPN_Stable) | 56 249 368 | **Valid**, `CN=SOFTETHER CORPORATION` | `VPNCLIENT_X64.EXE`, `VPNCMD_X64.EXE`, `RAW_HAMCORE.SE2`, `INSTALL_SRC.DAT` |
| `softether-vpnclient-5.02.5192.x64.exe` (SoftEtherVPN, Developer Edition) | 42 286 592 | **NotSigned** | `installer.exe`/resources only; no `DATAFILE` tree |

So the Developer Edition build is not a drop-in replacement: it is unsigned, and it does not ship the `DATAFILE` payload this packager extracts and verifies. Moving to 5.x would mean redesigning the extraction *and* losing the signature check that currently gates the build.

The adapter driver is not one of those `DATAFILE` files. SoftEther stores it inside `hamcore.se2` under `DriverPackages/Ne06_Win10/<arch>/` and extracts it on demand when a virtual adapter is created. `neodrvr.sys` therefore does not appear as a standalone file in `{app}\softether`, which is why the client reports the driver's absence through `FindAdapterDriver` (which searches `DriverPackages` too) rather than through a plain file check.

Revisit this pin when either (a) upstream publishes a signed 5.x client with the same `DATAFILE` layout, or (b) the server moves to a SoftEther version that a 4.44 client can no longer talk to — protocol compatibility, not packaging, would force the upgrade.

## Install behavior

- Requires 64-bit Windows 10/11 or Windows Server and administrator privileges.
- Installs CSL VPN under Program Files.
- If `SEVPNCLIENT` already exists, setup validates its executable and adjacent `hamcore.se2`, reuses that installation, and does not change its startup type or remove its files/configuration.
- If SoftEther is not installed, the bundled client is installed and registered as `SEVPNCLIENT`.
- Registers CSL VPN Agent as LocalSystem / Automatic, dependent on `SEVPNCLIENT`, with service recovery actions.
- Enables the tunnel by default for new installs and for upgrades from 1.0.2 and earlier. An administrator who wants it kept off sets `C:\ProgramData\CSL VPN\tunnel-enabled.txt` to `false`; that preference survives upgrades and reinstalls.
- When enabled by the administrator, the tunnel connects to `v.csl.by:5555`, hub `CSL`, and uses the control-plane-assigned static IPv4 address without adding a default gateway.
- Sets the service's SoftEther directory to the actual reused or newly installed client location.
- Removes only obsolete CSL VPN service registrations. It does not uninstall or delete SoftEther, including installations shared with other VPN clients.
- Does not ask for credentials during setup. The tray prompts for the shared network password configured by the administrator in `/admin/ui`; the service sends it to the API over HTTPS and registers the device.
- Shows a checked “Launch CSL VPN” checkbox on the final installer page. If selected (the default), setup starts the Tray application for the current user without waiting for it to exit. If cleared, the Tray still starts automatically at the user's next logon. Silent installations skip the interactive launch.
- Starts the Tray at user logon. The Tray reads the non-secret status file; device credentials remain protected to SYSTEM and Administrators.

## Uninstall behavior

Uninstall removes CSL VPN Agent, the legacy CSL VPN Client service, and the Tray startup entry. It deliberately leaves `SEVPNCLIENT`, SoftEther binaries, SoftEther configuration, and other VPN data untouched. Device identity and state in ProgramData are preserved by default. Use `-Purge` only when intentionally removing CSL VPN's ProgramData.

The SoftEther payload directory is retained by Inno Setup on uninstall so that an installation created by CSL VPN is not silently removed while another VPN may still depend on it. If that SoftEther installation is no longer needed, remove it separately using the vendor's supported uninstaller after verifying that no other VPN uses it.

## Build locally on Windows

Install .NET 10 SDK, 7-Zip, and Inno Setup 6, then run from the repository root:

~~~powershell
$version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
./packaging/Build-Bundle.ps1 -Version $version
~~~

Output:
- `packaging/out/CSL-VPN-Setup-<version>.exe`
- `packaging/out/SHA256SUMS.txt`

## Validation boundary

CI builds the installer and verifies the output. A successful build does not prove a successful real Windows installation or a working VPN session. Before rollout, test on clean Windows 10/11 x64 and an upgrade VM, including reuse of an existing SoftEther service, tray password entry, device enrollment, adapter creation, static /22 address, no default gateway, reconnect after reboot, and uninstall/reinstall with preserved identity.

The installer is not code-signed by CSL. SmartScreen may show an unknown-publisher warning until CSL obtains a trusted code-signing certificate.