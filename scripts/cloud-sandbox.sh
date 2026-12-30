#!/usr/bin/env bash
# Run after scripts/verify.sh. Only an isolated temporary DB is supported.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $# == 0 || ( $# == 1 && "$1" == --smoke ) ]] || exit 2
[[ -f muse-space/src/MuseSpace.Api/bin/Release/net10.0/MuseSpace.Api.dll && -d muse-space-web/node_modules ]] || {
  echo "Run bash scripts/verify.sh first" >&2
  exit 2
}
umask 077
# Only operate on the local Linux daemon, even if a remote context is configured.
unset DOCKER_CONTEXT DOCKER_TLS DOCKER_TLS_VERIFY DOCKER_CERT_PATH
export DOCKER_HOST=unix:///var/run/docker.sock
[[ -S /var/run/docker.sock ]] || { echo "Local Docker socket required" >&2; exit 1; }
python3 -I -B - <<'PY'
import socket
for port in (5142, 5173):
    # Match Linux server socket semantics. TIME_WAIT connections from an earlier
    # run are harmless, but a live listener must still block startup.
    try:
        with socket.create_server(("127.0.0.1", port), backlog=1):
            pass
    except OSError as error:
        raise SystemExit(f"Cannot listen on sandbox port {port}: {error}") from None
PY
temp=$(mktemp -d)
db=
web=
api=
cleanup() {
  if [[ -n "$web" ]]; then kill "$web" 2>/dev/null || true; fi
  if [[ -n "$api" ]]; then kill "$api" 2>/dev/null || true; fi
  wait || true
  if [[ -n "$db" ]]; then docker stop -t 5 "$db" >/dev/null || true; fi
  rm -rf -- "$temp"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
# MuseSpace resolves data and prompts five levels above the API assembly.
# Reproduce that layout outside the checkout so a test never uses existing files.
output=src/MuseSpace.Api/bin/Release/net10.0
mkdir -p "$temp/$output"
cp -R "muse-space/$output/." "$temp/$output/"
cp -R muse-space/prompts "$temp/prompts"
export NO_PROXY=localhost,127.0.0.1
export no_proxy="$NO_PROXY"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export POSTGRES_PASSWORD
POSTGRES_PASSWORD=$(openssl rand -hex 24)
db=$(docker run -d --rm -e POSTGRES_PASSWORD -e POSTGRES_DB=muse_sandbox \
  -p 127.0.0.1::5432 pgvector/pgvector:pg17)
port=$(docker port "$db" 5432/tcp | sed -n 's/^127\.0\.0\.1://p')
[[ "$port" =~ ^[0-9]+$ ]]
export MUSESPACE_CONN="Host=127.0.0.1;Port=$port;Database=muse_sandbox;Username=postgres;Password=$POSTGRES_PASSWORD"
export ConnectionStrings__DefaultConnection="$MUSESPACE_CONN"
unset POSTGRES_PASSWORD
export Auth__JwtSecret
Auth__JwtSecret=$(openssl rand -hex 32)
export Data__BasePath="$temp/data"
export ASPNETCORE_ENVIRONMENT=Production DOTNET_ENVIRONMENT=Production
export ASPNETCORE_URLS=http://127.0.0.1:5142
unset ASPNETCORE_HTTPS_PORT ASPNETCORE_HTTPS_PORTS

for _ in {1..45}; do
  if docker exec "$db" pg_isready -q -h 127.0.0.1 -U postgres -d muse_sandbox; then break; fi
  sleep 1
done
docker exec "$db" pg_isready -h 127.0.0.1 -U postgres -d muse_sandbox
dotnet tool install dotnet-ef --version 9.0.4 --tool-path "$temp/ef" \
  --source https://api.nuget.org/v3/index.json
DOTNET_ROLL_FORWARD=Major "$temp/ef/dotnet-ef" database update --configuration Release --no-build \
  --project muse-space/src/MuseSpace.Infrastructure --startup-project muse-space/src/MuseSpace.Api

(
  cd "$temp/$output"
  exec dotnet MuseSpace.Api.dll
) >"$temp/api.log" 2>&1 &
api=$!
test_connection="$MUSESPACE_CONN"
unset ConnectionStrings__DefaultConnection MUSESPACE_CONN Auth__JwtSecret
(
  cd muse-space-web
  exec node --input-type=module -e '
    import {createServer} from "vite"
    const target = "http://127.0.0.1:5142"
    const server = await createServer({server: {
      host: "127.0.0.1", port: 5173, strictPort: true, open: false,
      proxy: {"/api": {target}, "/hubs": {target, ws: true}}
    }})
    await server.listen()
    server.printUrls()
  '
) >"$temp/web.log" 2>&1 &
web=$!
ready=false
for _ in {1..60}; do
  if ! kill -0 "$api" 2>/dev/null || ! kill -0 "$web" 2>/dev/null; then break; fi
  if curl -fs --max-time 3 http://127.0.0.1:5173/api/projects -o /dev/null; then
    ready=true
    break
  fi
  sleep 1
done
if [[ "$ready" != true ]] || ! kill -0 "$api" || ! kill -0 "$web"; then
  echo "Sandbox startup failed" >&2
  grep -Ei 'error|exception|fail|fatal|EADDRINUSE' "$temp/"*.log | grep -Eiv 'password|token|secret|connectionstring' | tail -15 >&2 || true
  exit 1
fi
echo "MuseSpace sandbox ready at http://127.0.0.1:5173/projects"
if [[ "${1:-}" == --smoke ]]; then
  python3 -I -B - <<'PY'
import json
from urllib.request import Request, urlopen

base = "http://127.0.0.1:5173"
def request(path, method="GET", body=None):
    data = None if body is None else json.dumps(body).encode()
    req = Request(base + path, method=method, data=data, headers={"Content-Type": "application/json"})
    with urlopen(req, timeout=15) as reply:
        payload = json.load(reply)
    assert payload["success"]
    return payload["data"]

with urlopen(base + "/projects", timeout=10) as page:
    assert b'id="app"' in page.read()
assert request("/api/projects") == [], "Expected an empty sandbox"
project = request("/api/projects", "POST", {"name": "墨色试稿"})
path = "/api/projects/" + project["id"] + "/chapters"
chapter = request(path, "POST", {"number": 1, "title": "初雪"})
detail = path + "/" + chapter["id"]
draft = "暮色中，第一片雪落在他的信纸上。"
request(detail, "PUT", {"draftText": draft})
assert request(detail)["draftText"] == draft
print("Sandbox passed: Vite page, API proxy, create project and chapter, save and reload draft.")
PY
  if [[ "${MUSESPACE_TEST_DRAFT_OUTPUTS:-0}" == 1 ]]; then
    export MUSESPACE_TEST_DB="$test_connection" MUSESPACE_TEST_FIXTURE="$temp/fixture.json"
    dotnet test muse-space/tests/MuseSpace.UnitTests/MuseSpace.UnitTests.csproj --configuration Release \
      --no-restore --filter FullyQualifiedName~DraftOutputPostgresTests
    unset MUSESPACE_TEST_DB MUSESPACE_TEST_FIXTURE
    if [[ "${MUSESPACE_TEST_BROWSER:-0}" == 1 ]]; then
      node scripts/verify-chapter-page.cjs "$temp/fixture.json"
    fi
  fi
  # The cleanup worker initializes the storage ID asynchronously.
  for _ in {1..10}; do
    [[ -s "$temp/data/files/.storage-id" ]] && break
    sleep 1
  done
  test -s "$temp/data/files/.storage-id" || { echo "Missing isolated storage marker" >&2; exit 1; }
  if [[ "${MUSESPACE_TEST_NATIVE_RETRY:-0}" == 1 ]]; then
    python3 -I -B scripts/test-native-synthetic-retry.py "$db"
  fi
else
  echo "Press Ctrl+C to stop and discard the temporary database."
  wait -n "$api" "$web"
fi
