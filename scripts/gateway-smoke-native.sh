#!/usr/bin/env bash
# Workspace-local PostgreSQL 17 only; creates and stops a fresh loopback cluster.
set -euo pipefail
cd "$(dirname "$0")/.."
: "${PG17_BIN:?Set an absolute path to existing PostgreSQL 17 binaries}"
: "${PG17_SHARE:?Set an absolute path to the PostgreSQL 17 share directory}"
[[ "$PG17_BIN" = /* && "$PG17_SHARE" = /* ]]
"${PG17_BIN}/postgres" --version | grep -E 'PostgreSQL\) 17\.'
for variable in PGHOST PGHOSTADDR PGSERVICE PGSERVICEFILE PGOPTIONS PGDATABASE PGSSLROOTCERT PGPASSFILE; do
  unset "$variable"
done
export PATH="$PG17_BIN:$PATH"
export PGUSER=postgres
umask 077
temp=$(mktemp -d)
export GATEWAY_DISPOSABLE_CLUSTER="$temp/db"
PGPORT=$(python3 -Ic 'import socket; s=socket.create_server(("127.0.0.1",0)); print(s.getsockname()[1])')
PGPASSWORD=$(openssl rand -hex 24)
export PGPORT PGPASSWORD
cleanup() {
  if [[ -s "$temp/db/postmaster.pid" ]]; then
    if ! "$PG17_BIN/pg_ctl" -D "$temp/db" -m fast -w stop >/dev/null 2>&1; then
      echo "Could not stop the disposable PostgreSQL; preserving directory." >&2
      return 1
    fi
  fi
  rm -rf -- "$temp"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
printf '%s\n' "$PGPASSWORD" >"$temp/password"
"$PG17_BIN/initdb" -D "$temp/db" -L "$PG17_SHARE" -U "$PGUSER" --locale=C --encoding=UTF8 --auth=scram-sha-256 --pwfile="$temp/password" >"$temp/init.log"
rm -- "$temp/password"
"$PG17_BIN/pg_ctl" -D "$temp/db" -l "$temp/pg.log" \
  -o "-p $PGPORT -c listen_addresses=127.0.0.1 -c unix_socket_directories='' -c dynamic_shared_memory_type=mmap" -w start
"$PG17_BIN/createdb" -h 127.0.0.1 gateway_infra_test
smoke=muse-space/tests/ModelGateway/smoke.py
if optimized=$(python3 -OB "$smoke" --check-empty 2>&1) ||
   ! grep -Fq 'Gateway smoke requires Python assertions' <<<"$optimized"; then
  echo "The test runner accepted disabled assertions." >&2
  exit 1
fi
python3 -B "$smoke" --check-empty
psql -h 127.0.0.1 -d gateway_infra_test -Xq -v ON_ERROR_STOP=1 -c 'CREATE TABLE public.fixture_preflight_marker(id integer)'
if message=$(python3 -B "$smoke" --check-empty 2>&1) ||
   ! grep -Fq 'fixture must use a dedicated empty database' <<<"$message"; then
  echo "The dedicated database guard did not reject a nonempty fixture." >&2
  exit 1
fi
psql -h 127.0.0.1 -d gateway_infra_test -Xq -v ON_ERROR_STOP=1 -c 'DROP TABLE public.fixture_preflight_marker'
python3 -B "$smoke" "$@"
