"""Offline PostgreSQL backup/restore rehearsal. No product or production recovery entry point."""
from copy import deepcopy
import hashlib
import json
import subprocess
import time

RECOVERY_DB = "gateway_r4_recovery_test"
NOW = "2026-01-01T00:00:00Z"
R0, R1, R2 = (f"40000000-0000-0000-0000-{i:012d}" for i in (1, 2, 3))
KEYS = {"request": "id", "audit": "event_id", "batch": "id", "budget": "singleton"}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def canonical(o):
    return json.dumps(o, sort_keys=True, separators=(",", ":")).encode()


def literal(o):
    return f"convert_from(decode('{canonical(o).hex()}','hex'),'UTF8')::jsonb"


def by_key(rows, key):
    return {str(row[key]): row for row in rows}


def differences(actual, target):
    return {
        table: sorted(k for k in a.keys() | t.keys() if a.get(k) != t.get(k))
        for table, key in KEYS.items()
        for a, t in [(by_key(actual[table], key), by_key(target[table], key))]
    }


def inspect(actual, snapshot_hash, receipt, pinned_receipt):
    """Safe next number is evidence, not authority; this fixture can never open a route."""
    if not receipt or receipt.get("snapshot") != snapshot_hash:
        return "missing_or_wrong_snapshot", None
    if receipt.get("watermark") != pinned_receipt["watermark"]:
        return "stale_watermark", None
    if (receipt.get("sequence") != pinned_receipt["sequence"]
            or [r["event_id"] for r in receipt["state"]["audit"]] != pinned_receipt["sequence"]):
        return "incomplete_events", None
    if digest(canonical(receipt)) != digest(canonical(pinned_receipt)):
        return "evidence_changed", None
    if any(differences(actual, receipt["state"]).values()):
        return "unreconciled", None
    if actual["budget"][0]["pending"]:
        return "reconciled_with_pending", None
    return "reconciled_disabled", None


def run(sql, psql, request, submit, service, slots, batches, proof, content,
        host, port, owner, source_db, fixture_dir):
    start = time.monotonic()
    old_slot, numbered_slot, pending_slot, unused_slot = slots[:4]
    b1, b2 = batches
    sql(f"""
        INSERT INTO gateway.budget(approved,reserved,enabled,route_generation) VALUES (5,1,false,9);
        INSERT INTO gateway.batch(id,approved,reserved) VALUES ('{b1}',3,1),('{b2}',2,0);
        INSERT INTO gateway.slot(id,batch_id,frozen_sha,synthetic_content)
          VALUES {','.join(f"('{s}','{b}','{proof}',decode('{content.hex()}','hex'))"
                     for s,b in zip(slots[:4],(b1,b1,b2,b2)))};
        INSERT INTO gateway.slot_access SELECT id,'windows' FROM gateway.slot;
        INSERT INTO gateway.request(id,slot_id,batch_id,input_version,content_generation,frozen_sha,
                                    owner_id,state,fence,lease_until,claim_generation)
          VALUES ('{R0}','{old_slot}','{b1}',1,0,'{proof}','windows','claimed',7,'2099-01-01T00:00:00Z',8);
        INSERT INTO gateway.audit(request_id,event,actor,to_state,at,reserved_delta)
          VALUES ('{R0}','fixture_claimed','windows','claimed','{NOW}',1);
    """)

    def query(query, db=source_db):
        return psql("-c", query, database=db)

    def state(db):
        fields = ", ".join(f"'{k}', coalesce((SELECT jsonb_agg(to_jsonb(t) ORDER BY {key}) "
                           f"FROM gateway.{k} t),'[]')" for k,key in KEYS.items())
        return json.loads(query(f"SELECT jsonb_build_object({fields})", db))

    baseline = state(source_db)
    args = ["-h", host, "-p", str(port), "-U", owner, "-w"]
    archive = fixture_dir / "r4-disposable.backup"
    subprocess.run(["pg_dump", *args, "-Fc", "-f", str(archive), source_db], check=True, timeout=20)
    snapshot_hash = digest(archive.read_bytes())

    # Manufacture only fake intent/receipt evidence, with the source route shut.
    sql(f"""
        BEGIN;
        INSERT INTO gateway.request(id,slot_id,batch_id,input_version,content_generation,frozen_sha,
                                    owner_id,state,fence,number,intent_at)
          VALUES ('{R1}','{numbered_slot}','{b1}',1,0,'{proof}','windows','ok',1,8101,'{NOW}'),
                 ('{R2}','{pending_slot}','{b2}',1,0,'{proof}','windows','unknown',1,8102,'{NOW}');
        UPDATE gateway.budget SET consumed=2,pending=1,last_number=8102 WHERE singleton AND NOT enabled;
        UPDATE gateway.batch SET consumed=1 WHERE id='{b1}';
        UPDATE gateway.batch SET consumed=1,pending=1 WHERE id='{b2}';
        INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,at,number,consumed_delta,pending_delta)
          VALUES ('{R1}','intent','fixture','claimed','intent','{NOW}',8101,1,0),
                 ('{R1}','ok','fixture','intent','ok','{NOW}',8101,0,0),
                 ('{R2}','intent','fixture','claimed','intent','{NOW}',8102,1,0),
                 ('{R2}','unknown','fixture','intent','unknown','{NOW}',8102,0,1);
        COMMIT;
    """)
    current = state(source_db)
    truth = {"snapshot": snapshot_hash, "watermark": current["budget"][0]["last_number"],
             "sequence": [a["event_id"] for a in current["audit"]], "state": current}
    receipt_path = fixture_dir / "r4-independent-receipt.json"
    receipt_path.write_bytes(canonical(truth))
    receipt = json.loads(receipt_path.read_bytes())
    assert receipt == truth and digest(archive.read_bytes()) == snapshot_hash

    # Never --clean/--create/overwrite. The dedicated destination must be new.
    assert query(f"SELECT count(*) FROM pg_database WHERE datname='{RECOVERY_DB}'") == "0"
    subprocess.run(["createdb", *args, RECOVERY_DB], check=True, timeout=15)
    subprocess.run(["pg_restore", *args, "--exit-on-error", "--single-transaction",
                    "-d", RECOVERY_DB, str(archive)], check=True, timeout=20)
    query(f"ALTER DATABASE {RECOVERY_DB} SET default_transaction_read_only=on")

    restored = state(RECOVERY_DB)
    assert restored == baseline
    assert query("SHOW transaction_read_only", RECOVERY_DB) == "on"
    print("R4-01 actual pg_dump/pg_restore: records and budgets match the backup")
    assert inspect(restored,snapshot_hash,receipt,truth) == ("unreconciled", None)
    stale = differences(restored, truth["state"])
    assert stale == {"request":[R1,R2], "audit":["2","3","4","5"],
                     "batch":sorted(batches), "budget":["True"]}
    print("R4-02 old snapshot: 2 requests, 4 audit events and both budget levels need reconciliation")
    for candidate in (None, {**receipt, "watermark": 8101}):
        assert inspect(restored,snapshot_hash,candidate,truth)[1] is None
    assert inspect(restored,snapshot_hash,None,truth)[0] == "missing_or_wrong_snapshot"
    assert inspect(restored,snapshot_hash,{**receipt,"watermark":8101},truth)[0] == "stale_watermark"
    print("R4-03 missing/expired watermark denied")
    missing = {**receipt, "sequence": receipt["sequence"][:-1]}
    assert inspect(restored,snapshot_hash,missing,truth) == ("incomplete_events", None)
    missing = deepcopy(receipt)
    missing["state"]["audit"].pop()
    assert inspect(restored,snapshot_hash,missing,truth) == ("incomplete_events", None)
    same_totals = deepcopy(receipt)
    same_totals["state"]["audit"][1]["actor"] = "different fixture evidence"
    assert inspect(restored,snapshot_hash,same_totals,truth) == ("evidence_changed", None)
    assert differences(receipt["state"], same_totals["state"])["audit"] == ["2"]
    print("R4-04/05 correct watermark but missing event and equal totals with changed evidence both denied")

    def disabled():
        # Old claimant has an unexpired lease/fence, but an obsolete route generation.
        assert query(f"""SELECT NOT b.enabled AND q.fence=7 AND q.lease_until>now()
                     AND q.claim_generation<>b.route_generation
                     FROM gateway.request q CROSS JOIN gateway.budget b WHERE q.id='{R0}'""", RECOVERY_DB) == "t"
        # PostgreSQL itself rejects row locks on the default read-only connections.
        failed_lock = subprocess.run(
            ["psql", *args, "-d", RECOVERY_DB, "-XqAt", "-v", "ON_ERROR_STOP=1",
             "-c", "SELECT count(*) FROM gateway.claim()"],
            text=True, capture_output=True, timeout=15,
        )
        assert failed_lock.returncode and "read-only transaction" in failed_lock.stderr, failed_lock.stderr
        # Separately probe the gateway guard in an explicit, rolled-back admin transaction.
        # This does not change the disabled route or allow unprivileged writes.
        assert query(f"""BEGIN TRANSACTION READ WRITE;
              SELECT gateway.begin_send('{R0}',7) IS NULL;
              SELECT count(*) FROM gateway.claim();
              ROLLBACK""", RECOVERY_DB).splitlines() == ["t","0"]
        with service(dispatch=True, database=RECOVERY_DB):
            assert submit("windows", "r4-restore-never-send", unused_slot)[0] == 503
            time.sleep(.35)
            status, body = request("/v1/pm/summary","pm")
            assert status == 200 and not body["budget"]["fakeEnabled"]
            assert body["fakeInvocationsThisProcess"] == 0
            assert query(f"SELECT count(*) FROM gateway.request WHERE slot_id='{unused_slot}'", RECOVERY_DB) == "0"

    disabled()
    assert state(RECOVERY_DB) == baseline

    def replay(target):
        # Verified, narrowly scoped replay of this fixture's post-checkpoint records.
        # If the old snapshot has changed, reject it rather than overwrite evidence.
        before = state(RECOVERY_DB)
        if target != truth:
            return "rejected"
        if before == truth["state"]:
            return "existing"
        if (before != baseline or inspect(before,snapshot_hash,target,truth)[0] != "unreconciled"):
            return "rejected"
        new_requests = [z for z in target["state"]["request"] if z["id"] in (R1,R2)]
        new_audit = [z for z in target["state"]["audit"] if z["event_id"] > 1]
        sql_text = f"""
            BEGIN TRANSACTION READ WRITE;
            INSERT INTO gateway.request SELECT * FROM jsonb_populate_recordset(NULL::gateway.request,{literal(new_requests)});
            INSERT INTO gateway.audit OVERRIDING SYSTEM VALUE
              SELECT * FROM jsonb_populate_recordset(NULL::gateway.audit,{literal(new_audit)});
            UPDATE gateway.budget SET consumed=t.consumed,pending=t.pending,last_number=t.last_number
              FROM jsonb_populate_recordset(NULL::gateway.budget,{literal(target['state']['budget'])}) t
              WHERE gateway.budget.singleton=t.singleton AND NOT gateway.budget.enabled;
            UPDATE gateway.batch SET consumed=t.consumed,pending=t.pending
              FROM jsonb_populate_recordset(NULL::gateway.batch,{literal(target['state']['batch'])}) t
              WHERE gateway.batch.id=t.id;
            SELECT setval(pg_get_serial_sequence('gateway.audit','event_id'),{max(target["sequence"])},true);
            COMMIT;
        """
        query(sql_text, RECOVERY_DB)
        return "applied"

    assert replay(same_totals) == "rejected" and state(RECOVERY_DB) == baseline
    assert replay(receipt) == "applied" and state(RECOVERY_DB) == current
    assert replay(receipt) == "existing" and state(RECOVERY_DB) == current
    assert replay(same_totals) == "rejected" and state(RECOVERY_DB) == current
    print("R4-06 exact tail replay matches every record and repeat does not charge or overwrite")
    assert inspect(state(RECOVERY_DB),snapshot_hash,receipt,truth) == ("reconciled_with_pending", None)
    assert query("SELECT count(*) FROM gateway.request WHERE state='unknown' AND number=8102", RECOVERY_DB) == "1"
    assert query("SELECT consumed||':'||pending||':'||last_number FROM gateway.budget", RECOVERY_DB) == "2:1:8102"
    assert query("SELECT consumed||':'||reserved||':'||pending FROM gateway.batch ORDER BY id",
                 RECOVERY_DB).splitlines() == ["1:1:0", "1:0:1"]
    assert query("SELECT last_value FROM gateway.audit_event_id_seq", RECOVERY_DB) == "5"
    print("R4-07 unknown intent retained; pending counts once and no safe new number")
    disabled()
    original_start = query("SELECT pg_postmaster_start_time()")
    subprocess.run(["pg_ctl", "-D", str(fixture_dir / "db"), "-l", str(fixture_dir / "pg.log"),
                    "-m", "fast", "-w", "restart"], check=True, timeout=20)
    assert query("SELECT pg_postmaster_start_time()") != original_start
    disabled()
    assert state(RECOVERY_DB) == current and state(source_db) == current
    assert query("SHOW transaction_read_only", RECOVERY_DB) == "on"
    print(f"R4-08 database and gateway restart: stale lease denied, HTTP 503, zero new requests/zero fake sends; {time.monotonic()-start:.2f}s")
