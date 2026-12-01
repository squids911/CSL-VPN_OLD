# CSL VPN production network cutover

## Why this is required

The Windows service is configured to call the control plane at
`https://v.csl.by`. The API itself listens on the private LAN at
`10.254.100.252:8088`, behind Nginx Proxy Manager (NPM) on
`10.254.100.251`.

SoftEther also has a TCP listener on port 443 on `10.254.100.252`.
If the router currently forwards public TCP 443 to that host, HTTPS requests
to `https://v.csl.by` reach SoftEther instead of NPM. The Windows client
cannot enroll or heartbeat until public HTTPS is routed to NPM.

## Target routing

| Public traffic | LAN destination | Purpose |
|---|---|---|
| TCP 80 | `10.254.100.251:80` | NPM / Let's Encrypt HTTP-01 |
| TCP 443 | `10.254.100.251:443` | HTTPS control plane |
| TCP 5555 | `10.254.100.252:5555` | SoftEther VPN over TCP |
| UDP (verified SoftEther UDP acceleration port) | `10.254.100.252` | SoftEther UDP acceleration / NAT traversal |

Do not publish TCP 8088, UDP 1812, or PostgreSQL 5432 to the Internet.
The SoftEther server's local TCP 443 listener can remain enabled; it is no
longer the destination of the public TCP 443 NAT rule. The client already
uses TCP 5555 for its SoftEther account.

## NPM configuration

Create or update the Proxy Host:

- Domain: `v.csl.by`
- Scheme: `http`
- Forward host: `10.254.100.252`
- Forward port: `8088`
- Request a valid Let's Encrypt certificate for `v.csl.by`.
- Enable Force SSL only after the public TCP 443 rule reaches NPM.
- Enable HTTP/2 if desired.

In the Proxy Host's Advanced configuration, restrict the admin UI to the
management LAN while keeping health and device API endpoints available to
VPN clients:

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

The API trusts forwarded headers only from `TRUSTED_PROXY_IP=10.254.100.251`.
Do not widen that setting to an entire subnet.

## Router change

Change only the public TCP 443 destination from the SoftEther host
(`10.254.100.252`) to NPM (`10.254.100.251`). Keep public TCP 5555
forwarded to `10.254.100.252`.

Before changing the UDP rule, verify the live listener on the SoftEther host:

```bash
sudo ss -lunp | grep -E 'vpnserver|:28457|:5004' || true
```

Forward the actual configured SoftEther UDP acceleration port to
`10.254.100.252`. If no UDP listener is shown, inspect the active
`vpn_server.config` and SoftEther configuration before changing the router;
do not invent a port number.

## Verification

From a machine outside the LAN:

```powershell
curl.exe -fsS https://v.csl.by/health/ready
```

Expected response:

```json
{"status":"ready"}
```

From the Ubuntu API host:

```bash
curl -fsS http://10.254.100.252:8088/health/ready
sudo ss -lntup | grep -E ':443|:5555|:8088'
```

The external HTTPS request must return the API JSON and a publicly trusted
certificate. A SoftEther protocol response, TLS alert, or certificate warning
means the router/NPM path is not yet correct.

Once this is working, the Windows client can reach enrollment and heartbeat
over HTTPS. SoftEther uses TCP 5555; UDP acceleration remains governed by
the server's actual UDP configuration and NAT rules.
