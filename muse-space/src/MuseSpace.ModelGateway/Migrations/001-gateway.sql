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
    evidence_frozen boolean NOT NULL DEFAULT false,
    route_generation bigint NOT NULL DEFAULT 0 CHECK (route_generation >= 0),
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
    frozen_sha text NOT NULL CHECK (frozen_sha ~ '^[a-f0-9]{64}$'),
    input_version bigint NOT NULL DEFAULT 1 CHECK (input_version > 0),
    content_generation bigint NOT NULL DEFAULT 0 CHECK (content_generation >= 0),
    synthetic_content bytea NOT NULL CHECK (octet_length(synthetic_content) BETWEEN 1 AND 2048)
);
CREATE TABLE gateway.slot_access (
    slot_id uuid REFERENCES gateway.slot,
    principal text NOT NULL,
    PRIMARY KEY (slot_id,principal)
);
-- Client intake can request only ordinal one. Further attempts require independent approval.
CREATE TABLE gateway.request (
    id uuid PRIMARY KEY,
    slot_id uuid NOT NULL REFERENCES gateway.slot,
    attempt_ordinal integer NOT NULL DEFAULT 1 CHECK (attempt_ordinal > 0),
    previous_id uuid UNIQUE REFERENCES gateway.request,
    batch_id uuid NOT NULL REFERENCES gateway.batch,
    input_version bigint NOT NULL,
    content_generation bigint NOT NULL CHECK (content_generation >= 0),
    frozen_sha text NOT NULL CHECK (frozen_sha ~ '^[a-f0-9]{64}$'),
    owner_id text NOT NULL,
    state text NOT NULL CHECK (state IN ('queued','claimed','intent','unknown','ok','known_failure','cancelled','not_sent')),
    fence bigint NOT NULL DEFAULT 0 CHECK (fence >= 0),
    lease_until timestamptz,
    claim_generation bigint,
    number bigint UNIQUE CHECK (number > 0),
    intent_at timestamptz,
    CHECK ((number IS NULL) = (state IN ('queued','claimed','cancelled'))),
    CHECK ((intent_at IS NULL) = (number IS NULL)),
    UNIQUE (slot_id,attempt_ordinal),
    CHECK ((attempt_ordinal = 1) = (previous_id IS NULL)),
    CHECK ((state='claimed') = (lease_until IS NOT NULL AND claim_generation IS NOT NULL))
);
CREATE UNIQUE INDEX one_active_attempt_per_slot ON gateway.request(slot_id)
WHERE state IN ('queued','claimed','intent','unknown');
CREATE TABLE gateway.decision (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    request_id uuid NOT NULL REFERENCES gateway.request,
    action text NOT NULL CHECK (action IN ('not_sent','ok','known_failure','retry')),
    evidence_sha text NOT NULL CHECK (evidence_sha ~ '^[a-f0-9]{64}$'),
    binding_sha text NOT NULL CHECK (binding_sha ~ '^[a-f0-9]{64}$'),
    proposer text NOT NULL,
    proposed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    approver text CHECK (approver <> proposer),
    applied_at timestamptz,
    invalidated_at timestamptz,
    new_attempt_id uuid REFERENCES gateway.request,
    UNIQUE(request_id,action,evidence_sha),
    CHECK ((approver IS NULL) = (applied_at IS NULL)),
    CHECK (invalidated_at IS NULL OR applied_at IS NULL),
    CHECK (new_attempt_id IS NULL OR (action='retry' AND approver IS NOT NULL))
);
CREATE TABLE gateway.client_key (
    principal text NOT NULL,
    key text NOT NULL CHECK (length(key) BETWEEN 1 AND 120),
    request_id uuid NOT NULL REFERENCES gateway.request,
    PRIMARY KEY (principal,key)
);
CREATE TABLE gateway.audit (
    event_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    request_id uuid REFERENCES gateway.request,
    event text NOT NULL,
    actor text NOT NULL,
    db_principal text NOT NULL DEFAULT session_user,
    from_state text,
    to_state text NOT NULL,
    at timestamptz NOT NULL DEFAULT clock_timestamp(),
    number bigint,
    consumed_delta integer NOT NULL DEFAULT 0,
    reserved_delta integer NOT NULL DEFAULT 0,
    pending_delta integer NOT NULL DEFAULT 0,
    decision_id uuid REFERENCES gateway.decision,
    before_counts jsonb,
    after_counts jsonb
);

-- Generation is changed by the database even for fixture-owner route toggles.
-- An UPDATE of the singleton serializes with claim, begin_send and settle.
CREATE FUNCTION gateway.advance_route_generation()
RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, gateway AS $$
BEGIN
    NEW.route_generation := OLD.route_generation;
    IF NEW.enabled IS DISTINCT FROM OLD.enabled THEN
        NEW.route_generation := OLD.route_generation+1;
        INSERT INTO gateway.audit(event,actor,from_state,to_state)
        VALUES ('route_toggled',session_user,
            CASE WHEN OLD.enabled THEN 'enabled' ELSE 'paused' END,
            CASE WHEN NEW.enabled THEN 'enabled' ELSE 'paused' END);
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER route_generation BEFORE UPDATE OF enabled,route_generation ON gateway.budget
FOR EACH ROW EXECUTE FUNCTION gateway.advance_route_generation();

CREATE FUNCTION gateway.advance_content_generation()
RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, gateway AS $$
BEGIN
    NEW.content_generation := OLD.content_generation;
    IF ROW(NEW.batch_id,NEW.input_version,NEW.frozen_sha,NEW.synthetic_content)
      IS DISTINCT FROM ROW(OLD.batch_id,OLD.input_version,OLD.frozen_sha,OLD.synthetic_content) THEN
        NEW.content_generation := OLD.content_generation+1;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER content_generation BEFORE UPDATE ON gateway.slot
FOR EACH ROW EXECUTE FUNCTION gateway.advance_content_generation();

CREATE FUNCTION gateway.submit(p_actor text, p_key text, p_slot uuid, p_sha text)
RETURNS TABLE (code text, request_id uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q gateway.request%ROWTYPE; s gateway.slot%ROWTYPE;
    g gateway.budget%ROWTYPE; b gateway.batch%ROWTYPE; id_new uuid;
BEGIN
    SELECT * INTO g FROM gateway.budget WHERE singleton FOR UPDATE;
    -- Authorise before revealing slot, request or key existence.
    SELECT * INTO s FROM gateway.slot WHERE id=p_slot FOR SHARE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'not_found',NULL::uuid; RETURN; END IF;
    PERFORM 1 FROM gateway.slot_access x WHERE x.slot_id=p_slot AND x.principal=p_actor FOR SHARE;
    IF NOT FOUND THEN
        RETURN QUERY SELECT 'not_found',NULL::uuid; RETURN;
    END IF;
    IF p_sha IS DISTINCT FROM s.frozen_sha OR encode(sha256(s.synthetic_content),'hex') IS DISTINCT FROM p_sha THEN
        RETURN QUERY SELECT 'conflict',NULL::uuid; RETURN;
    END IF;
    SELECT a.* INTO q FROM gateway.client_key k JOIN gateway.request a ON a.id=k.request_id
        WHERE k.principal=p_actor AND k.key=p_key;
    IF FOUND THEN
        IF q.slot_id<>p_slot OR q.frozen_sha<>p_sha OR q.input_version<>s.input_version OR q.content_generation<>s.content_generation OR q.batch_id<>s.batch_id THEN
            RETURN QUERY SELECT 'conflict',NULL::uuid;
        ELSE
            RETURN QUERY SELECT 'existing',q.id;
        END IF;
        RETURN;
    END IF;
    SELECT * INTO q FROM gateway.request a WHERE a.slot_id=p_slot AND a.attempt_ordinal=1;
    IF FOUND THEN
        IF q.frozen_sha<>p_sha OR q.input_version<>s.input_version OR q.content_generation<>s.content_generation OR q.batch_id<>s.batch_id THEN
            RETURN QUERY SELECT 'conflict',NULL::uuid; RETURN;
        END IF;
        INSERT INTO gateway.client_key VALUES(p_actor,p_key,q.id);
        RETURN QUERY SELECT 'existing',q.id; RETURN;
    END IF;
    IF g.enabled IS DISTINCT FROM true OR g.evidence_frozen THEN
        RETURN QUERY SELECT 'paused',NULL::uuid; RETURN;
    END IF;
    SELECT * INTO STRICT b FROM gateway.batch WHERE id=s.batch_id FOR UPDATE;
    IF g.approved=g.consumed+g.reserved OR b.approved=b.consumed+b.reserved THEN
        RETURN QUERY SELECT 'capacity',NULL::uuid; RETURN;
    END IF;
    id_new := gen_random_uuid();
    INSERT INTO gateway.request(id,slot_id,batch_id,input_version,content_generation,frozen_sha,owner_id,state)
        VALUES(id_new,p_slot,s.batch_id,s.input_version,s.content_generation,p_sha,p_actor,'queued');
    INSERT INTO gateway.client_key VALUES(p_actor,p_key,id_new);
    UPDATE gateway.budget SET reserved=reserved+1 WHERE singleton;
    UPDATE gateway.batch SET reserved=reserved+1 WHERE id=s.batch_id;
    INSERT INTO gateway.audit(request_id,event,actor,to_state,reserved_delta) VALUES(id_new,'reserved',p_actor,'queued',1);
    RETURN QUERY SELECT 'queued',id_new;
END $$;

CREATE FUNCTION gateway.claim()
RETURNS TABLE (request_id uuid, token bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE g gateway.budget%ROWTYPE; q gateway.request%ROWTYPE; new_fence bigint;
BEGIN
    SELECT * INTO g FROM gateway.budget WHERE singleton FOR UPDATE;
    IF g.enabled IS DISTINCT FROM true OR g.evidence_frozen OR g.pending<>0 THEN RETURN; END IF;
    SELECT * INTO q FROM gateway.request r
      WHERE r.state='queued' OR (r.state='claimed' AND
        (r.lease_until<=clock_timestamp() OR r.claim_generation<>g.route_generation))
      ORDER BY r.id LIMIT 1 FOR UPDATE;
    IF NOT FOUND THEN RETURN; END IF;
    UPDATE gateway.request r SET state='claimed',fence=fence+1,
        claim_generation=g.route_generation,lease_until=clock_timestamp()+interval '10 seconds'
        WHERE r.id=q.id RETURNING fence INTO new_fence;
    INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state)
        VALUES(q.id,'claimed','dispatcher',q.state,'claimed');
    RETURN QUERY SELECT q.id,new_fence;
END $$;

CREATE FUNCTION gateway.begin_send(p_req uuid,p_fence bigint)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE g gateway.budget%ROWTYPE; q gateway.request%ROWTYPE; s gateway.slot%ROWTYPE;
    next_number bigint; denial text;
BEGIN
    SELECT * INTO g FROM gateway.budget WHERE singleton FOR UPDATE;
    IF g.enabled IS DISTINCT FROM true OR g.evidence_frozen OR g.pending<>0 THEN RETURN NULL; END IF;
    SELECT * INTO q FROM gateway.request WHERE id=p_req FOR UPDATE;
    IF NOT FOUND OR q.state<>'claimed' OR q.fence IS DISTINCT FROM p_fence
        OR q.claim_generation IS DISTINCT FROM g.route_generation
        OR q.lease_until IS NULL OR q.lease_until<=clock_timestamp() THEN RETURN NULL; END IF;
    SELECT * INTO STRICT s FROM gateway.slot WHERE id=q.slot_id FOR SHARE;
    PERFORM 1 FROM gateway.slot_access a WHERE a.slot_id=q.slot_id AND a.principal=q.owner_id FOR SHARE;
    IF NOT FOUND THEN denial := 'authorization_revoked';
    ELSIF s.batch_id<>q.batch_id OR s.input_version<>q.input_version OR s.content_generation<>q.content_generation
       OR s.frozen_sha<>q.frozen_sha
       OR encode(sha256(s.synthetic_content),'hex')<>q.frozen_sha THEN denial := 'frozen_input_changed';
    END IF;
    PERFORM 1 FROM gateway.batch WHERE id=q.batch_id FOR UPDATE;
    -- Row locks above can wait. Recheck the wall-clock lease at transition.
    IF q.lease_until<=clock_timestamp() THEN RETURN NULL; END IF;
    IF denial IS NOT NULL THEN
        UPDATE gateway.budget SET reserved=reserved-1 WHERE singleton;
        UPDATE gateway.batch SET reserved=reserved-1 WHERE id=q.batch_id;
        UPDATE gateway.request SET state='cancelled',lease_until=NULL,claim_generation=NULL WHERE id=p_req;
        INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,reserved_delta)
            VALUES(p_req,denial,'dispatcher','claimed','cancelled',-1);
        RETURN NULL;
    END IF;
    UPDATE gateway.budget SET reserved=reserved-1,consumed=consumed+1,last_number=last_number+1
        WHERE singleton RETURNING last_number INTO next_number;
    UPDATE gateway.batch SET reserved=reserved-1,consumed=consumed+1 WHERE id=q.batch_id;
    UPDATE gateway.request SET state='intent',number=next_number,intent_at=clock_timestamp(),
        lease_until=NULL,claim_generation=NULL WHERE id=p_req;
    INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,number,consumed_delta,reserved_delta)
        VALUES(p_req,'intent','dispatcher','claimed','intent',next_number,1,-1);
    RETURN next_number;
END $$;

-- A fraud/consistency stop is separate from the operator route switch. It
-- is deliberately one-way in the synthetic slice; later recovery requires design/approval.
CREATE FUNCTION gateway.freeze_evidence(p_req uuid,p_state text,p_reason text,p_actor text,
                                        p_number bigint,p_decision uuid DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog, gateway AS $$
BEGIN
    UPDATE gateway.budget SET evidence_frozen=true WHERE singleton;
    IF NOT EXISTS (SELECT FROM gateway.audit
                   WHERE request_id=p_req AND event=p_reason AND decision_id IS NOT DISTINCT FROM p_decision) THEN
        INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,number,decision_id)
        VALUES(p_req,p_reason,p_actor,p_state,p_state,p_number,p_decision);
    END IF;
END $$;

CREATE FUNCTION gateway.settle(p_req uuid,p_number bigint,p_result text)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q gateway.request%ROWTYPE; pd integer;
BEGIN
    IF p_result NOT IN ('unknown','ok','known_failure') OR p_result IS NULL THEN RETURN false; END IF;
    PERFORM 1 FROM gateway.budget WHERE singleton FOR UPDATE;
    SELECT * INTO q FROM gateway.request WHERE id=p_req FOR UPDATE;
    IF NOT FOUND OR q.number IS DISTINCT FROM p_number THEN RETURN false; END IF;
    IF q.state=p_result THEN RETURN true; END IF;
    IF p_result<>'unknown' AND q.state IN ('not_sent','ok','known_failure') THEN
        PERFORM gateway.freeze_evidence(q.id,q.state,'receipt_contradicts_final_'||p_result,'dispatcher',q.number);
        RETURN false;
    END IF;
    IF q.state NOT IN ('intent','unknown') THEN RETURN false; END IF;
    IF p_result<>'unknown' AND EXISTS (
        SELECT FROM gateway.decision d WHERE d.request_id=q.id AND d.action<>'retry' AND d.action<>p_result
    ) THEN
        -- Preserve the open decision as well as the contradictory receipt event.
        PERFORM gateway.freeze_evidence(q.id,q.state,'receipt_contradicts_proposal_'||p_result,'dispatcher',q.number);
        RETURN false;
    END IF;
    pd := CASE WHEN p_result='unknown' THEN 1 WHEN q.state='unknown' THEN -1 ELSE 0 END;
    UPDATE gateway.budget SET pending=pending+pd WHERE singleton;
    UPDATE gateway.batch SET pending=pending+pd WHERE id=q.batch_id;
    UPDATE gateway.request SET state=p_result WHERE id=p_req;
    INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,number,pending_delta)
        VALUES(p_req,p_result,'dispatcher',q.state,p_result,p_number,pd);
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
