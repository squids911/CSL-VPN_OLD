# Security policy

CSL VPN controls network access for enrolled Windows machines. Please treat
reports as sensitive and do not open a public issue for an unfixed problem.

## Reporting a vulnerability

Contact the repository owner (`@squids911`) privately, for example through a
GitHub security advisory on this repository. Include:

- affected version or commit,
- the deployment mode (`/enroll`, RADIUS, SoftEther IP binding, admin UI,
  Windows agent, installer),
- reproduction steps and the impact you believe is possible.

You will receive an acknowledgement, an assessment, and a coordinated
disclosure date. Please do not test against production infrastructure that
carries real traffic without written permission.

## Supported versions

Only the latest published GitHub Release (`releases/latest`) is supported with
security fixes. Older tags may be re-released as hotfixes when the issue is
severe.

## Security model (summary)

- The shared network password authorizes first-time enrollment only. It is
  stored as a PBKDF2-SHA256 verifier (600 000 iterations, 16-byte salt).
- Every device gets a random 32-byte bearer credential; only its SHA-256 hash is
  stored. Credentials are revocable and rotate on re-enrollment.
- The admin REST surface requires `X-Admin-Key`; the admin UI uses HMAC-signed
  HttpOnly/SameSite=Strict cookies with per-form CSRF tokens.
- RADIUS (UDP 1812) accepts a session only for a non-revoked device whose
  SoftEther per-GUID IPv4 ACL has been read back and verified
  (`vpn_devices.vpn_policy_synced_at`). It is published on loopback only.
- SoftEther administrator passwords and device credentials are never placed on
  process command lines.
- Known limitations are tracked in `docs/architecture.md`: no MAC-to-IP binding
  inside the pool, no site isolation for overlapping subnets, and the Windows
  installer is not yet Authenticode-signed.
