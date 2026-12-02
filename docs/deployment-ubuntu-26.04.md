# Ubuntu Server 26.04 deployment notes (draft)

This runbook deploys only the current management-plane scaffold. It does not create a working VPN tunnel.

## Network assumptions

- Ubuntu/API host: `10.254.100.252`.
- Nginx Proxy Manager: `10.254.100.251`.
- NPM: `10.254.100.251`; API upstream is HTTP `10.254.100.252:8088`.
- PostgreSQL is private to the Docker network and has no host-published port.
- Do not forward TCP 8088 or 5432 from the router to the Internet.
- The Windows client uses `https://v.csl.by` for enrollment and heartbeats. Public TCP 443 must therefore reach NPM (`10.254.100.251`), not the SoftEther host. SoftEther clients use TCP 5555 (`10.254.100.252:5555`); its local TCP 443 listener may remain enabled but will no longer be reachable through the public 443 NAT rule.
- Keep the existing UDP forwarding only after verifying which UDP port SoftEther is actually listening on. Do not assume the planned port 28457 is active without checking `ss -lunp`.

## Prerequisites

Install Docker Engine and the Docker Compose v2 plugin using the supported instructions for Ubuntu Server 26.04. Verify:

```bash
docker --version
docker compose version
```

Before changing UFW, confirm the current SSH allow rule so you do not lock yourself out.

## Configure and start

From the repository root:

```bash
umask 077
cp deploy/.env.example deploy/.env
openssl rand -hex 32
```

Edit `deploy/.env`: replace `POSTGRES_PASSWORD` and `ADMIN_API_KEY` with generated random hex values. Do not commit or send this file. The hex format avoids connection-string delimiter characters. `ADMIN_API_KEY` guards the `/admin` surface (device listing and revocation). The shared network password for automatic device enrollment is configured separately in `/admin/ui`.

Validate the Compose configuration and start the services:

```bash
docker compose --env-file deploy/.env -f deploy/compose.yaml config
docker compose --env-file deploy/.env -f deploy/compose.yaml up -d --build
docker compose --env-file deploy/.env -f deploy/compose.yaml ps
```

The configured host binding is `10.254.100.252:8088`. If that address is not assigned to this Ubuntu host, stop and correct `API_BIND_ADDRESS` rather than binding the API publicly by accident.

## Restrict the API port

Allow NPM to reach the API on the LAN. Review the existing firewall policy first; do not enable UFW blindly if SSH is not already allowed.

```bash
sudo ufw allow from 10.254.100.251 to any port 8088 proto tcp
sudo ufw status numbered
```

Keep the database port unpublished. Keep router/WAN rules for 8088 and 5432 closed.

## Verify locally

Run from the Ubuntu host or another permitted LAN machine:

```bash
curl -i http://10.254.100.252:8088/health/live
curl -i http://10.254.100.252:8088/health/ready
```

The first endpoint checks that the API process is alive; the second also checks PostgreSQL. Other management features are not implemented yet.

## NPM and certificate notes

For the future API Proxy Host, use scheme `http`, forward host `10.254.100.252`, and port `8088`. Let's Encrypt HTTP-01 validation requires inbound public TCP 80 to reach NPM at `10.254.100.251`. A 404 for an arbitrary, nonexistent ACME challenge path is expected. A certificate alone does not solve the current public TCP 443 conflict with SoftEther. Do not enable Force SSL until the external 443 routing is deliberately changed and SoftEther access is preserved.

## Database initialization and backups

`0001_initial.sql` is mounted as a Postgres first-start initialization script. It runs only when the named volume is empty. Do not edit an already-applied migration and expect an existing volume to rerun it; add a new reviewed migration and a migration runner before evolving deployed schemas.

Example logical backup:

```bash
docker compose --env-file deploy/.env -f deploy/compose.yaml exec -T db \
  sh -c 'pg_dump -U "$POSTGRES_USER" "$POSTGRES_DB"' > cslvpn-backup.sql
```

Store backups off-host and test restoration before relying on them.

## Backups (applied 2026-11-18)

`deploy/backup.sh` (host: `/opt/csl-vpn/deploy/`) writes a daily
custom-format pg_dump to `/var/backups/csl-vpn/` (0700), keeps 14 days,
maintains `latest.dump`, and refuses to rotate in a dump smaller than 1 KiB.
systemd: `csl-vpn-backup.service` + `csl-vpn-backup.timer` (03:30 UTC daily).

Restore drill (verified on first install):

```sh
docker exec deploy-db-1 psql -U cslvpn -d postgres -c "DROP DATABASE IF EXISTS cslvpn_restore_test"
docker exec deploy-db-1 psql -U cslvpn -d postgres -c "CREATE DATABASE cslvpn_restore_test"
docker exec -i deploy-db-1 pg_restore -U cslvpn -d cslvpn_restore_test < /var/backups/csl-vpn/latest.dump
# sanity: row counts match the source
docker exec deploy-db-1 psql -U cslvpn -d cslvpn_restore_test -tAc \
  "SELECT (SELECT count(*) FROM devices), (SELECT count(*) FROM address_pool), (SELECT count(*) FROM schema_migrations)"
docker exec deploy-db-1 psql -U cslvpn -d postgres -c "DROP DATABASE cslvpn_restore_test"
```

Copy `latest.dump` off-host (rsync/scp to a backup target) — the dump alone
is sufficient: SoftEther state is static config (backed up as
`/usr/vpnserver/vpn_server.config.bak-*`), everything else rebuilds from the
repository.

## Anti-spoofing (applied 2026-11-18)

A VPN client may source traffic only from the address the control plane has
currently reserved for it. `deploy/sync-antispoof.sh` (on the host,
`/opt/csl-vpn/deploy/`) maintains the ipset `cslvpn-active` from the database
and asserts drop rules at the head of FORWARD/INPUT for `tap_tap_csl`; IPv6
on the tap is dropped outright. systemd: `csl-vpn-antispoof.service`
(oneshot, after ufw/docker/vpnserver) and `csl-vpn-antispoof-sync.timer`
(every 30 s). The script takes an flock — concurrent timer/service runs are
safe. Verified: enrolling a device puts its address into the set, revoking
removes it.

## SoftEther L2 anti-spoofing policy

The Linux ipset rules above enforce currently reserved IPv4 source addresses at
the TAP boundary. They do not inspect frames switched internally between VPN
sessions inside the SoftEther Virtual Hub. Add the following per-session
security policy to the wildcard RADIUS user used by this deployment.

In an authenticated `vpncmd` session, select `Hub CSL`, then execute:

```text
UserPolicySet * /NAME:CheckMac /VALUE:yes
UserPolicySet * /NAME:CheckIP /VALUE:yes
UserPolicySet * /NAME:MaxMac /VALUE:1
UserPolicySet * /NAME:MaxIP /VALUE:1
UserPolicySet * /NAME:NoBridge /VALUE:yes
UserPolicySet * /NAME:NoRouting /VALUE:yes
UserPolicySet * /NAME:DHCPNoServer /VALUE:yes
UserPolicySet * /NAME:FilterIPv6 /VALUE:yes
```

This enables SoftEther's duplicate MAC/IP detection and limits each session to
one learned MAC and IPv4 address. It also prevents clients from acting as
bridges, routers, DHCP servers, or using IPv6 inside the IPv4-only VPN. These are SoftEther Virtual Hub policies,
not Linux firewall rules. `CheckIP` / `CheckMac` prevent duplicate identities
learned by the hub; they are not a permanent per-device static-IP binding.
The ipset script enforces the reserved source-IP list at the TAP boundary,
while these hub policies cover duplicate-address attempts between sessions.
For strict static IP-to-device enforcement on traffic switched internally by
the hub, the next step is per-session source-IP ACLs keyed to the authenticated
device GUID (or DHCPForce with a trusted static DHCP mapping). Do not enable
DHCPForce with the current static-address clients: that would reject them.
Confirm that the wildcard account is the account whose policy is applied to
RADIUS sessions, inspect the active policy, and test ARP spoofing between two
real VPN clients before treating L2 protection as fully verified.

## SoftEther data-plane wiring (applied 2026-11-18)

The hub "CSL" authenticates VPN logins against the control plane via RADIUS
(the API embeds a PAP facade, published on `127.0.0.1:1812/udp` only).
`vpncmd` is not installed on the host, so the hub was configured by editing
`/usr/vpnserver/vpn_server.config` while the service was stopped:

1. `systemctl stop vpnserver` and back up `vpn_server.config`.
2. In `declare CSL` → hub options, add:
   `string RadiusServerName 127.0.0.1` and
   `byte RadiusSecret <base64 of RADIUS_SHARED_SECRET>`.
   (`RadiusServerPort 1812` is already the default in the config.)
3. In the same hub's `declare UserList`, add the wildcard user (any unknown
   username falls through to RADIUS per SoftEther docs):

   ```
   declare *
   {
       uint AuthType 4
       uint64 CreatedTime <ms epoch>
       uint64 ExpireTime 0
       uint64 LastLoginTime 0
       string Note Control-plane devices (RADIUS)
       uint NumLogin 0
       string RealName $
       uint64 UpdatedTime <ms epoch>
       wstring AuthRadiusUsername $
   }
   ```

4. `systemctl start vpnserver`, then verify with a real device credential:
   `radtest <device-guid> <credential> 127.0.0.1 0 $RADIUS_SHARED_SECRET`
   must return Access-Accept, and a revoked device must get Access-Reject.

SecureNAT stays disabled: the control plane owns 10.255.0.0/22 and clients
assign their addresses statically. The host masquerades pool traffic towards
non-LAN destinations (persisted by `csl-vpn-nat.service`):

```
iptables -t nat -A POSTROUTING -s 10.255.0.0/22 ! -d 10.254.100.0/24 -j MASQUERADE
```

LAN hosts need a return route for `10.255.0.0/22 via 10.254.100.252` on the
site router if VPN clients must be reachable from the LAN by their real
addresses; otherwise LAN-bound traffic can be masqueraded too.

## Hardening (applied 2026-11-17)

- UFW enabled on the API host: default deny incoming, allow outgoing/routed
  (routed stays open because SoftEther SecureNAT handles VPN client traffic in
  user mode), explicit allows: 22/tcp (SSH), 443/tcp and 5555/tcp (SoftEther).
- The Docker-published API port bypasses UFW, so a DOCKER-USER rule restricts
  10.254.100.252:8088 to NPM (10.254.100.251) only:
  `iptables -I DOCKER-USER -p tcp -d 10.254.100.252 --dport 8088 ! -s 10.254.100.251 -j DROP`.
  Persisted via the `csl-api-guard.service` systemd unit (enabled).
- Recommended NPM hardening (manual, admin UI): in the v.csl.by Proxy Host →
  Advanced tab, restrict the admin surface to the LAN:

  ```nginx
  location /admin/ {
      allow 10.254.100.0/24;
      deny all;
      proxy_pass http://10.254.100.252:8088;
      proxy_set_header Host $host;
      proxy_set_header X-Real-IP $remote_addr;
      proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
      proxy_set_header X-Forwarded-Proto $scheme;
  }
  ```

## Per-device static IPv4 binding (SoftEther Access List)

The control plane can enforce a permanent per-device source IPv4 binding in
Virtual Hub `CSL`. The RADIUS User-Name is the device GUID, so SoftEther's
Access List can scope packet rules to that authenticated session:

- `PASS`, priority `1`, `SRCUSERNAME=<device-guid>`,
  `SRCIP=<reserved-address>/32`.
- `DISCARD`, priority `2`, `SRCUSERNAME=<device-guid>`,
  `SRCIP=0.0.0.0/0`.

SoftEther evaluates the lower numeric priority first. The exact /32 is thus
permitted, and every other IPv4 source address for that GUID is discarded.
The reconciler owns only rules whose note starts with
`CSL-IP-BINDING:v1:`; unrelated administrator rules are preserved. It
rejects priority collisions with non-managed rules at priorities 1 or 2.

The reconciler uses SoftEther's HTTPS JSON-RPC endpoint at `/api/`, not
vpncmd or a shell command. It also sets the Virtual Hub admin option
`ApplyIPv4AccessListOnArpPacket=1`, so the IPv4 source policy is applied to
ARP sender addresses as well. This is required to stop a client from claiming
another device's address using ARP.

### Enablement

1. Confirm that the SoftEther management JSON-RPC API is reachable from the
   API container at `https://10.254.100.252:443/api/`.
2. Ensure the SoftEther server certificate is trusted by the API container.
   Do not disable TLS certificate validation or use a permissive callback.
3. Set the Virtual Hub administrator password and place it in the root-only
   `deploy/.env` file as `SOFTETHER_ADMIN_PASSWORD`.
4. Set `SOFTETHER_IP_BINDING_ENABLED=true` in `deploy/.env`.
5. Recreate the API container. On startup the service clears each active
   device's policy-ready marker, enables ARP filtering, reconciles the
   per-GUID rules, then marks devices ready. RADIUS rejects logins for
   devices whose current IP policy has not been successfully synchronized.

The reconciler checks every 15 seconds. It adds the deny rule before the
allow rule for new devices, replaces obsolete address rules, and removes
managed rules for revoked or no-longer-reserved devices. It never uses the
RADIUS or SoftEther administrator password in a process command line.

There are two Access List entries per enrolled device (up to 2,044 entries
for the 1,022-address pool), below SoftEther's 4,096-entry limit. If the hub
already contains non-managed rules at priorities 1 or 2, reconciliation
fails closed until those rules are reviewed and moved to a lower precedence
(i.e. larger numeric priority). Do not bulk-replace the hub's Access List.

### Verification still required on the live server

After enabling, verify via SoftEther's `EnumAccess` API that every active
GUID has exactly one allow /32 and one deny-all rule, and that
`ApplyIPv4AccessListOnArpPacket` is enabled. Then test with two real VPN
clients: the assigned address must work, a different unused pool address must
be dropped, and an ARP claim for the other client's address must not pass.
The repository changes do not apply settings to the live VPN server until
the feature is enabled and the API container is redeployed.
