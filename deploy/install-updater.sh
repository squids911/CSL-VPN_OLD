#!/usr/bin/env bash
set -Eeuo pipefail
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEPLOY_ROOT="/opt/csl-vpn"
STATE_ROOT="/var/lib/csl-vpn-updater"
install -d -o 1654 -g 1654 -m 0770 "$STATE_ROOT"
install -o root -g root -m 0750 "$REPO_ROOT/deploy/update-server.sh" "$DEPLOY_ROOT/deploy/update-server.sh"
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.service" /etc/systemd/system/csl-vpn-server-update.service
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.timer" /etc/systemd/system/csl-vpn-server-update.timer
install -o root -g root -m 0644 "$REPO_ROOT/deploy/csl-vpn-server-update.path" /etc/systemd/system/csl-vpn-server-update.path
systemctl daemon-reload
systemctl enable --now csl-vpn-server-update.timer csl-vpn-server-update.path
echo "CSL VPN updater installed. Weekly schedule: Sunday 04:00 UTC."
