"""R4 disposable-database rehearsal; no real source adapter or live import path."""

from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path


def digest(value):
    return hashlib.sha256(value.encode()).hexdigest()


SNAPSHOT = digest("R4 synthetic snapshot fixture v1")
A, B = "synthetic-A", "synthetic-B"


def synthetic(key, batch, number, state, occupied, cost, has_log=True, reason=None):
    return dict(snapshot=SNAPSHOT, key=f"synthetic:{key}", batch=batch, number=number,
                state=state, occupied=occupied, cost_micros=cost, reason=reason,
                log=f"synthetic.log:{key}" if has_log else None,
                evidence=digest(f"R4 fabricated evidence: {key}:{state}"))


INPUT = [
    synthetic("01", A, 9001, "ok", True, 125),
    synthetic("02", A, 9002, "known_failure", True, None, reason="synthetic-upstream-failure"),
    synthetic("03", B, None, "pre_forward_denied", False, None, reason="synthetic-disabled-route"),
    synthetic("04", B, 9004, "unknown", True, None),
    synthetic("05", B, None, "missing_evidence", None, None, has_log=False,
              reason="synthetic-source-log-unavailable"),
]


def encode(value):
    # Avoid interpolating even synthetic text into SQL syntax.
    return f"convert_from(decode('{json.dumps(value).encode().hex()}','hex'),'UTF8')::jsonb"


def run(sql, psql, request, submit, service, slot, batch, sha, content):
    psql("-f", str(Path(__file__).with_name("r4_synthetic.sql")))
    sql(f"""
        INSERT INTO gateway.budget(approved,enabled) VALUES (5,false);
        INSERT INTO gateway.batch(id,approved) VALUES ('{batch}',3);
        INSERT INTO gateway.slot(id,batch_id,frozen_sha,synthetic_content)
          VALUES ('{slot}','{batch}','{sha}',decode('{content.hex()}','hex'));
        INSERT INTO gateway.slot_access VALUES ('{slot}','windows');
    """)

    def import_rows(rows):
        return json.loads(sql(
            f"SELECT json_agg(r4_fixture.ingest(row) ORDER BY i) "
            f"FROM jsonb_array_elements({encode(rows)}) WITH ORDINALITY AS x(row,i)"
        ))

    def reconcile(rows):
        return json.loads(sql(f"""
            BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
            WITH source AS (
                SELECT value AS row FROM jsonb_array_elements({encode(rows)})
            )
            SELECT jsonb_build_object(
                'mismatched', (SELECT coalesce(jsonb_agg(s.row->>'key' ORDER BY s.row->>'key'),'[]')
                  FROM source s LEFT JOIN r4_fixture.history h
                    ON h.source_key=s.row->>'key'
                  WHERE h.payload IS DISTINCT FROM s.row),
                'unexpected', (SELECT coalesce(jsonb_agg(h.source_key ORDER BY h.source_key),'[]')
                  FROM r4_fixture.history h WHERE NOT EXISTS
                    (SELECT 1 FROM source s WHERE s.row->>'key'=h.source_key)),
                'rows', (SELECT jsonb_agg(payload ORDER BY source_key) FROM r4_fixture.history),
                'audit', (SELECT jsonb_agg(payload ORDER BY source_key)
                    FROM r4_fixture.audit WHERE outcome='accepted'),
                'hold', (SELECT count(*) FROM r4_fixture.audit WHERE outcome<>'accepted'),
                'root', (SELECT to_jsonb(t) FROM r4_fixture.totals t WHERE bucket='root'),
                'batches', (SELECT jsonb_agg(to_jsonb(t) ORDER BY bucket)
                    FROM r4_fixture.totals t WHERE bucket<>'root'),
                'gaps', (SELECT coalesce(jsonb_agg(n ORDER BY n),'[]')
                    FROM generate_series(9001,(SELECT max(number) FROM r4_fixture.history)) AS n
                    WHERE NOT EXISTS (SELECT 1 FROM r4_fixture.history h WHERE h.number=n)),
                'observedCandidateNext', (SELECT max(number)+1 FROM r4_fixture.history),
                'safeNext', NULL
            );
            COMMIT;
        """))

    def counts(bucket, approved, consumed, pending, missing):
        return dict(bucket=bucket, approved=approved, consumed=consumed, reserved=0,
                    pending=pending, unknown_occupation=missing, remaining_after_known=approved-consumed)

    expected = dict(
        mismatched=[], unexpected=[], rows=INPUT, audit=INPUT, hold=0,
        root=counts("root", 5, 3, 1, 1),
        batches=[counts(A, 3, 2, 0, 0), counts(B, 2, 1, 1, 1)],
        gaps=[9003], observedCandidateNext=9005, safeNext=None,
    )
    assert sql("SELECT has_schema_privilege('gateway_app','r4_fixture','USAGE')") == "f"
    with service(dispatch=True):
        status, before = request("/v1/pm/summary", "pm")
        assert status == 200 and not before["budget"]["fakeEnabled"]
        assert before["fakeInvocationsThisProcess"] == 0
        assert submit("windows", "r4-fixture-must-not-send", slot)[0] == 503
        # Concurrent imports of the same whole snapshot must converge.
        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(import_rows, (INPUT, INPUT)))
        assert sorted(results) == [["accepted"] * 5, ["existing"] * 5]
        assert reconcile(INPUT) == expected
        assert import_rows(INPUT) == ["existing"] * 5
        assert reconcile(INPUT) == expected
        assert reconcile(INPUT[:-1]) == {**expected, "unexpected": [INPUT[-1]["key"]]}

        # Source count, maximum number and pending count still match. Only the
        # first row's evidence changes, so aggregate-only checks cannot pass.
        changed = {**INPUT[0], "evidence": digest("different fabricated evidence")}
        same_counts = [changed, *INPUT[1:]]
        assert import_rows(same_counts) == ["source_conflict", *["existing"] * 4]
        assert reconcile(same_counts) == {**expected, "mismatched": [changed["key"]], "hold": 1}
        assert import_rows(same_counts)[0] == "source_conflict"
        assert reconcile(INPUT) == {**expected, "hold": 1}

        duplicate = synthetic("06", B, 9002, "known_failure", True, 0)
        assert import_rows([duplicate]) == ["number_conflict"]
        assert import_rows([duplicate]) == ["number_conflict"]
        assert reconcile([*INPUT, duplicate]) == {
            **expected, "hold": 2, "mismatched": [duplicate["key"]]
        }
        conflict_receipts = json.loads(sql("""
            SELECT jsonb_agg(jsonb_build_array(outcome, original_key, payload) ORDER BY source_key)
            FROM r4_fixture.audit WHERE outcome<>'accepted'
        """))
        assert conflict_receipts == [
            ["source_conflict", INPUT[0]["key"], changed],
            ["number_conflict", INPUT[1]["key"], duplicate],
        ]
        assert reconcile(INPUT) == {**expected, "hold": 2}

        assert sql("SELECT count(*) FROM gateway.claim()") == "0"
        assert sql("SELECT count(*) FROM gateway.request") == "0"
        assert request("/v1/pm/summary", "pm") == (200, before)
    print("R4: 5 records, 2 budgets, exact replay, 2 replay-stable conflicts, gap held, 0 gateway requests/fake sends.")
