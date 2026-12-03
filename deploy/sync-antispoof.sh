#!/bin/sh
# sync-antispoof.sh — keep the cslvpn-active ipset in sync with the control
# plane's address pool and (re)assert the anti-spoofing iptables rules.
#
# A VPN client may source traffic only from the address the control plane
# currently has reserved for its device. Anything else arriving from the tap
# (unassigned pool addresses, the gateway 10.255.0.1, LAN or public spoofs)
# is dropped. IPv6 on the tap is dropped entirely (the VPN is IPv4-only).
#
# Installed by deploy/install-antispoof.sh on the CSL VPN host; systemd units:
#   csl-vpn-antispoof.service  (oneshot: create set + rules, idempotent)
#   csl-vpn-antispoof-sync.timer  (every 30s: refresh set from PostgreSQL)
set -eu

# The oneshot service and the sync timer may fire together; serialize.
exec 9>/run/csl-vpn-antispoof.lock
flock -n 9 || exit 0

SET=cslvpn-active
TAP="${CSLVPN_TAP:-tap_tap_csl}"
ENV_FILE="${CSLVPN_ENV_FILE:-/opt/csl-vpn/deploy/.env}"

# Database coordinates follow deploy/.env; the defaults match the documented
# installation so an existing host keeps working without changes.
env_value() {
    key="$1"; default="$2"; value=""
    if [ -f "$ENV_FILE" ]; then
        value="$(sed -n "s/^[[:space:]]*${key}[[:space:]]*=[[:space:]]*//p" "$ENV_FILE" | tail -n 1 \
            | sed -e 's/[[:space:]]*$//' -e 's/^["'"'"']//' -e 's/["'"'"']$//')"
    fi
    printf '%s' "${value:-$default}"
}

PROJECT="$(env_value COMPOSE_PROJECT_NAME deploy)"
DB_CONTAINER="${CSLVPN_DB_CONTAINER:-${PROJECT}-db-1}"
DB_USER="$(env_value POSTGRES_USER cslvpn)"
DB_NAME="$(env_value POSTGRES_DB cslvpn)"

ipset create "$SET" hash:ip -exist

# Anti-spoof rules (idempotent). Position 1 keeps them ahead of Docker/UFW.
for chain in FORWARD INPUT; do
    iptables  -C "$chain" -i "$TAP" -m set ! --match-set "$SET" src -j DROP 2>/dev/null \
        || iptables  -I "$chain" 1 -i "$TAP" -m set ! --match-set "$SET" src -j DROP
    ip6tables -C "$chain" -i "$TAP" -j DROP 2>/dev/null \
        || ip6tables -I "$chain" 1 -i "$TAP" -j DROP
done

# Refresh the set atomically from the database (reserved addresses only).
TMP=$(mktemp)
trap 'rm -f "$TMP"' EXIT
echo "create ${SET}-new hash:ip -exist" > "$TMP"
docker exec "$DB_CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" -tAc \
    "SELECT 'add ${SET}-new ' || host(address) FROM address_pool WHERE reserved_by IS NOT NULL" >> "$TMP"
ipset restore < "$TMP"
ipset swap "${SET}-new" "$SET"
ipset destroy "${SET}-new"
