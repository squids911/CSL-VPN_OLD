# Architecture notes

## Control plane

The control plane is an ASP.NET Core API with PostgreSQL. Devices enroll automatically by presenting the shared network password configured in the admin UI. The server stores only a PBKDF2-SHA256 verifier for that password, assigns a unique address transactionally, and issues a random per-device bearer credential stored as a SHA-256 hash. There is no administrator approval queue. Existing devices use their individual credentials; rotating the shared password does not invalidate them.

Future credentials must be generated with a cryptographically secure random generator, stored only as hashes, transmitted only over authenticated TLS, and revocable. First-time enrollment is password-authorized; subsequent client starts use the persisted per-device credential. Device IP allocation must use a database transaction/locking strategy to avoid duplicate leases under concurrent enrollments.

### Enrollment trust model

`POST /enroll` authenticates the *shared network password*, not the caller. The
device GUID is supplied by the client, so the endpoint deliberately trusts the
holder of the password to create an identity, and:

- a new GUID creates a new device with its own address and credential;
- an existing non-revoked GUID is treated as the same install: its credential
  rotates and its active session ends (re-enrollment never silently rebinds a
  live device to another machine, but it does invalidate the old credential);
- a GUID revoked as `inactive` may enroll again and receives a new lease;
- a GUID revoked as `admin` is rejected with `device_revoked` (403).

Mitigations: enrollment is rate-limited per client IP (30/min behind a trusted
proxy), the password is verified with PBKDF2-SHA256 at 600 000 iterations
(work is paid before any database write), display names are unique, and a
re-enrolled device stays RADIUS-closed until the SoftEther ACL for its current
address is read back. Residual risk: anyone with the shared password can enroll
an arbitrary number of devices until the administrator rotates it, and can
trigger credential rotation for a known GUID. Rotating the shared password
does not affect already enrolled devices; revoking devices and watching the
admin UI device list is the operational control.

## Network placement

NPM is the planned public TLS edge. It forwards requests to the API over the private LAN at `10.254.100.252:8088`. PostgreSQL stays inside the Compose network. The API's host port must be restricted to NPM and trusted administration sources by the host firewall.

The public 443 forwarding currently serves SoftEther. Certificate issuance via HTTP-01 on port 80 and serving the API over public HTTPS on port 443 are separate concerns. Resolve the 443 routing before enabling Force SSL or changing SoftEther.

## Data plane

The data plane is SoftEther VPN end to end: the existing server (hub "CSL",
TCP 5555) and the SoftEther VPN Client bundled with the Windows agent. The
SoftEther protocol gives Ethernet/L2 with built-in NAT traversal; the
management agent drives the bundled client (vpncmd) and owns the IP
configuration.

Address ownership: SecureNAT is disabled on the hub, so nothing hands out
DHCP leases. The control plane owns the address pool (10.255.0.0/22, gateway
10.255.0.1 excluded) and the client statically assigns its allocated address
to the virtual adapter. The hub is locally bridged to the host tap
(`tap_tap_csl`, 10.255.0.1/22); the host routes and masquerades pool traffic
towards non-LAN destinations.

Authentication: the hub has a wildcard user "*" with RADIUS auth. The API
embeds a minimal RADIUS PAP facade (RFC 2865, UDP 1812 published on
127.0.0.1 only) that accepts a login only when User-Name is a device GUID and
User-Password matches a non-revoked credential of that non-revoked device.
SoftEther hashes the password with MD5 for transport, but only over loopback;
the credential itself is a high-entropy token. Revocation takes effect on the
next (re)connect; existing sessions end when the device's control-plane
credential is forgotten (the agent disconnects on 401).

Known gaps, to close before production traffic claims:

- Anti-spoofing v1 is live (see the deployment runbook): the host drops any
  packet from the tap whose source IP is not currently reserved in the
  control-plane pool (ipset `cslvpn-active`, refreshed every 30s), and all
  IPv6 on the tap. Remaining L2 gap: a client can still ARP-spoof *another
  assigned* address (no MAC↔IP binding yet).
- Hairpin: inside the tunnel, the agent still reaches the control plane via
  the public name (https://v.csl.by), which requires the site router to
  hairpin NAT its own public address. Validate during the hardware soak; the
  fallback is a LAN-side address for the API or split-horizon DNS.
- MTU/framing, reconnect storms, and adapter lifecycle are validated only in
  unit tests; the client tunnel manager still needs a real-hardware soak.
- Overlapping physical site subnets must not be bridged blindly. Site-aware
  routing/translation and isolation require a separate design and
  threat-model review.
