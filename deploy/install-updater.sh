#!/usr/bin/env bash
set -Eeuo pipefail
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEPLOY_ROOT="/opt/csl-vpn"
STATE_ROOT="/var/lib/csl-vpn-updater"
install -d -o root -g root -m 0755 "$STATE_ROOT"
install -d -o 1654 -g 1654 -m 0770 "$STATE_ROOT/api"
if [[ ! -f "$STATE_ROOT/current-tag" ]]; then
  baseline_tag="$(curl -fsSL --retry 2 -H 'Accept: application/vnd.github+json' -H 'User-Agent: CSL-VPN-Updater-Installer' "https://api.github.com/repos/squids911/CSL-VPN/releases/latest" 2>/dev/null | python3 -c 'import json,sys; print(json.load(sys.stdin).get("tag_name",""))' 2>/dev/null || true)"
  if [[ "$baseline_tag" =~ ^v?[0-9][A-Za-z0-9._-]{0,63}$ ]]; then
    printf '%s\n' "$baseline_tag" >"$STATE_ROOT/current-tag"
  else
    printf 'baseline-before-first-release\n' >"$STATE_ROOT/current-tag"
  fi
  chmod 0644 "$STATE_ROOT/current-tag"
fi
if [[ ! -f "$STATE_ROOT/api/status.json" ]]; then
  printf '{"status":"ready","message":"Weekly GitHub update checks are enabled; use the admin button to check now."}\n' >"$STATE_ROOT/api/status.json"
  chmod 0644 "$STATE_ROOT/api/status.json"
fi
install -o root -g root -m 0750 "$REPO_ROOT/deploy/update-server.sh" "$DEPLOY_ROOT/deploy/update-server.sh"
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.service" /etc/systemd/system/csl-vpn-server-update.service
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.timer" /etc/systemd/system/csl-vpn-server-update.timer
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.path" /etc/systemd/system/csl-vpn-server-update.path
systemctl daemon-reload
systemctl enable --now csl-vpn-server-update.timer csl-vpn-server-update.path

# Recreate only the API with the new bind mount and update settings.
# Build directly from this checkout; PostgreSQL is not restarted.
OVERRIDE="$STATE_ROOT/install-compose.override.yaml"
cat >"$OVERRIDE" <<YAML
services:
  api:
    image: deploy-api:install
    build:
      context: "$REPO_ROOT"
      dockerfile: src/CSL.Vpn.ControlPlane/Dockerfile
YAML
API_ADDRESS="$(sed -n 's/^[[:space:]]*API_BIND_ADDRESS[[:space:]]*=[[:space:]]*//p' "$DEPLOY_ROOT/deploy/.env" | tail -n 1)"
API_PORT_VALUE="$(sed -n 's/^[[:space:]]*API_PORT[[:space:]]*=[[:space:]]*//p' "$DEPLOY_ROOT/deploy/.env" | tail -n 1)"
API_ADDRESS="${API_ADDRESS:-10.254.100.252}"
API_PORT_VALUE="${API_PORT_VALUE:-8088}"

docker compose --env-file "$DEPLOY_ROOT/deploy/.env" \
  -f "$REPO_ROOT/deploy/compose.yaml" -f "$OVERRIDE" config -q
docker compose --env-file "$DEPLOY_ROOT/deploy/.env" \
  -f "$REPO_ROOT/deploy/compose.yaml" -f "$OVERRIDE" up -d --no-deps --force-recreate --build api
ready=0
for _ in $(seq 1 30); do
  if curl -fsS "http://${API_ADDRESS}:${API_PORT_VALUE}/health/ready" >/dev/null; then ready=1; break; fi
  sleep 2
done
if [[ "$ready" -ne 1 ]]; then
  echo "API did not become ready after enabling the updater mount." >&2
  exit 1
fi

# Anti-spoofing is part of the host deployment, not an optional manual step.
"$REPO_ROOT/deploy/install-antispoof.sh"
printf '%s\n' "$REPO_ROOT" >"$STATE_ROOT/current-source"
chmod 0644 "$STATE_ROOT/current-source"

echo "CSL VPN updater installed. Weekly schedule: Sunday 04:00 UTC."
