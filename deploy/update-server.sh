#!/usr/bin/env bash
set -Eeuo pipefail

REPOSITORY="squids911/CSL-VPN"
DEPLOY_ROOT="/opt/csl-vpn"
RELEASE_ROOT="/opt/csl-vpn-releases"
STATE_ROOT="/var/lib/csl-vpn-updater"
API_STATE_ROOT="$STATE_ROOT/api"
BACKUP_ROOT="/var/backups/csl-vpn"
ENV_FILE="$DEPLOY_ROOT/deploy/.env"
COMPOSE_FILE=""
OVERRIDE_FILE="$STATE_ROOT/compose.override.yaml"
LOCK_FILE="/run/lock/csl-vpn-server-update.lock"

# Deployment-specific values come from deploy/.env; the defaults keep existing
# installations working unchanged.
env_value() {
  local key="$1" default="$2" value=""
  if [[ -f "$ENV_FILE" ]]; then
    value="$(sed -n "s/^[[:space:]]*${key}[[:space:]]*=[[:space:]]*//p" "$ENV_FILE" | tail -n 1 \
      | sed -e 's/[[:space:]]*$//' -e 's/^["'"'"']//' -e 's/["'"'"']$//')"
  fi
  printf '%s' "${value:-$default}"
}

API_BIND_ADDRESS="$(env_value API_BIND_ADDRESS 10.254.100.252)"
API_PORT="$(env_value API_PORT 8088)"
COMPOSE_PROJECT_NAME_VALUE="$(env_value COMPOSE_PROJECT_NAME deploy)"
API_URL="http://${API_BIND_ADDRESS}:${API_PORT}/health/ready"
DB_CONTAINER="${COMPOSE_PROJECT_NAME_VALUE}-db-1"
API_CONTAINER="${COMPOSE_PROJECT_NAME_VALUE}-api-1"

mkdir -p "$STATE_ROOT" "$API_STATE_ROOT" "$RELEASE_ROOT" "$BACKUP_ROOT" /run/lock
exec 9>"$LOCK_FILE"
flock -n 9 || exit 0

write_status() {
  local status="$1" message="$2"
  STATUS="$status" MESSAGE="$message" python3 - "$API_STATE_ROOT/status.json" <<'PY'
import json, os, sys, datetime
path=sys.argv[1]
payload={"status":os.environ["STATUS"],"message":os.environ["MESSAGE"],
         "updatedAtUtc":datetime.datetime.now(datetime.timezone.utc).isoformat()}
tmp=path+".tmp"
with open(tmp,"w",encoding="utf-8") as f: json.dump(payload,f)
os.chmod(tmp,0o644)
os.replace(tmp,path)
PY
}

REQUEST_REASON="weekly"
if [[ -f "$API_STATE_ROOT/request" ]]; then
  REQUEST_REASON="manual"
  rm -f "$API_STATE_ROOT/request"
fi

if [[ ! -f "$ENV_FILE" ]]; then
  write_status "error" "Deployment environment file is missing: $ENV_FILE"
  exit 1
fi

write_status "checking" "Checking the latest stable GitHub Release ($REQUEST_REASON)..."
if ! release_json="$(curl -fsSL --retry 3 --retry-delay 2 -H 'Accept: application/vnd.github+json' -H 'User-Agent: CSL-VPN-Server-Updater' "https://api.github.com/repos/$REPOSITORY/releases/latest")"; then
  write_status "error" "Could not retrieve the latest GitHub Release; no server changes were made."
  exit 1
fi
tag="$(python3 -c 'import json,sys; print(json.load(sys.stdin).get("tag_name",""))' <<<"$release_json")"
if [[ ! "$tag" =~ ^v?[0-9][A-Za-z0-9._-]{0,63}$ ]]; then
  write_status "error" "GitHub did not return a valid stable release tag."
  exit 1
fi

current_tag=""
[[ -f "$STATE_ROOT/current-tag" ]] && current_tag="$(cat "$STATE_ROOT/current-tag")"
current_source=""
[[ -f "$STATE_ROOT/current-source" ]] && current_source="$(cat "$STATE_ROOT/current-source")"
if [[ "$tag" == "$current_tag" ]]; then
  write_status "current" "Server is already running release $tag."
  exit 0
fi
if [[ "$tag" =~ ^v?([0-9]+)\.([0-9]+)\.([0-9]+)(\.([0-9]+))?$ \
   && "$current_tag" =~ ^v?([0-9]+)\.([0-9]+)\.([0-9]+)(\.([0-9]+))?$ ]]; then
  latest_version="$(python3 -c 'import re,sys; m=re.match(r"^v?(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?$",sys.argv[1]); print(".".join(str(int(x or 0)) for x in m.groups()))' "$tag")"
  installed_version="$(python3 -c 'import re,sys; m=re.match(r"^v?(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?$",sys.argv[1]); print(".".join(str(int(x or 0)) for x in m.groups()))' "$current_tag")"
  if dpkg --compare-versions "$latest_version" le "$installed_version"; then
    write_status "current" "GitHub latest ($tag) is not newer than the installed release ($current_tag); refusing downgrade."
    exit 0
  fi
fi

version="${tag#v}"
image_tag="deploy-api:$version"
source_dir="$RELEASE_ROOT/$tag"
archive="$RELEASE_ROOT/$tag.tar.gz"
if [[ ! -f "$source_dir/src/CSL.Vpn.ControlPlane/Dockerfile" ]]; then
  rm -rf "$source_dir"
  write_status "downloading" "Downloading server source for $tag..."
  curl -fsSL --retry 3 --retry-delay 2 "https://api.github.com/repos/$REPOSITORY/tarball/$tag" -o "$archive"
  mkdir -p "$source_dir"
  tar -xzf "$archive" --strip-components=1 -C "$source_dir"
  rm -f "$archive"
fi

COMPOSE_FILE="$source_dir/deploy/compose.yaml"
for required in \
  "$COMPOSE_FILE" \
  "$source_dir/deploy/update-server.sh" \
  "$source_dir/deploy/csl-vpn-server-update.service" \
  "$source_dir/deploy/csl-vpn-server-update.timer" \
  "$source_dir/deploy/csl-vpn-server-update.path"; do
  if [[ ! -f "$required" ]]; then
    write_status "error" "Release $tag is missing required updater file: $required"
    exit 1
  fi
done

cat >"$OVERRIDE_FILE" <<YAML
services:
  api:
    image: "$image_tag"
    build:
      context: "$source_dir"
      dockerfile: src/CSL.Vpn.ControlPlane/Dockerfile
YAML

dc() {
  docker compose --env-file "$ENV_FILE" -f "$COMPOSE_FILE" -f "$OVERRIDE_FILE" "$@"
}

rollback_api_only() {
  local reason="$1"
  write_status "rollback" "$reason; restoring the previous API image. PostgreSQL is left untouched."
  if [[ -z "$old_image" ]]; then
    write_status "error" "Cannot roll back API: previous image reference is empty. Database was not modified."
    exit 1
  fi

  dc stop api || true
  cat >"$OVERRIDE_FILE" <<YAML
services:
  api:
    image: "$old_image"
YAML

  if ! dc up -d --no-deps --no-build api; then
    write_status "error" "Previous API image could not be restarted. PostgreSQL backup remains at $backup; database was not modified."
    exit 1
  fi

  local ready=0
  for _ in $(seq 1 45); do
    if curl -fsS "$API_URL" >/dev/null; then ready=1; break; fi
    sleep 2
  done
  if [[ "$ready" -ne 1 ]]; then
    write_status "error" "Previous API image was restarted but did not pass readiness. PostgreSQL backup remains at $backup; database was not modified."
    exit 1
  fi
}
dc config -q

write_status "backing_up" "Creating a PostgreSQL backup before deploying $tag..."
timestamp="$(date -u +%Y%m%dT%H%M%SZ)"
backup="$BACKUP_ROOT/pre-update-$timestamp.dump"
docker exec "$DB_CONTAINER" sh -lc 'pg_dump -Fc -U "$POSTGRES_USER" -d "$POSTGRES_DB"' >"$backup"
chmod 600 "$backup"
if [[ ! -s "$backup" ]]; then
  write_status "error" "Database backup is empty; update was cancelled."
  exit 1
fi

old_image="$(docker inspect "$API_CONTAINER" --format '{{.Config.Image}}')"
write_status "updating" "Building $tag and restarting only the API container..."
if ! dc build api || ! dc up -d --no-deps --force-recreate --no-build api; then
  rollback_api_only "Deployment command failed"
  write_status "error" "Update failed. Previous API image is healthy; PostgreSQL was not modified. Backup: $backup"
  exit 1
fi

ready=0
for _ in $(seq 1 45); do
  if curl -fsS "$API_URL" >/dev/null; then ready=1; break; fi
  sleep 2
done
if [[ "$ready" -ne 1 ]]; then
  rollback_api_only "The new API did not become ready"
  write_status "error" "Health check failed. Previous API image is healthy; PostgreSQL was not modified. Backup: $backup"
  exit 1
fi

# Refresh the host updater and its systemd schedule from the same verified
# release after the API has passed readiness.
install -o root -g root -m 0750 "$source_dir/deploy/update-server.sh" "$DEPLOY_ROOT/deploy/update-server.sh"
install -o root -g root -m 0644 "$source_dir/deploy/csl-vpn-server-update.service" /etc/systemd/system/csl-vpn-server-update.service
install -o root -g root -m 0644 "$source_dir/deploy/csl-vpn-server-update.timer" /etc/systemd/system/csl-vpn-server-update.timer
install -o root -g root -m 0644 "$source_dir/deploy/csl-vpn-server-update.path" /etc/systemd/system/csl-vpn-server-update.path
systemctl daemon-reload
systemctl enable --now csl-vpn-server-update.timer csl-vpn-server-update.path

printf '%s\n' "$tag" >"$STATE_ROOT/current-tag"
printf '%s\n' "$image_tag" >"$STATE_ROOT/current-image"
printf '%s\n' "$source_dir" >"$STATE_ROOT/current-source"
chmod 644 "$STATE_ROOT/current-tag" "$STATE_ROOT/current-image" "$STATE_ROOT/current-source"
write_status "success" "Server updated successfully to $tag. Database backup: $backup"
