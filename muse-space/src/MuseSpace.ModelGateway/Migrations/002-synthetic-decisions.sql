-- Disposable synthetic fixture only. Operators use distinct DB login identities;
-- the web/dispatcher account never receives these function grants.
BEGIN;
CREATE FUNCTION gateway.bind_decision(p_req gateway.request,p_action text,p_evidence text)
RETURNS text LANGUAGE sql STABLE SET search_path = pg_catalog, gateway AS $$
    SELECT encode(sha256(convert_to(jsonb_build_array(
        'gateway.synthetic.decision.v1',p_req.id,p_req.slot_id,p_req.attempt_ordinal,
        p_req.previous_id,p_req.number,p_req.state,p_req.frozen_sha,p_req.input_version,
        p_req.batch_id,p_req.content_generation,p_req.owner_id,p_action,p_evidence)::text,'UTF8')),'hex')
$$;

CREATE FUNCTION gateway.propose(p_req uuid,p_action text,p_evidence text)
RETURNS TABLE(code text, decision_id uuid, binding_sha text)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q gateway.request%ROWTYPE; d gateway.decision%ROWTYPE; g gateway.budget%ROWTYPE;
    new_id uuid; new_binding text;
BEGIN
    IF NOT pg_has_role(session_user,'gateway_proposal','MEMBER') OR
           pg_has_role(session_user,'gateway_review','MEMBER') THEN
        RETURN QUERY SELECT 'forbidden',NULL::uuid,NULL::text; RETURN;
    END IF;
    IF p_action IS NULL OR p_action NOT IN ('not_sent','ok','known_failure','retry') OR
       p_evidence IS NULL OR p_evidence !~ '^[a-f0-9]{64}$' THEN
        RETURN QUERY SELECT 'invalid',NULL::uuid,NULL::text; RETURN;
    END IF;
    SELECT * INTO g FROM gateway.budget WHERE singleton FOR UPDATE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'paused',NULL::uuid,NULL::text; RETURN; END IF;
    SELECT * INTO q FROM gateway.request WHERE id=p_req FOR UPDATE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'not_found',NULL::uuid,NULL::text; RETURN; END IF;
    SELECT * INTO d FROM gateway.decision x
        WHERE x.request_id=p_req AND x.action=p_action AND x.evidence_sha=p_evidence;
    IF FOUND THEN
        IF d.proposer<>session_user THEN
            RETURN QUERY SELECT 'existing',NULL::uuid,NULL::text;
        ELSE
            RETURN QUERY SELECT 'existing',d.id,d.binding_sha;
        END IF;
        RETURN;
    END IF;
    IF (p_action='retry' AND q.state NOT IN ('not_sent','known_failure')) OR
       (p_action<>'retry' AND q.state<>'unknown') THEN
        RETURN QUERY SELECT 'invalid_state',NULL::uuid,NULL::text; RETURN;
    END IF;
    new_binding := gateway.bind_decision(q,p_action,p_evidence);
    INSERT INTO gateway.decision(request_id,action,evidence_sha,binding_sha,proposer)
        VALUES(p_req,p_action,p_evidence,new_binding,session_user) RETURNING id INTO new_id;
    INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,number,decision_id)
        VALUES(p_req,'decision_proposed',session_user,q.state,q.state,q.number,new_id);
    IF EXISTS (
        SELECT FROM gateway.decision x WHERE x.request_id=p_req AND x.id<>new_id
          AND (x.action='retry')=(p_action='retry')
    ) THEN
        PERFORM gateway.freeze_evidence(q.id,q.state,'conflicting_decision_evidence',session_user,q.number,new_id);
        RETURN QUERY SELECT 'evidence_conflict',new_id,new_binding; RETURN;
    END IF;
    RETURN QUERY SELECT 'proposed',new_id,new_binding;
END $$;

CREATE FUNCTION gateway.invalidate_decision(p_decision uuid,p_req gateway.request,p_reason text)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog, gateway AS $$
BEGIN
    UPDATE gateway.decision SET invalidated_at=clock_timestamp() WHERE id=p_decision;
    INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,number,decision_id)
        VALUES(p_req.id,p_reason,session_user,p_req.state,p_req.state,p_req.number,p_decision);
END $$;

CREATE FUNCTION gateway.approve(p_decision uuid,p_binding text)
RETURNS TABLE(code text, attempt_id uuid)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, gateway AS $$
DECLARE q gateway.request%ROWTYPE; d gateway.decision%ROWTYPE; s gateway.slot%ROWTYPE;
    g gateway.budget%ROWTYPE; b gateway.batch%ROWTYPE; new_id uuid;
    before_snapshot jsonb; after_snapshot jsonb; cd integer := 0; rd integer := 0; pd integer := 0;
    target_state text;
BEGIN
    IF NOT pg_has_role(session_user,'gateway_review','MEMBER') OR
           pg_has_role(session_user,'gateway_proposal','MEMBER') THEN
        RETURN QUERY SELECT 'forbidden',NULL::uuid; RETURN;
    END IF;
    SELECT * INTO g FROM gateway.budget WHERE singleton FOR UPDATE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'paused',NULL::uuid; RETURN; END IF;
    SELECT * INTO d FROM gateway.decision WHERE id=p_decision FOR UPDATE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'not_found',NULL::uuid; RETURN; END IF;
    IF d.proposer=session_user THEN RETURN QUERY SELECT 'forbidden',NULL::uuid; RETURN; END IF;
    IF p_binding IS DISTINCT FROM d.binding_sha THEN
        RETURN QUERY SELECT 'binding_mismatch',NULL::uuid; RETURN;
    END IF;
    IF d.applied_at IS NOT NULL THEN
        RETURN QUERY SELECT 'already_applied',d.new_attempt_id; RETURN;
    END IF;
    IF d.invalidated_at IS NOT NULL THEN RETURN QUERY SELECT 'stale',NULL::uuid; RETURN; END IF;
    SELECT * INTO STRICT q FROM gateway.request WHERE id=d.request_id FOR UPDATE;
    IF NOT pg_has_role(d.proposer,'gateway_proposal','MEMBER') OR
           pg_has_role(d.proposer,'gateway_review','MEMBER') THEN
        PERFORM gateway.invalidate_decision(d.id,q,'decision_proposer_not_authorized');
        RETURN QUERY SELECT 'proposer_not_authorized',NULL::uuid; RETURN;
    END IF;
    IF gateway.bind_decision(q,d.action,d.evidence_sha) IS DISTINCT FROM d.binding_sha THEN
        PERFORM gateway.invalidate_decision(d.id,q,'decision_binding_stale');
        RETURN QUERY SELECT 'stale',NULL::uuid; RETURN;
    END IF;
    IF g.evidence_frozen THEN RETURN QUERY SELECT 'evidence_frozen',NULL::uuid; RETURN; END IF;
    SELECT * INTO STRICT b FROM gateway.batch WHERE id=q.batch_id FOR UPDATE;
    target_state := q.state;

    IF d.action='retry' THEN
        IF q.state NOT IN ('not_sent','known_failure') OR
           EXISTS (SELECT FROM gateway.request r WHERE r.previous_id=q.id) THEN
            RETURN QUERY SELECT 'invalid_state',NULL::uuid; RETURN;
        END IF;
        IF NOT g.enabled OR g.pending<>0 THEN RETURN QUERY SELECT 'paused',NULL::uuid; RETURN; END IF;
        SELECT * INTO STRICT s FROM gateway.slot WHERE id=q.slot_id FOR SHARE;
        PERFORM 1 FROM gateway.slot_access a WHERE a.slot_id=q.slot_id AND a.principal=q.owner_id FOR SHARE;
        IF NOT FOUND OR s.batch_id<>q.batch_id OR s.input_version<>q.input_version OR
            s.content_generation<>q.content_generation OR s.frozen_sha<>q.frozen_sha OR encode(sha256(s.synthetic_content),'hex')<>q.frozen_sha THEN
            PERFORM gateway.invalidate_decision(d.id,q,'decision_slot_changed');
            RETURN QUERY SELECT 'slot_changed',NULL::uuid; RETURN;
        END IF;
        IF g.approved=g.consumed+g.reserved OR b.approved=b.consumed+b.reserved THEN
            RETURN QUERY SELECT 'capacity',NULL::uuid; RETURN;
        END IF;
        new_id := gen_random_uuid();
        INSERT INTO gateway.request(id,slot_id,attempt_ordinal,previous_id,batch_id,input_version,content_generation,frozen_sha,owner_id,state)
            VALUES(new_id,q.slot_id,q.attempt_ordinal+1,q.id,q.batch_id,q.input_version,q.content_generation,q.frozen_sha,q.owner_id,'queued');
        rd := 1;
    ELSE
        IF q.state<>'unknown' THEN RETURN QUERY SELECT 'invalid_state',NULL::uuid; RETURN; END IF;
        pd := -1;
        IF d.action='not_sent' THEN cd := -1; END IF;
        target_state := d.action;
        UPDATE gateway.request SET state=target_state WHERE id=q.id;
    END IF;

    before_snapshot := jsonb_build_object(
        'root',jsonb_build_array(g.approved,g.consumed,g.reserved,g.pending,g.last_number),
        'batch',jsonb_build_array(b.approved,b.consumed,b.reserved,b.pending));
    UPDATE gateway.budget SET consumed=consumed+cd,reserved=reserved+rd,pending=pending+pd WHERE singleton;
    UPDATE gateway.batch x SET consumed=consumed+cd,reserved=reserved+rd,pending=pending+pd WHERE x.id=q.batch_id;
    after_snapshot := jsonb_build_object(
        'root',jsonb_build_array(g.approved,g.consumed+cd,g.reserved+rd,g.pending+pd,g.last_number),
        'batch',jsonb_build_array(b.approved,b.consumed+cd,b.reserved+rd,b.pending+pd));
    UPDATE gateway.decision SET approver=session_user,applied_at=clock_timestamp(),new_attempt_id=new_id WHERE id=d.id;
    INSERT INTO gateway.audit(request_id,event,actor,from_state,to_state,number,
        consumed_delta,reserved_delta,pending_delta,decision_id,before_counts,after_counts)
        VALUES(q.id,'approved_'||d.action,session_user,q.state,target_state,q.number,cd,0,pd,d.id,before_snapshot,after_snapshot);
    IF new_id IS NOT NULL THEN
        INSERT INTO gateway.audit(request_id,event,actor,to_state,reserved_delta,decision_id)
            VALUES(new_id,'approved_attempt_reserved',session_user,'queued',rd,d.id);
    END IF;
    RETURN QUERY SELECT 'applied',new_id;
END $$;

REVOKE ALL ON FUNCTION gateway.bind_decision(gateway.request,text,text),gateway.propose(uuid,text,text),
    gateway.approve(uuid,text),gateway.invalidate_decision(uuid,gateway.request,text) FROM PUBLIC;
COMMIT;
