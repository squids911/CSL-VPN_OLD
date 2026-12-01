#!/usr/bin/env bash
set -Eeuo pipefail
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEPLOY_ROOT="/opt/csl-vpn"
STATE_ROOT="/var/lib/csl-vpn-updater"
install -d -o 1654 -g 1654 -m 0770 "$STATE_ROOT"
if [[ ! -f "$STATE_ROOT/current-tag" ]]; then
  baseline_tag="$(curl -fsSL --retry 2 -H 'Accept: application/vnd.github+json' -H 'User-Agent: CSL-VPN-Updater-Installer' "https://api.github.com/repos/squids911/CSL-VPN/releases/latest" 2>/dev/null | python3 -c 'import json,sys; print(json.load(sys.stdin).get("tag_name",""))' 2>/dev/null || true)"
  if [[ "$baseline_tag" =~ ^v?[0-9][A-Za-z0-9._-]{0,63}$ ]]; then
    printf '%s\\n' "$baseline_tag" >"$STATE_ROOT/current-tag"
  else
    printf 'baseline-before-first-release\\n' >"$STATE_ROOT/current-tag"
  fi
  chmod 0644 "$STATE_ROOT/current-tag"
fi
install -o root -g root -m 0750 "$REPO_ROOT/deploy/update-server.sh" "$DEPLOY_ROOT/deploy/update-server.sh"
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.service" /etc/systemd/system/csl-vpn-server-update.service
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.timer" /etc/systemd/system/csl-vpn-server-update.timer
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.path" /etc/systemd/system/csl-vpn-server-update.path
systemctl daemon-reload
systemctl enable --now csl-vpn-server-update.timer csl-vpn-server-update.path
echo "CSL VPN updater installed. Weekly schedule: Sunday 04:00 UTC."
