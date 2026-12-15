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
import sys
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.request import ProxyHandler, Request, build_opener

if not __debug__:
    raise SystemExit("Gateway smoke requires Python assertions; do not use -O or PYTHONOPTIMIZE.")

ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "src/MuseSpace.ModelGateway"
HOST = "127.0.0.1"
PG_PORT = int(os.environ["PGPORT"])
PG_USER = os.environ["PGUSER"]
PG_DB = "gateway_infra_test"
APP_PW = secrets.token_hex(24)
OPERATOR_PW = {name: secrets.token_hex(24) for name in ("gateway_submitter", "gateway_reviewer")}
DLL = APP / "bin/Release/net10.0/MuseSpace.ModelGateway.dll"
CONTENT = b"frozen synthetic input"
SHA = hashlib.sha256(CONTENT).hexdigest()
TOKENS = {role: secrets.token_hex(32) for role in ("windows", "linux", "pm")}
SLOTS = [f"00000000-0000-0000-0000-{i:012d}" for i in range(1, 6)]
B1, B2 = "10000000-0000-0000-0000-000000000001", "10000000-0000-0000-0000-000000000002"
opener = build_opener(ProxyHandler({}))


def psql(*args, user=PG_USER, database=None):
    env = os.environ if user == PG_USER else {**os.environ, "PGPASSWORD": OPERATOR_PW[user]}
    return subprocess.check_output(
        ["psql", "-h", HOST, "-p", str(PG_PORT), "-U", user, "-d", database or PG_DB,
         "-XqAt", "-v", "ON_ERROR_STOP=1", *args],
        env=env, text=True, timeout=15,
    ).strip()


def sql(query, user=PG_USER):
    return psql("-c", query, user=user)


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
def service(dispatch, database=None):
    allowed = ("PATH", "HOME", "DOTNET_ROOT", "DOTNET_CLI_HOME", "DOTNET_NOLOGO",
               "DOTNET_CLI_TELEMETRY_OPTOUT", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR")
    env = {name: os.environ[name] for name in allowed if name in os.environ}
    env.update({"GATEWAY_LOOPBACK_PORT": str(PORT),
           "GATEWAY_TEST_DB": f"Host={HOST};Port={PG_PORT};Database={database or PG_DB};Username=gateway_app;Password={APP_PW}",
           "GATEWAY_DISPATCH_FAKE": str(int(dispatch))})
    for role, token in TOKENS.items():
        env[f"GATEWAY_{role.upper()}_TOKEN"] = token
    app = subprocess.Popen(["dotnet", str(DLL)], env=env)
    try:
        if sys.platform.startswith("linux"):
            child_env_keys = {entry.split(b"=", 1)[0] for entry in Path(f"/proc/{app.pid}/environ").read_bytes().split(b"\0")}
            assert not child_env_keys.intersection({b"PGPASSWORD", b"PGPASSFILE", b"PGUSER"}), "fixture administrator credential inherited"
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
EMPTY_DATABASE = """
SELECT current_database() = 'gateway_infra_test'
   AND EXISTS (SELECT 1 FROM pg_database WHERE datname=current_database() AND datdba=(session_user::regrole)::oid)
   AND NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname NOT IN ('pg_catalog','pg_toast','public','information_schema'))
   AND NOT EXISTS (SELECT 1 FROM pg_depend WHERE refclassid='pg_namespace'::regclass AND refobjid='public'::regnamespace)
   AND NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname<>'plpgsql')
"""
if sql(EMPTY_DATABASE) != "t":
    raise SystemExit("fixture must use a dedicated empty database")
if "--check-empty" in sys.argv:
    print("Dedicated empty database confirmed.")
    raise SystemExit(0)
if "--r4-restore" in sys.argv:
    directory = os.environ.get("GATEWAY_DISPOSABLE_CLUSTER")
    if not directory or Path(sql("SHOW data_directory")).resolve() != Path(directory).resolve():
        raise SystemExit("R4 restore requires a separately verified disposable cluster")

for migration in sorted((APP / "Migrations").glob("*.sql")):
    psql("-f", str(migration))
# A distinct credential can execute the reviewed state machine, not edit budget,
# approve new slots, seed, change schema or impersonate the database owner.
subprocess.run(["psql", "-h", HOST, "-p", str(PG_PORT), "-U", PG_USER, "-d", PG_DB,
               "-Xq", "-v", "ON_ERROR_STOP=1", "-f", "-"], input=f"""
CREATE ROLE gateway_app LOGIN PASSWORD '{APP_PW}';
CREATE ROLE gateway_proposal NOLOGIN;
CREATE ROLE gateway_review NOLOGIN;
CREATE ROLE gateway_submitter LOGIN PASSWORD '{OPERATOR_PW["gateway_submitter"]}';
CREATE ROLE gateway_reviewer LOGIN PASSWORD '{OPERATOR_PW["gateway_reviewer"]}';
GRANT gateway_proposal TO gateway_submitter;
GRANT gateway_review TO gateway_reviewer;
GRANT USAGE ON SCHEMA gateway TO gateway_proposal,gateway_review;
GRANT EXECUTE ON FUNCTION gateway.propose(uuid,text,text) TO gateway_proposal;
GRANT EXECUTE ON FUNCTION gateway.approve(uuid,text) TO gateway_review;
GRANT SELECT ON gateway.decision TO gateway_review;
GRANT USAGE ON SCHEMA gateway TO gateway_app;
GRANT SELECT ON gateway.budget,gateway.batch,gateway.request,gateway.slot_access,gateway.audit TO gateway_app;
GRANT EXECUTE ON FUNCTION gateway.submit(text,text,uuid,text),gateway.claim(),gateway.begin_send(uuid,bigint),
 gateway.settle(uuid,bigint,text),gateway.expire_intents() TO gateway_app;
""", text=True, check=True, timeout=15)
assert sql("SELECT has_table_privilege('gateway_app','gateway.budget','UPDATE')") == "f"
assert sql("SELECT has_table_privilege('gateway_app','gateway.slot','INSERT')") == "f"
assert sql("SELECT has_schema_privilege('gateway_app','gateway','CREATE')") == "f"
if "--r4-restore" in sys.argv:
    from r4_restore import run
    run(sql, psql, request, submit, service, SLOTS, (B1,B2), SHA, CONTENT,
        HOST, PG_PORT, PG_USER, PG_DB, Path(directory).parent)
    raise SystemExit(0)
if "--r4-synthetic" in sys.argv:
    from r4_synthetic import run
    run(sql, psql, request, submit, service, SLOTS[0], B1, SHA, CONTENT)
    raise SystemExit(0)
sql(f"""
INSERT INTO gateway.budget(approved,enabled) VALUES (3,true);
INSERT INTO gateway.batch(id,approved) VALUES ('{B1}',2),('{B2}',2);
INSERT INTO gateway.slot(id,batch_id,frozen_sha,synthetic_content) VALUES
 {','.join(f"('{s}','{B1 if i < 3 else B2}','{SHA}',decode('{CONTENT.hex()}','hex'))" for i, s in enumerate(SLOTS))};
INSERT INTO gateway.slot_access SELECT id,'windows' FROM gateway.slot;
INSERT INTO gateway.slot_access VALUES ('{SLOTS[0]}','linux');
""")

with service(dispatch=False):
    assert submit(None, "unauth", SLOTS[0])[0] == 401
    assert submit("pm", "unauth", SLOTS[0])[0] == 403
    assert request("/v1/pm/summary", "windows")[0] == 403
    assert request(f"/v1/pm/batches/{B1}")[0] == 401
    assert request(f"/v1/pm/batches/{B1}", "linux")[0] == 403
    assert request(f"/v1/pm/batches/{SLOTS[0]}", "pm")[0] == 404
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
    for batch, reserved in ((B1, 2), (B2, 1)):
        assert request(f"/v1/pm/batches/{batch}", "pm") == (200, {
            "id": batch, "approved": 2, "reserved": reserved, "consumed": 0,
            "pendingReconciliation": 0, "available": 2 - reserved})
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
    assert sql(f"SELECT gateway.begin_send('{first}',{fresh}) IS NULL") == "t", "route reopen retained an old lease"
    again, successor = sql("SELECT * FROM gateway.claim()").split("|")
    assert again == first and int(successor) > int(fresh)
    fresh = successor
    number = int(sql(f"SELECT gateway.begin_send('{first}',{fresh})"))
    assert number == 1
    assert sql(f"SELECT gateway.begin_send('{first}',{fresh}) IS NULL") == "t"
    held, held_token = sql("SELECT * FROM gateway.claim()").split("|")
    sql(f"UPDATE gateway.request SET intent_at=clock_timestamp()-interval '1 minute' WHERE id='{first}'")
    assert sql("SELECT gateway.expire_intents()") == "1"
    assert sql("SELECT count(*) FROM gateway.claim()") == "0"
    assert sql(f"SELECT gateway.begin_send('{held}',{held_token}) IS NULL") == "t", "pending reconciliation did not fail closed"

with service(dispatch=True):
    time.sleep(.5)  # Hosted worker must not dispatch already queued requests while pending.
    before = summary()
    assert before["budget"]["pendingReconciliation"] == 1
    assert before["budget"]["consumed"] == before["budget"]["lastIssuedNumber"] == 1
    assert before["budget"]["reserved"] == 2 and before["fakeInvocationsThisProcess"] == 0
    assert request(f"/v1/requests/{first}", "pm")[1]["state"] == "unknown"
    assert sql(f"SELECT gateway.settle('{first}',{number + 1},'ok')") == "f"
    assert summary()["budget"]["pendingReconciliation"] == 1
    assert sql(f"SELECT gateway.settle('{first}',{number},'ok')") == "t"
    assert sql(f"SELECT gateway.settle('{first}',{number},'ok')") == "t"
    # A still-valid pre-pending lease is never sent while the gate is shut.
    # Expire it here to allow the legitimate worker to reclaim immediately.
    sql(f"UPDATE gateway.request SET lease_until=clock_timestamp()-interval '1 second' WHERE id='{held}' AND state='claimed'")
    for _ in range(60):
        view = summary()
        if view["budget"]["reserved"] == 0 and view["fakeInvocationsThisProcess"] == 2:
            break
        time.sleep(.1)
    assert view["budget"]["consumed"] == 3
    final = summary()
    assert final["budget"]["pendingReconciliation"] == 0
    assert final["budget"]["lastIssuedNumber"] == 3 and final["budget"]["available"] == 0
    assert final["fakeInvocationsThisProcess"] == 2
    assert sql("SELECT count(*) FROM gateway.audit WHERE event='intent'") == "3"
    assert sql("SELECT count(*) FROM gateway.audit WHERE event='ok'") == "3"
    code, audit = request("/v1/pm/audit?after=0", "pm")
    assert code == 200
    toggles = [row for row in audit if row["transition"] == "route_toggled"]
    assert [(r["fromState"], r["toState"]) for r in toggles] == [("enabled", "paused"), ("paused", "enabled")]
    assert all(row["actor"] == PG_USER and row["requestId"] is None for row in toggles)
    walked = [r for r in audit if r["requestId"] == first]
    assert any(r["transition"] == "reserved" and r["actor"] in {"windows", "linux"} and r["toState"] == "queued" for r in walked)
    assert any(r["actor"] == "dispatcher" and r["fromState"] == "intent" and r["toState"] == "unknown" for r in walked)
    assert any(r["fromState"] == "unknown" and r["toState"] == "ok" and r["pendingDelta"] == -1
               and r["databasePrincipal"] == PG_USER for r in walked)
    assert any(r["transition"] == "ok" and r["databasePrincipal"] == "gateway_app" for r in audit)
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

# Each denial returns exactly the original reservation to both budgets,
# never acquires a number, and leaves only metadata in PM audit.
B3 = "10000000-0000-0000-0000-000000000003"
with service(dispatch=False):
    sql(f"UPDATE gateway.budget SET approved=5; INSERT INTO gateway.batch(id,approved) VALUES ('{B3}',1)")
    for i, reason in enumerate(("authorization_revoked", "frozen_input_changed",
                                "frozen_input_changed", "frozen_input_changed"), 10):
        slot = f"00000000-0000-0000-0000-{i:012d}"
        sql(f"""
            INSERT INTO gateway.slot(id,batch_id,frozen_sha,synthetic_content)
                VALUES ('{slot}','{B3}','{SHA}',decode('{CONTENT.hex()}','hex'));
            INSERT INTO gateway.slot_access VALUES ('{slot}','windows'),('{slot}','linux');
        """)
        code, payload = submit("windows", f"guard-{i}", slot)
        assert code == 202
        rid, fence = sql("SELECT * FROM gateway.claim()").split("|")
        assert rid == payload["requestId"]
        if i == 10:
            # Another caller keeps access; the original request owner must still be checked.
            sql(f"DELETE FROM gateway.slot_access WHERE slot_id='{slot}' AND principal='windows'")
            assert request(f"/v1/requests/{rid}", "windows")[0] == 404
        elif i == 11:
            # Both stored SHA strings remain unchanged; only the approved bytes have drifted.
            sql(f"UPDATE gateway.slot SET synthetic_content=decode('ffff','hex') WHERE id='{slot}'")
        elif i == 12:
            sql(f"UPDATE gateway.slot SET input_version=input_version+1 WHERE id='{slot}'")
        else:
            sql(f"UPDATE gateway.slot SET batch_id='{B1}' WHERE id='{slot}'")
        assert sql(f"SELECT gateway.begin_send('{rid}',{fence}) IS NULL") == "t"
        assert request(f"/v1/requests/{rid}", "pm") == (200, {"id": rid, "state": "cancelled", "number": None})
        assert request(f"/v1/pm/batches/{B3}", "pm")[1]["available"] == 1
        assert request(f"/v1/pm/batches/{B1}", "pm")[1]["consumed"] == 2
        root = summary()
        assert root["budget"]["lastIssuedNumber"] == root["budget"]["consumed"] == 4
        assert root["budget"]["reserved"] == root["fakeInvocationsThisProcess"] == 0
        events = request("/v1/pm/audit", "pm")[1]
        denial = next(r for r in events if r["requestId"] == rid and r["transition"] == reason)
        assert denial["actor"] == "dispatcher" and denial["fromState"] == "claimed" and denial["toState"] == "cancelled"
        assert denial["reservedDelta"] == -1 and denial["number"] is None
        assert CONTENT.decode() not in json.dumps(events) and SHA not in json.dumps(events)

def proposal(rid, kind, proof):
    return sql(f"SELECT * FROM gateway.propose('{rid}','{kind}','{proof}')", "gateway_submitter").split("|")


def approval(did, binding):
    return sql(f"SELECT * FROM gateway.approve('{did}','{binding}')", "gateway_reviewer").split("|")


def open_attempt(slot, key):
    code, payload = submit("windows", key, slot)
    assert code == 202
    rid, token = sql("SELECT * FROM gateway.claim()").split("|")
    assert rid == payload["requestId"]
    return rid, int(sql(f"SELECT gateway.begin_send('{rid}',{token})"))


def book_slot(id, batch):
    sql(f"""
        INSERT INTO gateway.slot(id,batch_id,frozen_sha,synthetic_content)
            VALUES ('{id}','{batch}','{SHA}',decode('{CONTENT.hex()}','hex'));
        INSERT INTO gateway.slot_access VALUES ('{id}','windows');
    """)


B4 = "10000000-0000-0000-0000-000000000004"
SA, SB, SC = (f"00000000-0000-0000-0000-{i:012d}" for i in (21,22,23))
with service(dispatch=False):
    assert sql("SELECT has_function_privilege('gateway_app','gateway.approve(uuid,text)','EXECUTE')") == "f"
    assert sql("SELECT has_function_privilege('gateway_submitter','gateway.approve(uuid,text)','EXECUTE')") == "f"
    assert sql("SELECT has_function_privilege('gateway_reviewer','gateway.propose(uuid,text,text)','EXECUTE')") == "f"
    assert sql("SELECT has_table_privilege('gateway_reviewer','gateway.decision','UPDATE')") == "f"
    assert sql("SELECT has_table_privilege('gateway_reviewer','gateway.budget','UPDATE')") == "f"
    sql(f"UPDATE gateway.budget SET approved=8; INSERT INTO gateway.batch(id,approved) VALUES ('{B4}',4)")
    for slot in (SA, SB, SC):
        book_slot(slot, B4)

    a, na = open_attempt(SA, "dual-refund")
    b, nb = open_attempt(SB, "still-pending")
    assert (na, nb) == (5, 6)
    for rid, number in ((a, na), (b, nb)):
        assert sql(f"SELECT gateway.settle('{rid}',{number},'unknown')") == "t"

    proof = hashlib.sha256(b"synthetic evidence: isolated old sender stopped and durable fake sink not invoked").hexdigest()
    reject = proposal(a, "retry", proof)
    assert reject[0] == "invalid_state"
    state, refund, binding = proposal(a, "not_sent", proof)
    assert state == "proposed" and len(binding) == 64
    assert proposal(a, "not_sent", proof) == ["existing", refund, binding]
    if "--conflicting-proposals" in sys.argv:
        alternate = hashlib.sha256(b"synthetic contradictory evidence of a failed invocation").hexdigest()
        code, conflict_id, conflict_binding = proposal(a, "known_failure", alternate)
        assert code == "evidence_conflict" and len(conflict_binding) == 64
        assert approval(refund, binding)[0] == approval(conflict_id, conflict_binding)[0] == "evidence_frozen"
        view = summary()["budget"]
        assert view["evidenceFrozen"] and view["consumed"] == 6 and view["pendingReconciliation"] == 2
        audit = request("/v1/pm/audit", "pm")[1]
        assert any(r["decisionId"] == conflict_id and r["transition"] == "conflicting_decision_evidence" for r in audit)
        assert sql(f"SELECT count(*) FROM gateway.decision WHERE request_id='{a}'") == "2"
        assert summary()["fakeInvocationsThisProcess"] == 0
        print("Conflicting independent evidence preserved and froze the gateway before either proposal could change usage.")
        raise SystemExit(0)
    assert approval(refund, "0"*64)[0] == "binding_mismatch"
    sql("GRANT gateway_review TO gateway_submitter")
    try:
        self_approval = sql(f"SET ROLE gateway_review; SELECT code FROM gateway.approve('{refund}','{binding}')",
                            "gateway_submitter")
        assert self_approval == "forbidden"
    finally:
        sql("REVOKE gateway_review FROM gateway_submitter")

    with ThreadPoolExecutor(max_workers=2) as pool:
        codes = sorted(pool.map(lambda _: approval(refund, binding)[0], range(2)))
    assert codes == ["already_applied","applied"], codes
    ordinary = summary()["budget"]
    assert (ordinary["approved"], ordinary["consumed"], ordinary["reserved"],
            ordinary["lastIssuedNumber"], ordinary["pendingReconciliation"]) == (8,5,0,6,1)
    assert sql(f"SELECT number||':'||state FROM gateway.request WHERE id='{a}'") == "5:not_sent"
    assert sql(f"SELECT proposer||':'||approver||':'||evidence_sha FROM gateway.decision WHERE id='{refund}'") == (
           f"gateway_submitter:gateway_reviewer:{proof}")
    proof_retry = hashlib.sha256(b"synthetic reattempt authorization for the same frozen input").hexdigest()
    state, retry, retry_binding = proposal(a, "retry", proof_retry)
    assert state == "proposed" and approval(retry, binding)[0] == "binding_mismatch"
    assert approval(retry, retry_binding)[0] == "paused"  # another attempt remains unknown
    assert sql(f"SELECT gateway.settle('{b}',{nb},'known_failure')") == "t"
    sql("UPDATE gateway.budget SET enabled=false")
    assert approval(retry, retry_binding)[0] == "paused"
    sql("UPDATE gateway.budget SET enabled=true")
    status, stale, stale_binding = proposal(b, "retry", proof_retry)
    assert status == "proposed"
    sql(f"UPDATE gateway.slot SET input_version=2 WHERE id='{SB}'")
    sql(f"UPDATE gateway.slot SET input_version=1 WHERE id='{SB}'")
    assert approval(stale, stale_binding)[0] == "slot_changed"  # generation detects an intervening change
    assert approval(stale, stale_binding)[0] == "stale"  # an invalid decision cannot revive
    with ThreadPoolExecutor(max_workers=2) as pool:
        answers = list(pool.map(lambda _: approval(retry, retry_binding), range(2)))
    assert sorted(code for code, _ in answers) == ["already_applied","applied"]
    attempt = answers[0][1]
    assert attempt == answers[1][1] != a
    assert sql(f"SELECT attempt_ordinal||':'||previous_id FROM gateway.request WHERE id='{attempt}'") == f"2:{a}"
    replay_code, replay_body = submit("windows", "dual-refund", SA)
    assert replay_code == 200 and replay_body["requestId"] == a
    assert submit("windows", "new-key-not-new-attempt", SA)[1]["requestId"] == a
with service(dispatch=True):
    for _ in range(60):
        if summary()["fakeInvocationsThisProcess"] == 1:
            code, detail = request(f"/v1/requests/{attempt}", "pm")
            if code == 200 and detail["state"] == "ok":
                break
        time.sleep(.1)
    else:
        raise AssertionError("An independently approved retry did not settle in the fake worker.")
    assert detail["number"] == 7  # corrected number 5 is never reused

    # An authenticated late contradicting receipt must neither refund twice
    # nor silently turn the corrected prior attempt into a dispatched one.
    assert sql(f"SELECT gateway.settle('{a}',{na},'ok')") == "f"
    assert sql(f"SELECT gateway.settle('{a}',{na},'ok')") == "f"
    frozen = summary()["budget"]
    assert frozen["evidenceFrozen"] and not frozen["fakeEnabled"]
    assert sql("SELECT count(*) FROM gateway.request WHERE slot_id='" + SA + "'") == "2"
    assert (frozen["approved"],frozen["lastIssuedNumber"],frozen["consumed"]) == (8,7,6)
    assert sql(f"SELECT number||':'||state FROM gateway.request WHERE id='{a}'") == "5:not_sent"
    assert submit("windows", "must-remain-paused", SC)[0] == 503
    assert sql("SELECT count(*) FROM gateway.claim()") == "0"
    event_rows = request("/v1/pm/audit?after=0", "pm")[1]
    applied = [r for r in event_rows if r["decisionId"] == refund and r["transition"] == "approved_not_sent"]
    assert len(applied) == 1
    ev = applied[0]
    assert ev["actor"] == ev["databasePrincipal"] == "gateway_reviewer"
    assert ev["beforeCounts"]["root"] == [8,6,0,2,6] and ev["afterCounts"]["root"] == [8,5,0,1,6]
    assert ev["beforeCounts"]["batch"] == [4,2,0,2] and ev["afterCounts"]["batch"] == [4,1,0,1]
    assert len([r for r in event_rows if r["requestId"] == a and r["transition"] == "receipt_contradicts_final_ok"]) == 1
    assert proof not in json.dumps(event_rows)

with service(dispatch=True):
    time.sleep(.45)
    assert summary()["fakeInvocationsThisProcess"] == 0

print("Gateway smoke passed: guarded fixture, transactional budgets, fencing and fault recovery, dual-identity decisions, controlled new attempts, monotonic numbered intents and evidence-conflict freeze.")
