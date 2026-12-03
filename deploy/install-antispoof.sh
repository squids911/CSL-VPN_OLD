#!/usr/bin/env bash
set -Eeuo pipefail

# Installs the host-side anti-spoofing units used by the SoftEther tap.
# Called automatically by deploy/install-updater.sh; rerunning is idempotent.
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEPLOY_ROOT="${CSLVPN_DEPLOY_ROOT:-/opt/csl-vpn}"
TAP="${CSLVPN_TAP:-tap_tap_csl}"

install -d -o root -g root -m 0755 "$DEPLOY_ROOT/deploy"
install -o root -g root -m 0750 "$REPO_ROOT/deploy/sync-antispoof.sh" "$DEPLOY_ROOT/deploy/sync-antispoof.sh"

cat >/etc/systemd/system/csl-vpn-antispoof.service <<UNIT
[Unit]
Description=Create CSL VPN anti-spoofing ipset and iptables rules
After=docker.service network-online.target
Wants=network-online.target

[Service]
Type=oneshot
User=root
Environment=CSLVPN_TAP=$TAP
Environment=CSLVPN_ENV_FILE=$DEPLOY_ROOT/deploy/.env
ExecStart=$DEPLOY_ROOT/deploy/sync-antispoof.sh
RemainAfterExit=yes

[Install]
WantedBy=multi-user.target
UNIT

cat >/etc/systemd/system/csl-vpn-antispoof-sync.service <<UNIT
[Unit]
Description=Refresh the CSL VPN anti-spoofing ipset from the control-plane database
After=csl-vpn-antispoof.service docker.service

[Service]
Type=oneshot
User=root
Environment=CSLVPN_TAP=$TAP
Environment=CSLVPN_ENV_FILE=$DEPLOY_ROOT/deploy/.env
ExecStart=$DEPLOY_ROOT/deploy/sync-antispoof.sh
UNIT

cat >/etc/systemd/system/csl-vpn-antispoof-sync.timer <<'UNIT'
[Unit]
Description=Refresh the CSL VPN anti-spoofing ipset every 30 seconds

[Timer]
OnBootSec=30s
OnUnitActiveSec=30s
AccuracySec=5s
Unit=csl-vpn-antispoof-sync.service

[Install]
WantedBy=timers.target
UNIT

systemctl daemon-reload
systemctl enable csl-vpn-antispoof.service csl-vpn-antispoof-sync.timer
systemctl restart csl-vpn-antispoof.service
systemctl enable --now csl-vpn-antispoof-sync.timer
echo "CSL VPN anti-spoofing units installed for $TAP."
