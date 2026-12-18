-- Fresh isolated database with 001.sql already applied; synthetic-only seed rolls back.
BEGIN;
INSERT INTO first_case_meter.grant_one VALUES
 ('00000000-0000-0000-0000-000000000001','00000000-0000-0000-0000-000000000002', repeat('a',64),
  '00000000-0000-0000-0000-000000000003','00000000-0000-0000-0000-000000000004','00000000-0000-0000-0000-000000000005',
  '00000000-0000-0000-0000-000000000006','00000000-0000-0000-0000-000000000007',repeat('b',64),'fake',
  'https://api.deepseek.com/chat/completions',repeat('c',64),100,clock_timestamp()+interval '2 minutes',1,1);
DO $$
DECLARE g first_case_meter.grant_one%ROWTYPE; bind jsonb; id uuid;
BEGIN
 SELECT * INTO STRICT g FROM first_case_meter.grant_one;
 bind=jsonb_build_object('run',g.run,'task',g.task,'owner',g.owner_id,'project',g.project,'chapter',g.chapter,'projection',g.projection,
 'slot',1,'purpose','writer','model',g.model,'target',g.target,'credential',g.credential,'payload',repeat('d',64),'max_output',100);
 SET LOCAL ROLE first_case_meter_reader;
 ASSERT has_table_privilege(current_user,'first_case_meter.intent','INSERT')=false;
 ASSERT has_function_privilege(current_user,'first_case_meter.begin_intent(uuid,uuid,text,jsonb)','execute')=false;
 ASSERT (SELECT count(*)=1 FROM first_case_meter.read_one_writer(g.storage,g.batch,g.proof,g.run,g.task,g.owner_id,g.project,g.chapter,g.projection,g.model,g.target,g.credential));
 ASSERT (SELECT count(*)=0 FROM first_case_meter.read_one_writer(g.storage,g.batch,g.proof,g.run,g.task,g.owner_id,g.project,g.chapter,g.projection,'wrong',g.target,g.credential));
 RESET ROLE;
 SET LOCAL ROLE first_case_meter_writer;
 ASSERT (SELECT count(*)=0 FROM first_case_meter.begin_intent(g.storage,g.batch,g.proof,bind||'{"slot":2}'::jsonb));
 SELECT attempt_id INTO STRICT id FROM first_case_meter.begin_intent(g.storage,g.batch,g.proof,bind);
 ASSERT (SELECT count(*)=0 FROM first_case_meter.begin_intent(g.storage,g.batch,g.proof,bind));
 ASSERT (SELECT count(*)=0 FROM first_case_meter.read_one_writer(g.storage,g.batch,g.proof,g.run,g.task,g.owner_id,g.project,g.chapter,g.projection,g.model,g.target,g.credential));
 ASSERT NOT first_case_meter.record_receipt(g.storage,g.batch,g.proof,bind,id,1,101,repeat('e',64));
 ASSERT first_case_meter.record_receipt(g.storage,g.batch,g.proof,bind,id,1,90,repeat('e',64));
 ASSERT first_case_meter.record_receipt(g.storage,g.batch,g.proof,bind,id,1,90,repeat('e',64));
 ASSERT NOT first_case_meter.record_receipt(g.storage,g.batch,g.proof,bind,id,NULL,NULL,NULL);
 ASSERT NOT first_case_meter.record_receipt(g.storage,g.batch,g.proof,bind,id,1,80,repeat('e',64));
 RESET ROLE;
 ASSERT (SELECT count(*)=1 AND min(state)='settled' FROM first_case_meter.intent);
END $$;
ROLLBACK;
