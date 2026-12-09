#!/usr/bin/env bash
# Starts or stops the throwaway server the manuals' screenshots come from: docker/docker-compose.yml with SQL Server,
# development sign-in and an organization called "sample". Its settings live in .manuals-server/.env (git-ignored).
#
#   eng/manuals/server.sh up     build the image from this checkout and start the server on http://localhost:5000
#   eng/manuals/server.sh down   stop it and delete its volumes (the sample data goes with them)
#
# You accept the licenses yourself: set ACCEPT_EULA=Y in .manuals-server/.env after reading the SQL Server terms, and
# point XRMD_SDK_HOST_DIR at a folder where you installed the Microsoft SDK (see docs/manuals/administrator/microsoft-sdk.md).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
STATE="${MANUALS_SERVER_DIR:-$ROOT/.manuals-server}"
ENV_FILE="$STATE/.env"
compose() { docker compose -p manuals --env-file "$ENV_FILE" -f "$ROOT/docker/docker-compose.yml" "$@"; }

case "${1:-}" in
  up)
    mkdir -p "$STATE"
    if [[ ! -f "$ENV_FILE" ]]; then
      cat > "$ENV_FILE" <<ENV
# Read the SQL Server license terms, then set ACCEPT_EULA=Y.
ACCEPT_EULA=
SA_PASSWORD=Manuals-$(openssl rand -hex 12)
AUTH_MODE=Development
AUTH_DEV_SIGNING_KEY=$(openssl rand -hex 32)
SEED_ADMIN_OBJECT_ID=00000000-0000-0000-0000-000000000001
SEED_ORG_NAME=sample
# Folder where you installed the Microsoft SDK.
XRMD_SDK_HOST_DIR=
ENV
      echo "Wrote $ENV_FILE: set ACCEPT_EULA and XRMD_SDK_HOST_DIR, then run this command again." >&2
      exit 1
    fi
    compose up -d --build --wait
    echo "Server ready on http://localhost:5000"
    ;;
  down)
    compose down -v
    ;;
  *)
    echo "usage: $0 up|down" >&2
    exit 2
    ;;
esac
