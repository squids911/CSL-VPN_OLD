# GitHub-based updates

CSL VPN updates are distributed only from stable GitHub Releases. CI artifacts
from ordinary pushes and pull requests are not installed automatically.

## Windows clients

- The LocalSystem agent checks the latest stable GitHub Release once every
  seven days. It also exposes a protected local named-pipe command for the
  tray's **Check for updates** action.
- The agent downloads the versioned Inno Setup installer and
  `SHA256SUMS.txt` over HTTPS, verifies the installer SHA-256, and only then
  starts the installer silently as LocalSystem.
- The installer upgrades the agent, tray, and bundled SoftEther client while
  preserving the device identity under `%ProgramData%\CSL VPN`.
- The update status is written to
  `%ProgramData%\CSL VPN\updates\status.json` and shown in the tray menu.
- A failed download or checksum check does not alter the installed client.

## Server

The host updater is installed with `sudo bash deploy/install-updater.sh`.
After installation, the admin dashboard reports that weekly checks are enabled.
It installs:
- a weekly systemd timer (Sunday at 04:00 UTC);
- a systemd path unit that responds to an authenticated manual request from
  **Admin UI → Server updates**;
- a root-owned update script.

The updater downloads the source archive for the latest stable GitHub Release,
creates a PostgreSQL custom-format backup, builds a versioned API image, and
recreates only the API container. PostgreSQL is not restarted. It waits for
`/health/ready`; if the new API fails readiness, it restores the database
backup and starts the previous API image.

The host updater communicates with the API through the narrow bind-mounted
`/var/lib/csl-vpn-updater` directory. The API container does not receive the
Docker socket and cannot execute arbitrary host commands.

## Publishing an update

1. Merge and verify the source changes on `integration/admin-ui-main`.
2. Create and push a stable semantic version tag, for example
   `v1.0.1`, from the reviewed commit.
3. `.github/workflows/release-installer.yml` builds the Windows installer,
   generates `SHA256SUMS.txt`, and publishes both as GitHub Release assets.
4. Client agents detect the new version within seven days, or immediately
   after the user selects **Check for updates** in the tray.
5. The server detects it during the weekly timer, or when an administrator
   selects **Check for updates and install** in the server admin UI.

Do not publish a release tag until CI has passed and the server migration
sequence has been reviewed for compatibility with the deployed database.
