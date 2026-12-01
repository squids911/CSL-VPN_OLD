# CSL VPN Windows Client

Windows client components:
- CSLVpn.Service — Windows service running as LocalSystem.
- CSLVpn.Tray — per-user system-tray application.
- CSLVpn.Client.Core — shared management API and identity logic.

Target: Windows 10/11 and Windows Server x64, .NET 10 self-contained deployment.

## Installer

The release pipeline creates a self-contained CSL-VPN-Setup-<version>-win-x64.exe using Inno Setup. It installs the service and tray under Program Files, creates the service with delayed automatic start as LocalSystem, configures restart recovery, and optionally starts the tray at interactive logon.

The wizard optionally accepts a one-time enrollment code. The code is stored in ProgramData with an ACL limited to SYSTEM and local Administrators, is never passed on a command line or embedded in the installer, and is deleted after successful enrollment.

The installer removes the legacy CSL VPN Agent and CSL VPN Client service registrations and the old Program Files\CSL VPN\agent directory. It deliberately preserves C:\ProgramData\CSL VPN so upgrades do not silently destroy device identity. It does not remove the separately installed SoftEther service/driver.

## Current capability boundary

This installer packages the current management-plane client. Windows data-plane engines, restricted service/tray IPC, and end-to-end VPN connectivity are not yet complete in this branch. Installation and service startup must not be interpreted as a connected VPN tunnel.

## Enrollment and identity

The management endpoint defaults to https://v.csl.by/. A one-time bootstrap code can be entered during setup. The service stores its persistent identity and device credential using Windows DPAPI under the LocalSystem account. Do not copy identity files between machines.

## Local build

```powershell
dotnet publish .\src\CSLVpn.Service\CSLVpn.Service.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\installer\payload\service
dotnet publish .\src\CSLVpn.Tray\CSLVpn.Tray.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\installer\payload\tray
iscc .\installer\CSLVpn.iss
```
