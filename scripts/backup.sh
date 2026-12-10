#!/usr/bin/env bash
# Backs up the database (pg_dump custom format) and the stored files (originals, Excel) into backups/<timestamp>/.
# Usage: scripts/backup.sh            (uses the docker compose stack)
set -euo pipefail
stamp=$(date -u +%Y%m%dT%H%M%SZ)
out="backups/$stamp"
mkdir -p "$out"
docker compose exec -T db pg_dump -U platform -d platform --format=custom --no-owner > "$out/platform.dump"
docker compose exec -T app tar -C /data -cf - files > "$out/files.tar"
sha256sum "$out"/* > "$out/SHA256SUMS"
echo "Backup written to $out"
