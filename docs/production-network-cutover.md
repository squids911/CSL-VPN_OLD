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
| UDP | As configured by SoftEther | UDP acceleration / NAT traversal; a fixed inbound port may not be required |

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

Ensure public TCP 443 reaches NPM (`10.254.100.251`). If the router already
forwards 443 to NPM, no router change is needed: update the existing NPM Proxy
Host for `v.csl.by` so its upstream is `http://10.254.100.252:8088`. If
public TCP 443 is forwarded directly to `10.254.100.252`, change that
destination to NPM. Keep public TCP 5555 forwarded to
`10.254.100.252`.

CSL VPN leaves SoftEther's default UDP acceleration and NAT traversal enabled.
SoftEther negotiates UDP acceleration automatically when available and can
fall back to its TCP transport. This is not a separate CSL client mode switch.
A fixed UDP port forward is not necessarily required for NAT traversal.

Before adding or changing any UDP rule, inspect the actual SoftEther listener
and active configuration:

```bash
sudo ss -lunp | grep vpnserver || true
cfg="$(sudo find / -type f -name vpn_server.config -print -quit 2>/dev/null)"; if [ -n "$cfg" ]; then sudo grep -niE 'UdpAccelPort|DisableNatTraversal|DisableUdpAcceleration' "$cfg"; else echo "vpn_server.config not found"; fi
```

Do not assume the planned port 28457 is active. Only forward a fixed UDP port
if the running SoftEther configuration actually uses it.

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
