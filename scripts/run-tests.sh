#!/usr/bin/env bash
# Run the full BrokerDesk test suite inside Docker (no host .NET required).
set -euo pipefail
cd "$(dirname "$0")/.."

if ! docker compose ps >/dev/null 2>&1; then
  echo "Starting dev stack…" >&2
  docker compose up -d >/dev/null
fi

echo "Running BrokerDesk tests in container (unit + integration + e2e)…"
docker compose exec -T web dotnet test BrokerDesk.slnx --nologo "$@"
