#!/usr/bin/env bash
# Restores a backup made by backup.sh into the running compose stack. DESTROYS the current data: asks first.
# Usage: scripts/restore.sh backups/<timestamp>
set -euo pipefail
dir=${1:?usage: scripts/restore.sh backups/<timestamp>}
(cd "$dir" && sha256sum -c SHA256SUMS)
read -r -p "This replaces the current database and files with $dir. Type RESTORE to continue: " answer
[ "$answer" = "RESTORE" ] || { echo "Cancelled."; exit 1; }
docker compose stop app
docker compose exec -T db psql -U platform -d postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS platform WITH (FORCE);" -c "CREATE DATABASE platform OWNER platform;"
docker compose exec -T db pg_restore -U platform -d platform --no-owner --exit-on-error < "$dir/platform.dump"
docker compose run --rm --no-deps -T --entrypoint sh app -c "rm -rf /data/files && tar -C /data -xf -" < "$dir/files.tar"
docker compose start app
echo "Restored from $dir"
