# Changes from the 2026-12-03 repository analysis

This file lists what was fixed in response to
[`docs/repository-analysis-2026-12-03.md`](repository-analysis-2026-12-03.md),
and what is intentionally left for a human decision. Every item has a status so
the remaining work stays visible.

## Fixed in code

| Report item | Change | Where |
|---|---|---|
| §5.1 tunnel off by default | `Tunnel.Enabled` defaults to `true` in the payload and in code; `Install-CslVpn.ps1` writes the administrator preference to `C:\ProgramData\CSL VPN\tunnel-enabled.txt`, which survives upgrades, and enables the tunnel once for machines upgraded from ≤1.0.2 | `src/CSL.Vpn.WindowsService/appsettings.json`, `Tunnel/SoftEtherTunnelManager.cs`, `packaging/Install-CslVpn.ps1` |
| §5.2 reconciler killed the host | Misconfiguration now clears readiness, logs `LogCritical` and returns instead of throwing out of `ExecuteAsync`; the validation rule is a pure, unit-tested `IsConfigurationValid` | `Security/SoftEtherIpBindingService.cs` |
| §5.3 CI/push hygiene | CI triggers cover `feature/**`, `fix/**`, `release/**`, `integration/**`, `arena/**`; actions bumped to v5 (`checkout`, `setup-dotnet`, `upload-artifact`); shell-syntax gate now checks all four deploy scripts | `.github/workflows/*` |
| §5.6 version drift | One source of truth: `Build-Bundle.ps1` reads `Directory.Build.props` when `-Version` is omitted, `.iss` defaults are placeholders, README/docs no longer name a stale version | `packaging/*`, `README.md`, `docs/windows-installer.md` |
| §5.8 wrong unique-violation mapping | Only `devices_display_name_lower_uq` maps to `display_name_in_use`; other unique violations return 500; admin UI rename pre-checks case-insensitively before the update | `EnrollmentEndpoints.cs`, `AdminUi/AdminUiEndpoints.cs` |
| §5.9 admin UI logged nothing | Sign-in accepted/rejected, sign-out, password rotation, revoke and rename are logged with the remote IP — never the key, password or credential | `AdminUi/AdminUiEndpoints.cs` |
| §5.10 enrollment trust model | Documented explicitly, including the residual risk and the operational control | `docs/architecture.md`, `docs/api.md` |
| §5.11 unsigned silent updates | New `WindowsExecutableSignature` verifies Authenticode via `WinVerifyTrust`. With `Updater:PinnedSignerSubject` set, only a correctly signed installer is run; without it the verified download is reported as `manual` and never executed (the tray shows “manual install required”) | `ClientUpdateService.cs`, `WindowsExecutableSignature.cs`, `TrayContext.cs` |
| §5.12 hard-coded deployment values | `update-server.sh` and `sync-antispoof.sh` read `API_BIND_ADDRESS`, `API_PORT`, `COMPOSE_PROJECT_NAME`, `POSTGRES_USER/DB` from `deploy/.env` (defaults keep existing hosts working). New `deploy/install-antispoof.sh` installs the oneshot service plus the 30-second timer and is called by `install-updater.sh` | `deploy/*` |
| §5.13 updater image tag | `deploy-api:pr13-updates` → `deploy-api:install`, readiness URL from `.env` | `deploy/install-updater.sh` |
| §5.14 missing repo artefacts | Added `CSL.Vpn.slnx`, `.editorconfig`, `SECURITY.md`, `LICENSE` (proprietary CSL), `.github/dependabot.yml` | repo root, `.github/` |
| §3.3 dead table | Migration `0007_drop_enrollment_codes.sql` removes the unused `enrollment_codes` table; migration tests updated | `db/migrations/`, `tests/…/MigrationRunnerTests.cs` |

## CI

All three jobs (`dotnet`, `installer`, `integration`) pass on PR #30:
<https://github.com/squids911/CSL-VPN/pull/30>.

## Verified by tests

- `Misconfiguration_is_detected_before_any_softether_call` (6 cases) — configuration guard.
- `Tunnel_is_enabled_by_default_when_the_configuration_omits_it`, `Tunnel_can_still_be_disabled_explicitly` — tunnel default.
- Migration list assertions extended with `0007`.

## Still requires a human / external access

| Item | Why | Suggested action |
|---|---|---|
| **Delete 21 stale branches** | Requires pushing branch deletions to `origin`; the report lists exactly which ones are merged (14), rebase duplicates (13) or dead/unsafe (4) | Review `§3` of the report, then `git push origin --delete <branch>` for the approved list |
| **Branch protection on `main`** | Repository settings, not code | Require a PR and green CI for `main`; enable “Require status checks” with the three CI jobs |
| **Code-signing certificate** | Needs a CSL certificate / HSM | Sign the installer, set `ReleaseSignerSubject` in the build and `Updater:PinnedSignerSubject` on clients, then turn on silent updates |
| **Live validation** (`docs/roadmap.md`) | Needs real Windows hardware and a real SoftEther server | Clean Win10/11 VM install → upgrade → uninstall; LocalSystem before logon; enrollment; reconnect/reboot; two-client L2 traffic; MTU; hairpin NAT |
| **History rewrite** | Cannot be undone safely | Stop force-pushing `main`; document the current baseline once |

## Notes for review

- `AdminUiEndpoints.cs` intentionally still serves an HTTP admin session (cookie
  without `Secure`) when TLS termination is not configured, because on-site use
  over the private LAN depends on it; the downgrade is now logged loudly on every
  such login. If you prefer a hard failure (426), it is a three-line change.
- The admin UI is still one file with inline CSS/JS. Splitting it into Razor
  pages or static assets was not done here to keep the change reviewable.
