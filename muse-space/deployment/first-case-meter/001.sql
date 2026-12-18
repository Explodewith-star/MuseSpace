-- Dedicated empty trial meter ONLY. Run once as its trusted owner; never in the application DB.
-- Supply no LOGIN credentials here. The DBA may grant reader or writer membership to
-- different dedicated login principals. Neither receives access to tables or issuance.
BEGIN;
CREATE ROLE first_case_meter_reader NOLOGIN;
CREATE ROLE first_case_meter_writer NOLOGIN;
CREATE ROLE first_case_meter_owner NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
DO $$BEGIN EXECUTE format('GRANT CREATE ON DATABASE %I TO first_case_meter_owner', current_database()); END$$;
SET LOCAL ROLE first_case_meter_owner;
CREATE SCHEMA first_case_meter;
REVOKE ALL ON SCHEMA first_case_meter FROM PUBLIC;
CREATE DOMAIN first_case_meter.sha AS text CHECK (VALUE ~ '^[0-9a-f]{64}$' AND VALUE <> repeat('0',64));
CREATE TABLE first_case_meter.grant_one (
 storage uuid NOT NULL, batch uuid PRIMARY KEY, proof first_case_meter.sha NOT NULL,
 run uuid NOT NULL UNIQUE, task uuid NOT NULL UNIQUE, owner_id uuid NOT NULL,
 project uuid NOT NULL, chapter uuid NOT NULL, projection first_case_meter.sha NOT NULL,
 model text NOT NULL CHECK (model ~ '^[A-Za-z0-9._-]{1,150}$'),
 target text NOT NULL CHECK (target IN ('https://api.deepseek.com/chat/completions','https://api.deepseek.com/v1/chat/completions')),
 credential first_case_meter.sha NOT NULL, max_output integer NOT NULL CHECK(max_output BETWEEN 1 AND 20000),
 admit_until timestamptz NOT NULL CHECK(isfinite(admit_until)),
 approved_cost_ceiling numeric NOT NULL CHECK(approved_cost_ceiling > 0 AND approved_cost_ceiling < 'Infinity'::numeric),
 reservation_cost numeric NOT NULL CHECK(reservation_cost > 0 AND reservation_cost <= approved_cost_ceiling)
);
CREATE TABLE first_case_meter.intent (
 batch uuid PRIMARY KEY REFERENCES first_case_meter.grant_one, attempt uuid UNIQUE NOT NULL DEFAULT gen_random_uuid(),
 binding jsonb NOT NULL, state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','uncertain','settled')),
 inp integer, outp integer, response_hash first_case_meter.sha
);
CREATE FUNCTION first_case_meter.read_one_writer(s uuid,b uuid,h text,r uuid,t uuid,o uuid,p uuid,c uuid,x text,m text,z text,k text)
RETURNS TABLE(max_output integer,admit_until timestamptz) LANGUAGE sql VOLATILE STRICT SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
 SELECT g.max_output,g.admit_until FROM first_case_meter.grant_one g
 WHERE (g.storage,g.batch,g.proof,g.run,g.task,g.owner_id,g.project,g.chapter,g.projection,g.model,g.target,g.credential)
 = (s,b,h,r,t,o,p,c,x,m,z,k) AND clock_timestamp()<g.admit_until
 AND NOT EXISTS(SELECT 1 FROM first_case_meter.intent i WHERE i.batch=b)
$$;
CREATE FUNCTION first_case_meter.begin_intent(s uuid,b uuid,h text,j jsonb)
RETURNS TABLE(attempt_id uuid,send_by timestamptz) LANGUAGE sql VOLATILE STRICT SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
 WITH eligible AS (
 SELECT g.batch,g.admit_until FROM first_case_meter.grant_one g WHERE g.storage=s AND g.batch=b AND g.proof=h
 AND clock_timestamp()<g.admit_until AND current_setting('synchronous_commit')='on'
 AND jsonb_typeof(j->'payload')='string' AND (j->>'payload') ~ '^[0-9a-f]{64}$' AND j->>'payload' <> repeat('0',64)
 AND j=jsonb_build_object('run',g.run,'task',g.task,'owner',g.owner_id,'project',g.project,'chapter',g.chapter,
  'projection',g.projection,'slot',1,'purpose','writer','model',g.model,'target',g.target,'credential',g.credential,
  'payload',j->>'payload','max_output',g.max_output)
 ), taken AS (
 INSERT INTO first_case_meter.intent(batch,binding) SELECT batch,j FROM eligible
 ON CONFLICT(batch) DO NOTHING RETURNING attempt,batch)
 SELECT t.attempt,e.admit_until FROM taken t JOIN eligible e ON t.batch=e.batch
$$;
CREATE FUNCTION first_case_meter.record_receipt(s uuid,b uuid,h text,j jsonb,a uuid,n integer,u integer,d text)
RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE i first_case_meter.intent%ROWTYPE; lim integer; uncertain boolean := n IS NULL AND u IS NULL AND d IS NULL;
BEGIN
 IF current_setting('synchronous_commit')<>'on' THEN RETURN false; END IF;
 SELECT g.max_output INTO lim FROM first_case_meter.grant_one g WHERE g.storage=s AND g.batch=b AND g.proof=h;
 IF NOT FOUND THEN RETURN false; END IF;
 SELECT q.* INTO i FROM first_case_meter.intent q WHERE q.batch=b AND q.attempt=a AND q.binding=j FOR UPDATE;
 IF NOT FOUND THEN RETURN false; END IF;
 IF uncertain THEN
   IF i.state='pending' THEN UPDATE first_case_meter.intent SET state='uncertain' WHERE batch=b; END IF;
   RETURN i.state IN ('pending','uncertain');
 END IF;
 IF n IS NULL OR n<=0 OR u IS NULL OR u NOT BETWEEN 0 AND lim OR d IS NULL OR d !~ '^[0-9a-f]{64}$' OR d=repeat('0',64) THEN RETURN false; END IF;
 IF i.state='settled' THEN RETURN (i.inp,i.outp,i.response_hash)=(n,u,d); END IF;
 IF i.state<>'pending' THEN RETURN false; END IF;
 UPDATE first_case_meter.intent SET state='settled',inp=n,outp=u,response_hash=d WHERE batch=b;
 RETURN true;
END $$;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA first_case_meter FROM PUBLIC;
REVOKE ALL ON ALL TABLES IN SCHEMA first_case_meter FROM PUBLIC;
GRANT USAGE ON SCHEMA first_case_meter TO first_case_meter_reader,first_case_meter_writer;
GRANT EXECUTE ON FUNCTION first_case_meter.read_one_writer(uuid,uuid,text,uuid,uuid,uuid,uuid,uuid,text,text,text,text) TO first_case_meter_reader,first_case_meter_writer;
GRANT EXECUTE ON FUNCTION first_case_meter.begin_intent(uuid,uuid,text,jsonb),first_case_meter.record_receipt(uuid,uuid,text,jsonb,uuid,integer,integer,text) TO first_case_meter_writer;
RESET ROLE;
DO $$BEGIN EXECUTE format('REVOKE CREATE ON DATABASE %I FROM first_case_meter_owner', current_database()); END$$;
COMMIT;
