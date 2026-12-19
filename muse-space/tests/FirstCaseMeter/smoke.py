#!/usr/bin/env python3
"""Fresh TLS loopback PG17 only. Build API + seed first. Never uses inherited DB/provider settings."""
import concurrent.futures, hashlib, json, os, pathlib, secrets, socket, subprocess, tempfile, uuid
from scoped_tls import ALIAS, certificate, clone_server, forward
P=pathlib.Path
ROOT=P(__file__).resolve().parents[2]
API=ROOT/'src/MuseSpace.Api/bin/Debug/net10.0/MuseSpace.Api.dll'
SEED=P(__file__).resolve().parent/'seed/bin/Debug/net10.0/Seed.dll'
def run(args,env,**kw):
    return subprocess.run(args,env=env,text=True,capture_output=True,**kw)
def must(args,env,**kw):
    r=run(args,env,**kw)
    if r.returncode: raise RuntimeError(f'{P(args[0]).name} failed: '+r.stderr[-1300:])
    return r.stdout.strip()
def go(d, after_provision=None, scoped_only=False):
    d=P(d); pw=secrets.token_hex(20); (d/'pw').write_text(pw); (d/'pw').chmod(0o600)
    env={k:v for k,v in os.environ.items() if k in ('PATH','LD_LIBRARY_PATH','DOTNET_ROOT','DOTNET_CLI_HOME','XDG_DATA_HOME','XDG_RUNTIME_DIR','HOME','LC_ALL','LANG')}
    def free_port():
        with socket.socket() as sock:
            sock.bind(('127.0.0.1',0))
            return sock.getsockname()[1]
    port=free_port()
    env.update(PGHOST='127.0.0.1',PGPORT=str(port),PGUSER='fixture_admin',PGDATABASE='postgres',PGPASSWORD=pw)
    def sql(db,s):
        return must(['psql','-XAtq','-v','ON_ERROR_STOP=1','-d',db],env,input=s)
    def conn(db,user,scoped=False,target_port=None,host=None):
        host=host or (ALIAS if scoped else '127.0.0.1')
        return f'Host={host};Port={target_port or port};Database={db};Username={user};Password={pw};SSL Mode=VerifyFull;Root Certificate={ca};Timeout=3'
    share=os.environ.get('MUSE_TEST_PG_SHARE')
    must(['initdb','-D',str(d/'data'),'-U','fixture_admin','-A','scram-sha-256','--pwfile='+str(d/'pw')]+(['-L',share] if share else []),env)
    def local(args): return must(args,env)
    ca,leaf,key=certificate(local,d,'correct','intended',create_ca=True)
    dns=d/'fixture-dns.so'
    local(['cc','-shared','-fPIC','-O2','-Wall','-Wextra','-Werror',
           str(P(__file__).with_name('fixture_dns.c')),'-o',str(dns),'-ldl'])
    with open(d/'data/postgresql.conf','a') as f:
        f.write(f"\nlisten_addresses='127.0.0.1'\nunix_socket_directories=''\nport={port}\nssl=on\nssl_cert_file='{leaf}'\nssl_key_file='{key}'\n")
    def start(): local(['pg_ctl','-D',str(d/'data'),'-l',str(d/'server.log'),'-w','start'])
    start()
    alt=None
    try:
        # Each database has a different owner, reader/writer are neither owner nor superuser.
        sql('postgres',f"CREATE ROLE fixture_app LOGIN PASSWORD '{pw}'; CREATE ROLE fixture_meter_owner; CREATE ROLE fixture_operator LOGIN PASSWORD '{pw}'; CREATE ROLE fixture_reader LOGIN PASSWORD '{pw}'; CREATE ROLE fixture_writer LOGIN PASSWORD '{pw}'; CREATE DATABASE fixture_app OWNER fixture_app; CREATE DATABASE fixture_meter OWNER fixture_meter_owner;")
        sql('fixture_app','CREATE EXTENSION vector;')
        sql('fixture_meter',(ROOT/'deployment/first-case-meter/001.sql').read_text())
        sql('fixture_meter','GRANT first_case_meter_reader TO fixture_reader; GRANT first_case_meter_writer TO fixture_writer;')
        if after_provision is None:
            sql('fixture_meter',(ROOT/'tests/FirstCaseMeter/contract.sql').read_text())
        manifest=d/'synthetic-manifest.json'; e=dict(env,MUSE_TEST_APP_CONNECTION=conn('fixture_app','fixture_app'),LD_PRELOAD=str(dns))
        must(['dotnet',str(SEED),str(manifest)],e)
        sql('fixture_app','GRANT USAGE ON SCHEMA public TO fixture_operator; GRANT SELECT ON story_projects,outline_chains,story_outlines,chapters,background_tasks TO fixture_operator; GRANT INSERT ON background_tasks TO fixture_operator; GRANT UPDATE ("Id") ON story_projects,outline_chains,story_outlines,chapters TO fixture_operator;')
        m=json.loads(manifest.read_bytes()); pin=hashlib.sha256(manifest.read_bytes()).hexdigest()
        storage,batch=map(str,[uuid.uuid4(),uuid.uuid4()])
        proof,cred='a'*64,hashlib.sha256(b'synthetic-key-not-live').hexdigest(); target='https://api.deepseek.com/chat/completions'
        ins=f"""INSERT INTO first_case_meter.grant_one VALUES ('{storage}','{batch}','{proof}','{m['runId']}','{m['taskId']}','{m['ownerId']}','{m['projectId']}','{m['chapterId']}','{pin}','fake','{target}','{cred}',100,clock_timestamp()+interval '10 minutes',1,1);"""
        e.update(MUSESPACE_ENABLE_ORIGINAL_DRAFT_PROVISION='1',MUSESPACE_PROVISION_APP_DSN=conn('fixture_app','fixture_operator',True),MUSESPACE_PROVISION_METER_READER_DSN=conn('fixture_meter','fixture_reader',True),MUSESPACE_PROVISION_TLS_HOST=ALIAS,MUSESPACE_PROVISION_TLS_PORT=str(port),MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_PATH=str(ca),MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_SHA256=hashlib.sha256(ca.read_bytes()).hexdigest(),MUSESPACE_PROVISION_MODEL='fake',MUSESPACE_PROVISION_TARGET=target,MUSESPACE_PROVISION_STORAGE_ID=storage,MUSESPACE_PROVISION_BATCH_ID=batch,MUSESPACE_PROVISION_ROUTE_SHA256=proof,MUSESPACE_PROVISION_CREDENTIAL_SHA256=cred,MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_MANIFEST=str(manifest),MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_SHA256=pin)
        def cli(**override):
            r=run(['dotnet',str(API),'--provision-original-draft'],dict(e,**override))
            assert r.stdout.strip() in ('original-draft-task: held','original-draft-task: provisioned') and not r.stderr
            return r.returncode
        if after_provision is not None:
            sql('fixture_meter',ins)
            assert cli()==0, 'valid exact admission unexpectedly held'
            after_provision(d, manifest, m, dict(e, MUSE_TEST_API_METER_DSN=conn('fixture_meter','fixture_writer')), sql)
            return
        assert cli()==2
        sql('fixture_meter',ins)
        assert cli(MUSESPACE_ENABLE_ORIGINAL_DRAFT_PROVISION='0')==2
        assert cli(MUSESPACE_PROVISION_METER_READER_DSN=conn('fixture_meter','fixture_writer',True))==2
        assert cli(MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_SHA256='0'*64)==2
        assert cli(MUSESPACE_PROVISION_CREDENTIAL_SHA256='b'*64)==2
        assert cli(MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_SHA256='')==2
        assert cli(MUSESPACE_PROVISION_APP_DSN=conn('fixture_app','fixture_operator',host='127.0.0.1'))==2
        assert cli(MUSESPACE_PROVISION_METER_READER_DSN=conn('fixture_meter','fixture_reader',host='127.0.0.1'))==2
        alt_ca,alt_leaf,alt_key=certificate(local,d,'ambient-leaf','ambient',create_ca=True)
        _,wrong_leaf,wrong_key=certificate(local,d,'wrong-name','intended',alias='muse-fixture-wrong-name')
        empty=d/'empty-ca'; empty.mkdir()
        ambient=dict(SSL_CERT_FILE=str(alt_ca),SSL_CERT_DIR=str(empty))
        alt_port=free_port()
        assert alt_port!=port
        alt=clone_server(local,d,alt_port,start)
        def routed(target_port):
            return dict(MUSESPACE_PROVISION_TLS_PORT=str(target_port),
                        MUSESPACE_PROVISION_APP_DSN=conn('fixture_app','fixture_operator',True,target_port),
                        MUSESPACE_PROVISION_METER_READER_DSN=conn('fixture_meter','fixture_reader',True,target_port))
        for leaf_variant,key_variant in ((alt_leaf,alt_key),(wrong_leaf,wrong_key)):
            alt.use(leaf_variant,key_variant)
            # First physical connection is meter reader. App operator is opened only after the meter role check.
            with forward(alt_port) as route:
                assert cli(**routed(route),**ambient)==2
            with forward(port,alt_port) as route:
                assert cli(**routed(route),**ambient)==2
            assert sql('fixture_app','SELECT count(*) FROM background_tasks;')=='0'
            assert sql('fixture_meter','SELECT count(*) FROM first_case_meter.intent;')=='0'
        assert cli()==0, 'valid exact admission unexpectedly held'
        assert cli()==0, 'readback of same fresh task should succeed'
        assert sql('fixture_app','SELECT count(*) FROM background_tasks;')=='1'
        assert sql('fixture_app',f"""SELECT count(*) FROM background_tasks WHERE "Id"='{m['taskId']}' AND "RequestId"='{m['requestId']}' AND "HangfireJobId" IS NULL;""")=='1'
        assert sql('fixture_meter','SELECT count(*) FROM first_case_meter.intent;')=='0'
        # Invoke the real API controller and runtime in-process; no production HTTP or submission.
        apienv=dict(e,MUSE_TEST_API_METER_DSN=conn('fixture_meter','fixture_writer',True))
        assert run(['dotnet',str(SEED),'readback',str(manifest)],apienv).returncode==3, 'different API route should never be ready'
        apienv['MUSE_TEST_API_BASE']='https://api.deepseek.com'
        assert must(['dotnet',str(SEED),'readback',str(manifest)],apienv).strip()=='synthetic-owner-readback: ready/held'
        # Real controller: compare ordinary v9 TLS's ambient trust control against the exclusive writer path.
        ctrl=['dotnet',str(SEED),'readback',str(manifest)]
        assert run(ctrl,dict(apienv,MUSE_TEST_API_METER_DSN=conn('fixture_meter','fixture_writer',host='127.0.0.1'))).returncode==3
        alt.use(alt_leaf,alt_key)
        wrong_ca=dict(apienv,**ambient,MUSESPACE_PROVISION_TLS_PORT=str(alt_port),
                      MUSE_TEST_API_METER_DSN=conn('fixture_meter','fixture_writer',True,alt_port))
        assert run(['dotnet',str(SEED),'ordinary-tls-control'],wrong_ca).returncode==0
        assert run(ctrl,wrong_ca).returncode==3
        alt.use(wrong_leaf,wrong_key)
        assert run(ctrl,wrong_ca).returncode==3
        alt.stop()
        print('PASS scoped CA: real API writer, CLI reader and CLI operator accept intended root, reject wrong alias and ambient-trusted wrong CA. Ordinary TLS control unchanged.')
        if scoped_only:
            assert sql('fixture_meter','SELECT count(*) FROM first_case_meter.intent;')=='0'
            assert sql('fixture_app','SELECT count(*) FROM background_tasks;')=='1'
            assert sql('fixture_app','SELECT count(*) FROM chapters WHERE "DraftText" IS NOT NULL OR "FinalText" IS NOT NULL;')=='0'
            return
        shared=dict(apienv,MUSE_TEST_API_DEDICATED_KEY='unset',MUSE_TEST_API_EXISTING_KEY='synthetic-key-not-live')
        readback=['dotnet',str(SEED),'readback',str(manifest)]
        assert run(readback,shared).returncode==3, 'shared credential is disabled by default'
        shared['MUSE_TEST_API_REUSE_KEY']='true'
        assert must(readback,shared)=='synthetic-owner-readback: ready/held'
        assert run(readback,dict(shared,MUSE_TEST_API_EXISTING_KEY='different-synthetic-key')).returncode==3
        assert run(readback,dict(shared,MUSE_TEST_API_DEDICATED_KEY='invalid override')).returncode==3
        assert run(readback,dict(shared,MUSE_TEST_API_DEDICATED_KEY='synthetic-key-not-live')).returncode==3
        assert must(readback,dict(shared,MUSE_TEST_API_DEDICATED_KEY='synthetic-key-not-live',
                                 MUSE_TEST_API_EXISTING_KEY='different-synthetic-key'))=='synthetic-owner-readback: ready/held'
        assert sql('fixture_meter','SELECT count(*) FROM first_case_meter.intent;')=='0'
        print('PASS protected controller readback: opted-in existing and distinct override ready; default, mismatched hash and bad/conflicting overrides held, zero sends.')
        sql('fixture_app',f'''UPDATE background_tasks SET "CreatedAt"=now()-interval '6 minutes' WHERE "Id"='{m['taskId']}' ''')
        assert cli()==2 and sql('fixture_app','SELECT count(*) FROM background_tasks;')=='1'
        assert sql('fixture_app','SELECT count(*) FROM chapters WHERE "DraftText" IS NOT NULL OR "FinalText" IS NOT NULL;')=='0'
        # Race claim at meter boundary, both independent committed transactions, one returned row.
        j=dict(run=m['runId'],task=m['taskId'],owner=m['ownerId'],project=m['projectId'],chapter=m['chapterId'],projection=pin,slot=1,purpose='writer',model='fake',target=target,credential=cred,payload='d'*64,max_output=100)
        prefix=f"'{storage}','{batch}','{proof}','{json.dumps(j)}'::jsonb"
        def writer(s):
            return must(['psql','-XAtq','-v','ON_ERROR_STOP=1','-d','fixture_meter'],dict(env,PGUSER='fixture_writer'),input=s)
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            ids=list(pool.map(lambda _:writer(f'SELECT attempt_id FROM first_case_meter.begin_intent({prefix})'),range(2)))
        assert len([i for i in ids if i])==1
        a=next(i for i in ids if i)
        assert writer(f"SELECT first_case_meter.record_receipt({prefix},'{a}',NULL,NULL,NULL);")=='t'
        assert writer(f"SELECT first_case_meter.record_receipt({prefix},'{a}',NULL,NULL,NULL);")=='t'
        assert writer(f"SELECT first_case_meter.record_receipt({prefix},'{a}',12,10,repeat('e',64));")=='f'
        assert cli()==2 and sql('fixture_meter','SELECT state FROM first_case_meter.intent;')=='uncertain'
        print('PASS exact CLI entry: disabled/missing/mismatch/writer-role held; fresh and same-ID accepted, 1 task, zero drafts/dispatch. Concurrent claims 1/2, uncertain fenced.')
    finally:
        if alt is not None: alt.stop()
        must(['pg_ctl','-D',str(d/'data'),'-m','fast','-w','stop'],env)
if __name__=='__main__':
    with tempfile.TemporaryDirectory(prefix='muse-provision-tls-') as d: go(d)
