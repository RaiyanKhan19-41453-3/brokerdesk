#!/usr/bin/env bash
# Reset the development environment: stop containers and delete volumes,
# so the next `docker compose up` re-migrates and re-seeds demo data.
set -euo pipefail
cd "$(dirname "$0")/.."

echo "Stopping dev stack and deleting its volumes (database, documents, keys)…"
docker compose down -v
echo "Done. Start again with: docker compose up --build -d"
