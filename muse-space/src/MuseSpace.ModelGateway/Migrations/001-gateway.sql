-- Install only in a disposable, dedicated gateway database.
BEGIN;
CREATE SCHEMA gateway;
CREATE TABLE gateway.budget (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    approved integer NOT NULL CHECK (approved >= 0),
    consumed integer NOT NULL DEFAULT 0 CHECK (consumed >= 0),
    reserved integer NOT NULL DEFAULT 0 CHECK (reserved >= 0),
    pending integer NOT NULL DEFAULT 0 CHECK (pending BETWEEN 0 AND consumed),
    last_number bigint NOT NULL DEFAULT 0 CHECK (last_number >= 0),
    enabled boolean NOT NULL DEFAULT false,
    CHECK (consumed + reserved <= approved)
);
CREATE TABLE gateway.batch (
    id uuid PRIMARY KEY,
    approved integer NOT NULL CHECK (approved >= 0),
    consumed integer NOT NULL DEFAULT 0 CHECK (consumed >= 0),
    reserved integer NOT NULL DEFAULT 0 CHECK (reserved >= 0),
    pending integer NOT NULL DEFAULT 0 CHECK (pending BETWEEN 0 AND consumed),
    CHECK (consumed + reserved <= approved)
);
CREATE TABLE gateway.slot (
    id uuid PRIMARY KEY,
    batch_id uuid NOT NULL REFERENCES gateway.batch,
    frozen_sha text NOT NULL CHECK (frozen_sha ~ '^[a-f0-9]{64}$')
);
CREATE TABLE gateway.slot_access (
    slot_id uuid REFERENCES gateway.slot,
    principal text NOT NULL,
    PRIMARY KEY (slot_id,principal)
);
-- Phase one: only a single approved attempt per slot; no retry authorization endpoint.
CREATE TABLE gateway.request (
    id uuid PRIMARY KEY,
    slot_id uuid NOT NULL UNIQUE REFERENCES gateway.slot,
    frozen_sha text NOT NULL CHECK (frozen_sha ~ '^[a-f0-9]{64}$'),
    owner_id text NOT NULL,
    state text NOT NULL CHECK (state IN ('queued','claimed','intent','unknown','ok','known_failure','cancelled','not_sent')),
    fence bigint NOT NULL DEFAULT 0 CHECK (fence >= 0),
    lease_until timestamptz,
    number bigint UNIQUE CHECK (number > 0),
    intent_at timestamptz,
    CHECK ((number IS NULL) = (state IN ('queued','claimed','cancelled'))),
    CHECK ((intent_at IS NULL) = (number IS NULL))
);
CREATE TABLE gateway.client_key (
    principal text NOT NULL,
    key text NOT NULL CHECK (length(key) BETWEEN 1 AND 120),
    request_id uuid NOT NULL REFERENCES gateway.request,
    PRIMARY KEY (principal,key)
);
CREATE TABLE gateway.audit (
    event_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    request_id uuid NOT NULL REFERENCES gateway.request,
    event text NOT NULL,
    actor text NOT NULL,
    at timestamptz NOT NULL DEFAULT clock_timestamp(),
    number bigint,
    consumed_delta integer NOT NULL DEFAULT 0,
    reserved_delta integer NOT NULL DEFAULT 0,
    pending_delta integer NOT NULL DEFAULT 0
);

CREATE FUNCTION gateway.submit(p_actor text, p_key text, p_slot uuid, p_sha text)
RETURNS TABLE (code text, request_id uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q gateway.request%ROWTYPE; s gateway.slot%ROWTYPE;
    g gateway.budget%ROWTYPE; b gateway.batch%ROWTYPE; id_new uuid;
BEGIN
    -- Authorise before revealing slot, request or key existence.
    IF NOT EXISTS (SELECT FROM gateway.slot_access x WHERE x.slot_id=p_slot AND x.principal=p_actor) THEN
        RETURN QUERY SELECT 'not_found',NULL::uuid; RETURN;
    END IF;
    SELECT * INTO STRICT s FROM gateway.slot WHERE id=p_slot;
    IF p_sha IS DISTINCT FROM s.frozen_sha THEN
        RETURN QUERY SELECT 'conflict',NULL::uuid; RETURN;
    END IF;
    SELECT * INTO g FROM gateway.budget WHERE singleton FOR UPDATE;
    SELECT a.* INTO q FROM gateway.client_key k JOIN gateway.request a ON a.id=k.request_id
        WHERE k.principal=p_actor AND k.key=p_key;
    IF FOUND THEN
        IF q.slot_id<>p_slot OR q.frozen_sha<>p_sha THEN
            RETURN QUERY SELECT 'conflict',NULL::uuid;
        ELSE
            RETURN QUERY SELECT 'existing',q.id;
        END IF;
        RETURN;
    END IF;
    SELECT * INTO q FROM gateway.request a WHERE a.slot_id=p_slot;
    IF FOUND THEN
        INSERT INTO gateway.client_key VALUES(p_actor,p_key,q.id);
        RETURN QUERY SELECT 'existing',q.id; RETURN;
    END IF;
    IF g.enabled IS DISTINCT FROM true THEN
        RETURN QUERY SELECT 'paused',NULL::uuid; RETURN;
    END IF;
    SELECT * INTO STRICT b FROM gateway.batch WHERE id=s.batch_id FOR UPDATE;
    IF g.approved=g.consumed+g.reserved OR b.approved=b.consumed+b.reserved THEN
        RETURN QUERY SELECT 'capacity',NULL::uuid; RETURN;
    END IF;
    id_new := gen_random_uuid();
    INSERT INTO gateway.request(id,slot_id,frozen_sha,owner_id,state)
        VALUES(id_new,p_slot,p_sha,p_actor,'queued');
    INSERT INTO gateway.client_key VALUES(p_actor,p_key,id_new);
    UPDATE gateway.budget SET reserved=reserved+1 WHERE singleton;
    UPDATE gateway.batch SET reserved=reserved+1 WHERE id=s.batch_id;
    INSERT INTO gateway.audit(request_id,event,actor,reserved_delta) VALUES(id_new,'reserved',p_actor,1);
    RETURN QUERY SELECT 'queued',id_new;
END $$;

CREATE FUNCTION gateway.claim()
RETURNS TABLE (request_id uuid, token bigint)
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
    WITH candidate AS (
        SELECT q.id FROM gateway.request q
        WHERE (q.state='queued' OR (q.state='claimed' AND q.lease_until<=clock_timestamp()))
          AND EXISTS (SELECT FROM gateway.budget WHERE singleton AND enabled)
        ORDER BY q.id LIMIT 1 FOR UPDATE SKIP LOCKED
    ), taken AS (
        UPDATE gateway.request q SET state='claimed',fence=fence+1,
            lease_until=clock_timestamp()+interval '10 seconds'
        FROM candidate c WHERE q.id=c.id RETURNING q.id,q.fence
    ), logged AS (
        INSERT INTO gateway.audit(request_id,event,actor)
        SELECT id,'claimed','dispatcher' FROM taken
    )
    SELECT id,fence FROM taken
$$;

CREATE FUNCTION gateway.begin_send(p_req uuid,p_fence bigint)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE yes boolean; next_number bigint; b_id uuid; q gateway.request%ROWTYPE;
BEGIN
    SELECT enabled INTO yes FROM gateway.budget WHERE singleton FOR UPDATE;
    IF yes IS DISTINCT FROM true THEN RETURN NULL; END IF;
    SELECT * INTO q FROM gateway.request WHERE id=p_req FOR UPDATE;
    IF NOT FOUND OR q.state<>'claimed' OR q.fence IS DISTINCT FROM p_fence
        OR q.lease_until IS NULL OR q.lease_until<=clock_timestamp() THEN RETURN NULL; END IF;
    SELECT batch_id INTO STRICT b_id FROM gateway.slot
        WHERE id=q.slot_id AND frozen_sha=q.frozen_sha;
    UPDATE gateway.budget SET reserved=reserved-1,consumed=consumed+1,last_number=last_number+1
        WHERE singleton RETURNING last_number INTO next_number;
    UPDATE gateway.batch SET reserved=reserved-1,consumed=consumed+1 WHERE id=b_id;
    UPDATE gateway.request SET state='intent',number=next_number,intent_at=clock_timestamp(),lease_until=NULL WHERE id=p_req;
    INSERT INTO gateway.audit(request_id,event,actor,number,consumed_delta,reserved_delta)
        VALUES(p_req,'intent','dispatcher',next_number,1,-1);
    RETURN next_number;
END $$;

CREATE FUNCTION gateway.settle(p_req uuid,p_number bigint,p_result text)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q gateway.request%ROWTYPE; b_id uuid; pd integer;
BEGIN
    IF p_result NOT IN ('unknown','ok','known_failure') OR p_result IS NULL THEN RETURN false; END IF;
    PERFORM 1 FROM gateway.budget WHERE singleton FOR UPDATE;
    SELECT * INTO q FROM gateway.request WHERE id=p_req FOR UPDATE;
    IF NOT FOUND OR q.number IS DISTINCT FROM p_number THEN RETURN false; END IF;
    IF q.state=p_result THEN RETURN true; END IF;
    IF q.state NOT IN ('intent','unknown') THEN RETURN false; END IF;
    SELECT batch_id INTO STRICT b_id FROM gateway.slot WHERE id=q.slot_id;
    pd := CASE WHEN p_result='unknown' THEN 1 WHEN q.state='unknown' THEN -1 ELSE 0 END;
    UPDATE gateway.budget SET pending=pending+pd WHERE singleton;
    UPDATE gateway.batch SET pending=pending+pd WHERE id=b_id;
    UPDATE gateway.request SET state=p_result WHERE id=p_req;
    INSERT INTO gateway.audit(request_id,event,actor,number,pending_delta)
        VALUES(p_req,p_result,'dispatcher',p_number,pd);
    RETURN true;
END $$;

CREATE FUNCTION gateway.expire_intents()
RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q record; total integer := 0;
BEGIN
    PERFORM 1 FROM gateway.budget WHERE singleton FOR UPDATE;
    FOR q IN SELECT id,number FROM gateway.request
      WHERE state='intent' AND intent_at<clock_timestamp()-interval '30 seconds' LOOP
        IF gateway.settle(q.id,q.number,'unknown') THEN total:=total+1; END IF;
    END LOOP;
    RETURN total;
END $$;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA gateway FROM PUBLIC;
COMMIT;
