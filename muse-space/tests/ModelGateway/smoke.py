"""Run only in an empty dedicated gateway_infra_test PostgreSQL instance."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.request import ProxyHandler, Request, build_opener

ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "src/MuseSpace.ModelGateway"
HOST = "127.0.0.1"
PG_PORT = int(os.environ["PGPORT"])
PG_USER = os.environ["PGUSER"]
PG_DB = "gateway_infra_test"
APP_PW = secrets.token_hex(24)
DLL = APP / "bin/Release/net10.0/MuseSpace.ModelGateway.dll"
SHA = hashlib.sha256(b"frozen synthetic input").hexdigest()
TOKENS = {role: secrets.token_hex(32) for role in ("windows", "linux", "pm")}
SLOTS = [f"00000000-0000-0000-0000-{i:012d}" for i in range(1, 6)]
B1, B2 = "10000000-0000-0000-0000-000000000001", "10000000-0000-0000-0000-000000000002"
opener = build_opener(ProxyHandler({}))


def psql(*args):
    return subprocess.check_output(
        ["psql", "-h", HOST, "-p", str(PG_PORT), "-U", PG_USER, "-d", PG_DB,
         "-XAt", "-v", "ON_ERROR_STOP=1", *args],
        text=True, timeout=15,
    ).strip()


def sql(query):
    return psql("-c", query)


with socket.create_server((HOST, 0)) as listener:
    PORT = listener.getsockname()[1]


def request(route, actor=None, key=None, value=None):
    headers = {"Content-Type": "application/json"}
    if actor:
        headers["Authorization"] = "Bearer " + TOKENS[actor]
    if key:
        headers["Idempotency-Key"] = key
    req = Request(f"http://{HOST}:{PORT}{route}",
                  data=None if value is None else json.dumps(value).encode(),
                  headers=headers)
    try:
        with opener.open(req, timeout=5) as reply:
            return reply.status, json.load(reply)
    except HTTPError as error:
        return error.code, None


def submit(actor, key, slot, digest=SHA):
    return request("/v1/requests", actor, key, {"slotId": slot, "frozenSha": digest})


@contextmanager
def service(dispatch):
    env = {**os.environ, "GATEWAY_LOOPBACK_PORT": str(PORT),
           "GATEWAY_TEST_DB": f"Host={HOST};Port={PG_PORT};Database={PG_DB};Username=gateway_app;Password={APP_PW}",
           "GATEWAY_DISPATCH_FAKE": str(int(dispatch))}
    for role, token in TOKENS.items():
        env[f"GATEWAY_{role.upper()}_TOKEN"] = token
    app = subprocess.Popen(["dotnet", str(DLL)], env=env)
    try:
        for _ in range(60):
            if app.poll() is not None:
                raise RuntimeError("The gateway exited during startup.")
            try:
                assert request("/health") == (200, {"mode": "fake-only"})
                break
            except (URLError, TimeoutError):
                time.sleep(.1)
        else:
            raise RuntimeError("The gateway failed to become ready.")
        yield
    finally:
        if app.poll() is None:
            app.terminate()
            try:
                app.wait(timeout=8)
            except subprocess.TimeoutExpired:
                app.kill()
                app.wait(timeout=5)


def race(left, right):
    barrier = threading.Barrier(2, timeout=5)

    def fire(arg):
        barrier.wait()
        return submit(*arg)

    with ThreadPoolExecutor(max_workers=2) as pool:
        return list(pool.map(fire, [left, right]))


def summary():
    code, result = request("/v1/pm/summary", "pm")
    assert code == 200
    return result


# A nonempty or misdirected database must not be modified by the smoke script.
assert sql("SELECT current_database() || ':' || (to_regnamespace('gateway') IS NULL)::text") == f"{PG_DB}:true"
psql("-f", str(APP / "Migrations/001-gateway.sql"))
# A distinct credential can execute the reviewed state machine, not edit budget,
# approve new slots, seed, change schema or impersonate the database owner.
subprocess.run(["psql", "-h", HOST, "-p", str(PG_PORT), "-U", PG_USER, "-d", PG_DB,
               "-Xq", "-v", "ON_ERROR_STOP=1", "-f", "-"], input=f"""
CREATE ROLE gateway_app LOGIN PASSWORD '{APP_PW}';
GRANT USAGE ON SCHEMA gateway TO gateway_app;
GRANT SELECT ON gateway.budget,gateway.request,gateway.slot_access,gateway.audit TO gateway_app;
GRANT EXECUTE ON FUNCTION gateway.submit(text,text,uuid,text),gateway.claim(),gateway.begin_send(uuid,bigint),
 gateway.settle(uuid,bigint,text),gateway.expire_intents() TO gateway_app;
""", text=True, check=True, timeout=15)
assert sql("SELECT has_table_privilege('gateway_app','gateway.budget','UPDATE')") == "f"
assert sql("SELECT has_table_privilege('gateway_app','gateway.slot','INSERT')") == "f"
assert sql("SELECT has_schema_privilege('gateway_app','gateway','CREATE')") == "f"
sql(f"""
INSERT INTO gateway.budget(approved,enabled) VALUES (3,true);
INSERT INTO gateway.batch(id,approved) VALUES ('{B1}',2),('{B2}',2);
INSERT INTO gateway.slot VALUES {','.join(f"('{s}','{B1 if i < 3 else B2}','{SHA}')" for i, s in enumerate(SLOTS))};
INSERT INTO gateway.slot_access SELECT id,'windows' FROM gateway.slot;
INSERT INTO gateway.slot_access VALUES ('{SLOTS[0]}','linux');
""")

with service(dispatch=False):
    assert submit(None, "unauth", SLOTS[0])[0] == 401
    assert submit("pm", "unauth", SLOTS[0])[0] == 403
    assert request("/v1/pm/summary", "windows")[0] == 403
    assert submit("linux", "other", SLOTS[1])[0] == 404
    assert submit("windows", "drift", SLOTS[0], "0" * 64)[0] == 409
    pair = race(("windows", "w", SLOTS[0]), ("linux", "l", SLOTS[0]))
    assert sorted(code for code, _ in pair) == [200, 202], pair
    shared = pair[0][1]["requestId"]
    assert pair[1][1]["requestId"] == shared
    assert submit("windows", "w", SLOTS[0])[0] == 200
    assert submit("windows", "w", SLOTS[1])[0] == 409
    assert summary()["budget"]["reserved"] == 1

    # Batch caps B1 at 2 while root still has two slots, then root caps the
    # competing requests in B2 while that batch individually has capacity.
    for a, b in ((1, 2), (3, 4)):
        pair = race(("windows", f"a{a}", SLOTS[a]), ("windows", f"b{b}", SLOTS[b]))
        assert sorted(code for code, _ in pair) == [202, 429], pair
        other = next(data["requestId"] for code, data in pair if code == 202)
        assert request(f"/v1/requests/{other}", "linux")[0] == 404
    assert summary()["budget"]["reserved"] == 3
    assert sql("SELECT count(*) FROM gateway.request") == "3"
    assert sql("SELECT count(*) FROM gateway.audit WHERE event='reserved'") == "3"

    # Crash after intent, without relying on clock sleeps.
    first, old = sql("SELECT * FROM gateway.claim()").split("|")
    sql(f"UPDATE gateway.request SET lease_until=clock_timestamp()-interval '1 second' WHERE id='{first}'")
    same, fresh = sql("SELECT * FROM gateway.claim()").split("|")
    assert same == first and int(fresh) > int(old)
    assert sql(f"SELECT gateway.begin_send('{first}',{old}) IS NULL") == "t"
    assert sql(f"SELECT gateway.begin_send('{first}',NULL) IS NULL") == "t"
    sql("UPDATE gateway.budget SET enabled=false")
    assert sql(f"SELECT gateway.begin_send('{first}',{fresh}) IS NULL") == "t"
    sql("UPDATE gateway.budget SET enabled=true")
    number = int(sql(f"SELECT gateway.begin_send('{first}',{fresh})"))
    assert number == 1
    assert sql(f"SELECT gateway.begin_send('{first}',{fresh}) IS NULL") == "t"
    sql(f"UPDATE gateway.request SET intent_at=clock_timestamp()-interval '1 minute' WHERE id='{first}'")

with service(dispatch=True):
    for _ in range(60):
        view = summary()
        if view["budget"]["reserved"] == 0 and view["fakeInvocationsThisProcess"] == 2:
            break
        time.sleep(.1)
    assert view["budget"]["consumed"] == 3 and view["budget"]["pendingReconciliation"] == 1
    assert view["fakeInvocationsThisProcess"] == 2
    assert request(f"/v1/requests/{first}", "pm")[1]["state"] == "unknown"
    assert sql(f"SELECT gateway.settle('{first}',{number + 1},'ok')") == "f"
    assert sql(f"SELECT gateway.settle('{first}',{number},'ok')") == "t"
    assert sql(f"SELECT gateway.settle('{first}',{number},'ok')") == "t"
    final = summary()
    assert final["budget"]["pendingReconciliation"] == 0
    assert final["budget"]["lastIssuedNumber"] == 3 and final["budget"]["available"] == 0
    assert final["fakeInvocationsThisProcess"] == 2
    assert sql("SELECT count(*) FROM gateway.audit WHERE event='intent'") == "3"
    assert sql("SELECT count(*) FROM gateway.audit WHERE event='ok'") == "3"
    assert request("/v1/pm/audit?after=0", "pm")[0] == 200
    assert request("/v1/pm/audit?after=0", "linux")[0] == 403

with service(dispatch=True):
    time.sleep(.5)
    assert summary()["fakeInvocationsThisProcess"] == 0
# Buy no real requests: increase only this fresh synthetic fixture's budget,
# queue one fake request, then make the temporary database unavailable.
def maintenance(query):
    subprocess.run(["psql", "-h", HOST, "-p", str(PG_PORT), "-U", PG_USER, "-d", "postgres",
                    "-XqAt", "-v", "ON_ERROR_STOP=1", "-c", query],
                   stdout=subprocess.DEVNULL, text=True, check=True, timeout=15)

with service(dispatch=False):
    sql("UPDATE gateway.budget SET approved=4")
    available_slot = sql(f"SELECT s.id FROM gateway.slot s LEFT JOIN gateway.request q ON q.slot_id=s.id "
                         f"WHERE s.batch_id='{B2}' AND q.id IS NULL")
    code, body = submit("windows", "db-outage", available_slot)
    assert code == 202
    queued = body["requestId"]

maintenance(f"ALTER DATABASE {PG_DB} ALLOW_CONNECTIONS false")
try:
    maintenance(f"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname='{PG_DB}'")
    with service(dispatch=True):
        assert request("/v1/pm/summary", "pm")[0] == 503
        time.sleep(.4)
        assert request("/v1/pm/fake-count", "pm") == (200, {"fakeInvocationsThisProcess": 0})
        maintenance(f"ALTER DATABASE {PG_DB} ALLOW_CONNECTIONS true")
        for _ in range(60):
            code, details = request(f"/v1/requests/{queued}", "pm")
            if code == 200 and details["state"] == "ok":
                break
            time.sleep(.1)
        else:
            raise AssertionError("A previously unsent request did not recover.")
        assert request("/v1/pm/fake-count", "pm") == (200, {"fakeInvocationsThisProcess": 1})
finally:
    maintenance(f"ALTER DATABASE {PG_DB} ALLOW_CONNECTIONS true")

print("Gateway smoke passed: cross-client dedupe, batch/global races, stale lease, pause, crash-after-intent, late ack, restart, DB unavailable fail-closed, PM read scope.")
