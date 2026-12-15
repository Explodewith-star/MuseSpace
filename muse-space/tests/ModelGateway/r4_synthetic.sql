-- This schema is test-only. Never run against any project or production database.
BEGIN;
CREATE SCHEMA r4_fixture;
CREATE TABLE r4_fixture.history (
    source_key text PRIMARY KEY CHECK (source_key ~ '^synthetic:[0-9]{2}$'),
    number bigint UNIQUE CHECK (number BETWEEN 9001 AND 9099),
    payload jsonb NOT NULL
);
CREATE TABLE r4_fixture.audit (
    outcome text NOT NULL CHECK (outcome IN ('accepted','source_conflict','number_conflict')),
    source_key text NOT NULL,
    original_key text NOT NULL REFERENCES r4_fixture.history,
    payload jsonb NOT NULL,
    UNIQUE (outcome,source_key,payload)
);

CREATE FUNCTION r4_fixture.ingest(p jsonb) RETURNS text
LANGUAGE plpgsql SET search_path=pg_catalog,r4_fixture AS $$
DECLARE prior history%ROWTYPE; k text := p->>'key'; n bigint := (p->>'number')::bigint;
        result text;
BEGIN
    -- Serialize fixture reconciliation so a conflicting replay cannot become a new row.
    LOCK TABLE history IN SHARE ROW EXCLUSIVE MODE;
    SELECT * INTO prior FROM history WHERE source_key=k;
    IF FOUND THEN
        IF prior.payload=p THEN RETURN 'existing'; END IF;
        result := 'source_conflict';
    ELSE
        SELECT * INTO prior FROM history WHERE number=n;
        IF FOUND THEN
            result := 'number_conflict';
        ELSE
            INSERT INTO history VALUES(k,n,p);
            prior.source_key := k;
            result := 'accepted';
        END IF;
    END IF;
    INSERT INTO audit VALUES(result,k,prior.source_key,p) ON CONFLICT DO NOTHING;
    RETURN result;
END $$;
REVOKE ALL ON SCHEMA r4_fixture FROM PUBLIC;
REVOKE ALL ON FUNCTION r4_fixture.ingest(jsonb) FROM PUBLIC;

CREATE VIEW r4_fixture.totals AS
SELECT bucket, approved, count(source_key) FILTER (WHERE occupied) AS consumed,
       0 AS reserved, count(source_key) FILTER (WHERE occupied AND state IN ('unknown','missing_evidence')) AS pending,
       count(source_key) FILTER (WHERE occupied IS NULL) AS unknown_occupation,
       approved-count(source_key) FILTER (WHERE occupied) AS remaining_after_known
FROM (VALUES ('root',5),('synthetic-A',3),('synthetic-B',2)) AS b(bucket,approved)
LEFT JOIN (
    SELECT source_key, payload->>'batch' AS batch, (payload->>'occupied')::boolean AS occupied,
           payload->>'state' AS state
    FROM r4_fixture.history
) h ON bucket='root' OR batch=bucket
GROUP BY bucket,approved;
COMMIT;
