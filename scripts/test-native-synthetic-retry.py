#!/usr/bin/env python3
"""Real private API and mailbox on loopback, with a dedicated synthetic PostgreSQL database."""
import base64
import concurrent.futures
import contextlib
import datetime as dt
import hashlib
import hmac
import http.server as http_server
import importlib.util
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid

ROOT = Path(__file__).resolve().parents[1]
DB = "muse_retry03b_fixture"
ROLE = "muse_retry03b_writer"
ADOPTER = "muse_retry03b_adopter"
PLACER = "muse_retry03b_placer"
BODY = "灯灭了。玛拉停在窗边，看着一点新雪慢慢落在窗台上。"
SUMMARY = "玛拉在窗边看雪。"
POLICY = '{"version":1,"characters":[],"requiredActions":[],"deferredOrOptionalActions":[]}'
BASE = ""
ENV = {k: v for k, v in os.environ.items() if k in {
    "PATH", "HOME", "DOTNET_ROOT", "DOTNET_CLI_HOME", "LD_LIBRARY_PATH", "LANG", "LC_ALL", "NODE_PATH", "CHROME_BIN"
}}
ENV.update(DOCKER_HOST="unix:///var/run/docker.sock", NO_PROXY="127.0.0.1", no_proxy="127.0.0.1")
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
phase_spec = importlib.util.spec_from_file_location("local_phase", ROOT / "scripts/muse-local-phase.py")
phase = importlib.util.module_from_spec(phase_spec)
phase_spec.loader.exec_module(phase)


def run(*args, data=None, env=ENV):
    p = subprocess.run(args, input=data, capture_output=True, env=env, timeout=45)
    if p.returncode:
        raise RuntimeError(f"{Path(args[0]).name} failed ({p.returncode}): {p.stderr.decode()[-1200:]}")
    return p.stdout


def port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait(fn, seconds=25):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        try:
            if value := fn():
                return value
        except OSError:
            pass
        time.sleep(.15)
    raise TimeoutError("synthetic host did not reach the expected state")


def sha(value):
    return hashlib.sha256(value.encode() if isinstance(value, str) else value).hexdigest()


def uid():
    return str(uuid.uuid4())


def stable(role, project):
    raw = bytearray(hashlib.sha256(f"MuseSpace.FirstCasePreparation.v1/{role}/{project}/".encode()).digest()[:16])
    raw[6] = (raw[6] & 15) | 128
    raw[8] = (raw[8] & 63) | 128
    return str(uuid.UUID(bytes=bytes(raw)))


def jwt(owner, key):
    def b64(data):
        return base64.urlsafe_b64encode(data).rstrip(b"=")
    head = b".".join((b64(b'{"alg":"HS256"}'),
                      b64(json.dumps({"sub": owner, "role": "User", "exp": int(time.time()) + 1800}).encode())))
    return (head + b"." + b64(hmac.digest(key.encode(), head, "sha256"))).decode()


def http(path, token, data=None, method=None, base=None):
    req = urllib.request.Request((base or BASE) + path, None if data is None else json.dumps(data).encode(),
                                 {"Authorization": "Bearer " + token, "Content-Type": "application/json"}, method=method)
    try:
        with opener.open(req, timeout=5) as response:
            return response.status, json.load(response).get("data")
    except urllib.error.HTTPError as error:
        return error.code, None


def sql(container, text, database=DB):
    return run("docker", "exec", "-i", container, "psql", "-U", "postgres", "-XAtq", "-v", "ON_ERROR_STOP=1",
               "-d", database, data=text.encode()).decode().strip()


@contextlib.contextmanager
def private_db(sandbox):
    pg_port, password = port(), secrets.token_hex(24)
    local_env = dict(ENV, POSTGRES_PASSWORD=password, POSTGRES_DB=DB, PGPORT=str(pg_port))
    container = run("docker", "run", "-d", "--rm", "--network", "host", "-e", "POSTGRES_PASSWORD",
                    "-e", "POSTGRES_DB", "-e", "PGPORT", "pgvector/pgvector:pg17", "postgres", "-c", f"port={pg_port}",
                    "-c", "listen_addresses=127.0.0.1", env=local_env).decode().strip()
    try:
        def pg_ready():
            p = subprocess.run(["docker", "exec", container, "pg_isready", "-q", "-h", "127.0.0.1",
                                "-U", "postgres", "-p", str(pg_port), "-d", DB], env=ENV)
            return p.returncode == 0
        wait(pg_ready, 35)
        # psql uses the port of the host-network database's Unix socket.
        def execute(text, database=DB):
            return run("docker", "exec", "-i", container, "psql", "-p", str(pg_port), "-U", "postgres",
                       "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", database, data=text.encode()).decode().strip()
        dump = ("docker", "exec", sandbox, "pg_dump", "-U", "postgres", "-d", "muse_sandbox",
                "--no-owner", "--no-privileges")
        execute(run(*dump, "--schema-only").decode())
        execute(run(*dump, "--data-only", "-t", 'public."__EFMigrationsHistory"', "-t",
                    "public.schema_migrations", "-t", "hangfire.schema").decode())
        execute(f"""CREATE ROLE {ROLE} LOGIN PASSWORD '{password}';
            CREATE ROLE {ADOPTER} LOGIN PASSWORD '{password}';
            CREATE ROLE {PLACER} LOGIN PASSWORD '{password}';
            REVOKE TEMPORARY ON DATABASE {DB} FROM PUBLIC;
            GRANT USAGE ON SCHEMA public,hangfire,memory TO {ROLE};
            GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA public,hangfire,memory TO {ROLE};
            GRANT USAGE,SELECT ON ALL SEQUENCES IN SCHEMA public,hangfire,memory TO {ROLE};
            GRANT USAGE ON SCHEMA public,hangfire,memory TO {ADOPTER},{PLACER};
            GRANT SELECT ON ALL TABLES IN SCHEMA public,hangfire,memory TO {ADOPTER},{PLACER};
            GRANT UPDATE ON chapters,chapter_draft_traces TO {ADOPTER};
            GRANT INSERT ON chapter_events,canon_facts,plot_threads TO {ADOPTER};
            GRANT INSERT ("Id","StoryProjectId","StoryOutlineId","Number","Title","Goal","Summary","Status",
                    "KeyCharacterIds","MustIncludePoints","IdentityPolicyJson","IdentityPolicyStale") ON chapters TO {PLACER};""")
        yield execute, f"Host=127.0.0.1;Port={pg_port};Database={DB};Username={ROLE};Password={password}"
    finally:
        run("docker", "stop", "-t", "3", container)


class Fixture:
    def __init__(self, root, execute, connection, mode, role_policy=None):
        self.sql = execute
        self.root = root / mode
        self.root.mkdir(mode=0o700)
        self.files = self.root / "proof"
        self.mail = self.root / "mail"
        self.approval = self.root / "approval"
        for folder in (self.files, self.mail, self.approval):
            folder.mkdir(mode=0o700)
        self.owner, project, chapter, self.original, self.retry, self.request, self.batch = [uid() for _ in range(7)]
        self.project, self.chapter = project, chapter
        self.original_task = chapter
        branch, outline = self.branch, self.outline = stable("branch", project), stable("outline", project)
        phone = str(secrets.randbelow(10**11)).zfill(11)
        execute(f"""INSERT INTO users ("Id","PhoneNumber","Role","CreatedAt") VALUES ('{self.owner}','{phone}','User',now());
          INSERT INTO story_projects ("Id","UserId","Name","OutlineType","CreatedAt","UpdatedAt")
            VALUES ('{project}','{self.owner}','合成首案','原创主线',now(),now());
          INSERT INTO outline_chains ("Id","StoryProjectId","Name","Mode","DisplayOrder","CreatedAt")
            VALUES ('{branch}','{project}','合成分支',0,0,now());
          INSERT INTO story_outlines ("Id","StoryProjectId","ChainId","ChainIndex","Name","Mode","DivergencePolicy","IsDefault","CreatedAt","UpdatedAt")
            VALUES ('{outline}','{project}','{branch}',1,'合成大纲',0,0,true,now(),now());
          INSERT INTO chapters ("Id","StoryProjectId","StoryOutlineId","Number","Status","Title","Goal","Summary","IdentityPolicyJson")
            VALUES ('{chapter}','{project}','{outline}',1,0,'窗边','写玛拉看雪','玛拉在窗边看雪。','{role_policy or POLICY}');""")
        ticks = self.outline_ticks = int(execute(f"""SELECT 621355968000000000+(extract(epoch FROM "UpdatedAt")*10000000)::bigint
                                  FROM story_outlines WHERE "Id"='{outline}'"""))
        self.version = int(execute(f"""SELECT xmin::text FROM chapters WHERE "Id"='{chapter}'"""))
        if role_policy is None:
            self.seed_failed_task()
        expiry = self.expiry = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(minutes=30)).strftime("%Y-%m-%dT%H:%M:%SZ")
        m = dict(contractVersion=2 if role_policy is None else 3, runId=self.batch, ownerId=self.owner, projectId=project,
                 branchId=branch, outlineId=outline, chapterId=chapter, chapterNumber=1, chapterVersion=self.version,
                 requestId=self.original, taskId=chapter, maxRunPhaseCalls=6, phaseBudget=6, expiresUtc=expiry,
                 outlineVersionUtcTicks=ticks, goalSha256=sha("写玛拉看雪"), planSummarySha256=sha(SUMMARY),
                 titleSha256=sha("窗边"), identityPolicySha256=sha(role_policy or POLICY), prior=[])
        original_path = self.approval / "original"
        phase.write(original_path, m)
        original_sha = sha(original_path.read_bytes())
        secret = secrets.token_hex(32)
        self.token = jwt(self.owner, secret)
        self.page = f"/projects/{project}/chapters/{chapter}"
        self.chapter_api = "/api" + self.page
        self.path = self.chapter_api + "/first-case-native-draft-v1"
        self.env = dict(ENV, ASPNETCORE_ENVIRONMENT="DotCloudPrivate", DOTNET_ENVIRONMENT="DotCloudPrivate",
                        ASPNETCORE_URLS=BASE, ConnectionStrings__DefaultConnection=connection,
                        Serilog__Using__0="Serilog.Sinks.Console", Serilog__WriteTo__0__Name="Console",
                        Serilog__MinimumLevel__Default="Information",
                        Auth__JwtSecret=secret, FirstCaseNativeDraft__Enabled="true", DotCloud__WriterDatabaseRole=ROLE,
                        DotCloud__WriterDatabaseName=DB,
                        Data__BasePath=str(self.root / "data"), MUSESPACE_LOCAL_DOT_MODE="isolated-ordinary-v1",
                        MUSESPACE_LOCAL_DOT_OWNER=self.owner, MUSESPACE_LOCAL_DOT_PROJECT=project,
                        MUSESPACE_LOCAL_DOT_OUTLINE=outline, MUSESPACE_LOCAL_DOT_CHAPTER=chapter,
                        MUSESPACE_LOCAL_DOT_NUMBER="1", MUSESPACE_LOCAL_DOT_VERSION=str(self.version),
                        MUSESPACE_LOCAL_DOT_EXPIRES_UTC=expiry, MUSESPACE_LOCAL_DOT_MAILBOX=str(self.mail),
                        MUSESPACE_LOCAL_DOT_FIRST_CASE_MANIFEST=str(original_path),
                        MUSESPACE_LOCAL_DOT_FIRST_CASE_SHA256=original_sha,
                        MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS=str(self.files))
        self.old_files = []
        if role_policy is not None:
            self.retry, self.request, self.grant_sha = chapter, self.original, original_sha
            self.bind_body()
            return
        run_pin = dict(run=self.batch, owner=self.owner, project=project, branch=branch, outline=outline,
                       max=6, root=str(self.files))
        phase.write(self.files / "native-run.json", run_pin)
        self.install_retry(m, original_path, generation_phases=3, cumulative=6, occupied_units=1)

    def seed_failed_task(self):
        self.sql(f"""INSERT INTO background_tasks ("Id","TaskType","Status","Progress","Title","CreatedAt","UpdatedAt","FinishedAt",
         "StoryProjectId","ChapterId","UserId","Provider","RequestId","ChapterVersion","FailureCode")
           VALUES ('{self.chapter}',2,3,0,'合成旧单未发',now()-interval '30 minutes',now(),now(),'{self.project}','{self.chapter}',
                   '{self.owner}','DotCloud','{self.original}',{self.version},'QUEUE_TIMEOUT');""")

    def install_retry(self, m, original_path, generation_phases, cumulative, occupied_units):
        original_sha = sha(original_path.read_bytes())
        admitted = {k: m[k] for k in ("runId", "requestId", "taskId", "ownerId", "projectId", "branchId",
                                      "outlineId", "chapterId", "chapterNumber", "chapterVersion",
                                      "phaseBudget", "maxRunPhaseCalls")}
        admitted["approvalSha256"] = original_sha
        if m["contractVersion"] >= 3:
            admitted["roleProtocol"] = True
        if "continuationLinkSha256" in m:
            admitted["continuationLinkSha256"] = m["continuationLinkSha256"]
        self.old_files = [self.files / (self.chapter + ".native-admission.json"),
                          self.files / f'native-chapter-{m["chapterNumber"]}.slot']
        for path in self.old_files:
            phase.write(path, admitted)
        grant_path = self.grant_path = self.approval / "retry"
        phase.write(grant_path, dict(taskId=self.retry, requestId=self.request, originalTaskId=self.chapter,
                    originalRequestId=self.original, originalApprovalSha256=original_sha, chapterVersion=self.version,
                    expiresUtc=self.expiry, phaseLimit=generation_phases, cumulativePhaseLimit=cumulative))
        self.grant_sha = sha(grant_path.read_bytes())
        self.fee_path = self.approval / "fee"
        phase.write(self.fee_path, dict(authorizationId=uid(), retryApprovalSha256=self.grant_sha, ownerId=self.owner,
                    taskId=self.retry, requestId=self.request, expiresUtc=self.expiry,
                    priorOccupiedUnits=occupied_units, writerUnits=1, totalUnits=occupied_units+1))
        self.bind_body()
        self.path = self.chapter_api + "/first-case-native-draft-v1/retry"
        self.env.update(MUSESPACE_NATIVE_SYNTHETIC_RETRY_MANIFEST=str(grant_path),
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_SHA256=self.grant_sha,
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE=str(self.fee_path),
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE_SHA256=sha(self.fee_path.read_bytes()))
        self.before = self.old_snapshot()

    def bind_body(self):
        self.body = dict(runId=self.batch, requestId=self.request, taskId=self.retry,
                         approvedChapterVersion=self.version, approvalSha256=self.grant_sha)

    def old_snapshot(self):
        return (self.sql(f"""SELECT xmin::text, to_jsonb(t)::text FROM background_tasks t WHERE "Id"='{self.chapter}'"""),
                self.sql(f"""SELECT xmin::text, encode(convert_to("Payload", 'UTF8'), 'hex')
                             FROM chapter_draft_traces WHERE "TaskId"='{self.chapter}'"""),
                [p.read_bytes() for p in self.old_files])

    def blocked_snapshot(self):
        return (self.old_snapshot(), self.count_new(),
                self.sql(f"""SELECT xmin::text, to_jsonb(c)::text FROM chapters c WHERE "Id"='{self.chapter}'"""),
                {p.relative_to(self.root): p.read_bytes() for folder in (self.approval, self.files, self.mail)
                 for p in folder.iterdir()})

    def count_new(self):
        return int(self.sql(f"""SELECT count(*) FROM background_tasks WHERE "ChapterId"='{self.chapter}' AND "Id"<>'{self.chapter}'"""))

    def get(self):
        return http(self.path + "?requestId=" + self.request, self.token)

    @contextlib.contextmanager
    def host(self, dll, expect_startup_hold=False, environment=None, label="api"):
        inspect = ROOT / "muse-space/src/MuseSpace.Api/Extensions/PrivateWriterSchema.cs"
        catalog = inspect.read_text().split('CatalogSql = """')[1].split('""";')[0]
        env = dict(self.env if environment is None else environment)
        env["DotCloud__InstalledSchemaSha256"] = self.sql("SET search_path TO pg_catalog,public;" + catalog)
        log = self.root / (label + ".log")
        with log.open("wb") as stream:
            process = subprocess.Popen(["dotnet", str(dll)], cwd=dll.parent, env=env, stdout=stream, stderr=stream)
            try:
                def ready():
                    code = process.poll()
                    if code is not None:
                        if expect_startup_hold:
                            return True
                        raise RuntimeError("private host exited before listen")
                    return http("/api/version", self.token, base=env["ASPNETCORE_URLS"])[0] == 200
                wait(ready)
                if expect_startup_hold:
                    assert process.returncode == 2, "ambiguous approval let the private API start"
                    output = log.read_text(errors="replace")
                    assert "LocalDotHoldException" in output and "NativeFirstCaseApproval.ReadConfigured" in output
                yield process
            except BaseException:
                print(self.sql(f"""SELECT "Status","FailureCode","Stage" FROM background_tasks WHERE "Id"='{self.retry}'"""),
                      file=sys.stderr)
                if log.exists():
                    # The fixture uses no real credentials or manuscripts. Keep only diagnostic messages.
                    lines = log.read_text(errors="replace").splitlines()
                    print("\n".join(l[:500] for l in lines[-55:] if "Password=" not in l), file=sys.stderr)
                raise
            finally:
                if process.poll() is None:
                    process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()

    def post(self, body=None):
        return http(self.path, self.token, self.body if body is None else body)

    def offer(self, step):
        return self.mail / f"{self.retry}.{step}.offer.json"

    def answer(self, step, result, corrupt=False):
        prefix = self.mail / f"{self.retry}.{step}"
        offered = json.loads(wait(lambda: self.offer(step).read_bytes()))
        binding = offered["binding"]
        assert binding["task"] == self.retry and binding["request"] == self.request
        assert binding["manifestSha256"] == self.grant_sha
        grant = {"binding": binding, "expiresUtc": binding["expiresUtc"]}
        claim_order = Path(str(prefix) + ".claim-order.json")
        phase.write(claim_order, {**grant, "decision": "approved-local-dot-claim"})
        cli = (sys.executable, "-B", str(ROOT / "scripts/muse-local-phase.py"), str(self.mail), self.retry, step)
        claim = json.loads(run(*cli, "claim", "--order", str(claim_order)))
        descriptor = Path(str(prefix) + ".synthetic-descriptor.json")
        reply = Path(str(prefix) + ".approved-reply.txt")
        phase.write(descriptor, {**grant, "protocol": 2, "claimId": claim["claimId"], "request": self.request,
            "task": self.retry, "ticket": binding["ticket"], "phase": step, "projectionSha256": claim["projectionSha256"],
            "projection": str(prefix) + ".projection.private.json", "approvedOutputSlot": str(reply)})
        if callable(result):
            result = result(json.loads(Path(str(prefix) + ".projection.private.json").read_bytes()))
        body = json.dumps(result, ensure_ascii=False).encode()
        run(*cli, "actor-reply", "--descriptor", str(descriptor), data=body)
        order = Path(str(prefix) + ".settle-order.json")
        phase.write(order, {**grant, "decision": "approved-local-dot-settle", "replySha256": sha(body),
                            "projectionSha256": claim["projectionSha256"]})
        if corrupt:
            phase.write(Path(str(prefix) + ".reply.json"), {"binding": {**binding, "request": self.original, "ticket": uid()},
                       "claimId": claim["claimId"], "text": body.decode(), "resultSha256": sha(body)})
        else:
            run(*cli, "settle", "--order", str(order), "--reply", str(reply))

    def evidence(self, consumed):
        assert self.old_snapshot() == self.before
        assert len(list(self.files.glob(self.retry + ".LlmGenerate.synthetic-retry-reserved.json"))) == 1
        assert len(list(self.files.glob(self.retry + ".LlmGenerate.consumed"))) == consumed

    @contextlib.contextmanager
    def fault(self, case):
        if case not in ("taskInterrupted", "ackInterrupted", "receiptInterrupted"):
            yield
            return
        table, event, guard = {
            "taskInterrupted": ("background_tasks", "INSERT", f"""NEW."Id"='{self.retry}'"""),
            "ackInterrupted": ("background_tasks", "UPDATE", f"""NEW."Id"='{self.retry}' AND NEW."HangfireJobId" IS NOT NULL"""),
            "receiptInterrupted": ("chapter_draft_traces", "UPDATE",
                                   f"""NEW."TaskId"='{self.retry}' AND NEW."Payload"::jsonb ->> 'originalWriterReply' IS NOT NULL"""),
        }[case]
        self.sql(f"""CREATE FUNCTION synthetic_retry_fault() RETURNS trigger LANGUAGE plpgsql AS $$
          BEGIN IF {guard} THEN RAISE EXCEPTION 'synthetic fault'; END IF; RETURN NEW; END $$;
          CREATE TRIGGER synthetic_retry_fault BEFORE {event} ON {table}
          FOR EACH ROW EXECUTE FUNCTION synthetic_retry_fault();""")
        try:
            yield
        finally:
            self.sql(f"DROP TRIGGER synthetic_retry_fault ON {table}; DROP FUNCTION synthetic_retry_fault()")


def check_duplicate_dispatch(root, dll, execute, connection):
    f = Fixture(root, execute, connection, "duplicateDispatch")
    with f.host(dll):
        original = f.path.removesuffix("/retry") + "/requests/" + f.original
        def read_original():
            status, old = http(original, f.token)
            assert status == 200 and old["taskId"] == f.original_task and old["requestId"] == f.original
            return tuple(old[k] for k in ("outcome", "feeState", "qualification", "receiptState"))

        before = f.blocked_snapshot()
        # Original status has no new admission; the separately approved retry is ready.
        assert read_original() == ("notSent", "noCharge", "blocked", "missing")
        assert http(f.path, f.token)[1]["state"] == "ready"
        assert f.blocked_snapshot() == before
        for fields in (
            '"writerRequested":true,"modelDispatchStarted":true',
            '"writerRequested":true,"writerRequested":false',
            '"writerRequested":false,"writerRequested":true',
            '"writerRequested":false,"writerRequested":false',
            '"modelDispatchStarted":true,"ModelDispatchStarted":false',
            '"ModelDispatchStarted":false,"modelDispatchStarted":true',
            '"WriterRequested":false',
        ):
            payload = '{"buildVersion":"fixture",' + fields + '}'
            execute(f"""INSERT INTO chapter_draft_traces ("TaskId","Payload") VALUES ('{f.chapter}','{payload}')
              ON CONFLICT ("TaskId") DO UPDATE SET "Payload"=EXCLUDED."Payload";""")
            before = f.blocked_snapshot()
            assert read_original() == ("unconfirmed", "unknown", "blocked", "unconfirmed"), fields
            assert http(f.path, f.token)[1]["state"] == "held", fields
            assert f.post()[0] == 409 and f.count_new() == 0, fields
            assert f.blocked_snapshot() == before, fields
    print("protected duplicate dispatch: exact original HOLD/unknown, retry 409, no task/reservation/dispatch/fee/consumption, snapshots unchanged", flush=True)


def check_duplicate_approvals(root, dll, execute, connection):
    for name, field, value, replacement in (
        ("grantConflict", "phaseLimit", 3, '"phaseLimit":4,"phaseLimit":3'),
        ("grantAliasReverse", "phaseLimit", 3, '"PhaseLimit":3,"phaseLimit":4'),
        ("grantAliasOnly", "phaseLimit", 3, '"PhaseLimit":3'),
        ("feeWriterConflict", "writerUnits", 1, '"writerUnits":2,"writerUnits":1'),
        ("feeWriterAliasReverse", "writerUnits", 1, '"WriterUnits":1,"writerUnits":2'),
        ("feeTotalAlias", "totalUnits", 2, '"totalUnits":0,"TotalUnits":2'),
        ("feeTotalIdentical", "totalUnits", 2, '"totalUnits":2,"totalUnits":2'),
        ("feeAliasOnly", "writerUnits", 1, '"WriterUnits":1'),
    ):
        f = Fixture(root, execute, connection, name)
        grant = name.startswith("grant")
        path = f.grant_path if grant else f.fee_path
        raw = path.read_bytes()
        original = f'"{field}":{value}'.encode()
        assert raw.count(original) == 1
        changed = raw.replace(original, replacement.encode())
        path.write_bytes(changed)
        if grant:
            f.env["MUSESPACE_NATIVE_SYNTHETIC_RETRY_SHA256"] = sha(changed)
            fee = json.loads(f.fee_path.read_bytes())
            fee["retryApprovalSha256"] = sha(changed)
            f.fee_path.write_bytes(phase.raw_json(fee))
        f.env["MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE_SHA256"] = sha(f.fee_path.read_bytes())
        before = f.blocked_snapshot()
        with f.host(dll, expect_startup_hold=True):
            assert f.count_new() == 0 and f.blocked_snapshot() == before
        print(f"protected approval {name}: matching digests, startup HOLD, no task/reservation/dispatch/fee/consumption, snapshots unchanged", flush=True)


ROLE_ID = "r_" + "7" * 32
ROLE_NAME = "玛拉"
FIRST_LINE = "停在窗边，看着一点新雪慢慢落在窗台上。"
SECOND_LINE = "走到长廊尽头，把一盏纸灯放进木柜。"
UNSELECTED = ("未选版本留在河边。", "错误历史版本停在石桥。")
REVIEW_SCORES = dict.fromkeys(("goal_adherence", "character_fidelity", "temporal_boundary",
                              "continuity", "reveal_compliance"), .95)
CHAPTER_ONE_PHASES = ("LlmGenerate", "SemanticJudge", "SummaryGround", "PostEvents", "PostCanon", "PostThreads")


def role_policy():
    return dict(version=2, characters=[dict(name=ROLE_NAME, aliases=[], forbiddenNames=[], required=False, id=ROLE_ID)],
                requiredActions=[], deferredOrOptionalActions=[], roleActions=[])


def role_reply(line):
    segments = [dict(role_id=ROLE_ID, variant="canonical"), dict(text=line)]
    return dict(protocol="identity-role-v1", scene_segments=segments, summary_segments=segments,
                characters_appeared=[ROLE_ID])


def summary_review(line):
    body = ROLE_NAME + line
    return dict(protocol="summary-evidence-v1", accurate=True, claims=[
        dict(summaryStartUtf16=0, summaryLengthUtf16=len(body), summaryQuote=body, roleIds=[ROLE_ID],
             evidence=[dict(startUtf16=0, lengthUtf16=len(body), quote=body)], finding="supported")])


def data_of(path, token, body=None, expected=200, method=None, base=None):
    status, result = http(path, token, body, method, base)
    assert status == expected and result is not None, (path, status, expected)
    return result


def support_env(f, role, **settings):
    env = {k: v for k, v in f.env.items() if not k.startswith("MUSESPACE_")}
    env["ConnectionStrings__DefaultConnection"] = env["ConnectionStrings__DefaultConnection"].replace(
        "Username=" + ROLE, "Username=" + role)
    return dict(env, MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS=str(f.files), **settings)


def adopt_first(f, dll):
    with f.host(dll, label="first-writer"):
        assert f.post()[0] == 202, "first role draft was not admitted"
        for step, result in zip(CHAPTER_ONE_PHASES, (
            role_reply(FIRST_LINE), dict(scores=REVIEW_SCORES, must_include_checks=[]), summary_review(FIRST_LINE),
            dict(events=[dict(eventType="Action", eventText=ROLE_NAME + FIRST_LINE)]),
            dict(newFacts=[], invalidations=[]), dict(newThreads=[], updates=[]),
        ), strict=True):
            f.answer(step, result)
        ready = wait(lambda: (row if (row := http(f.chapter_api, f.token)[1]) and
                             row.get("managedPublicationState") == "ready" else None))
    assert ready["draftText"] == ROLE_NAME + FIRST_LINE and ready["lastDraftTaskId"] == f.chapter
    request = dict(expectedTaskId=f.chapter, expectedChapterVersion=ready["adoptionVersion"],
                   expectedDraftHash=ready["draftTextHash"])
    adopt = support_env(f, ADOPTER, DotCloud__AdoptionOnly="true", DotCloud__AdoptionDatabaseRole=ADOPTER,
                        DotCloud__AdoptionProject=f.project, DotCloud__AdoptionChapter=f.chapter,
                        DotCloud__AdoptionOwner=f.owner, DotCloud__AdoptionTask=f.chapter,
                        DotCloud__AdoptionOutline=f.outline, DotCloud__AdoptionReadyVersion=str(ready["adoptionVersion"]),
                        DotCloud__AdoptionDraftSha256=ready["draftTextHash"])
    with f.host(dll, environment=adopt, label="first-adopter"):
        assert data_of(f.chapter_api + "/adopt-draft", f.token, request)["adopted"]
        selected = data_of(f.chapter_api, f.token)
    assert selected["finalText"] == ready["draftText"] and selected["roleSelectionId"]
    assert selected["managedPublicationState"] == "published"
    print("v5 first chapter: six private phases, real adoption API, selected task/body/selection read back", flush=True)
    return selected


def first_receipt_digest(f):
    rows = []
    for ordinal, step in enumerate(CHAPTER_ONE_PHASES, 1):
        def digest(name):
            return sha((f.files / name).read_bytes())
        rows.append(dict(phase=step, ordinal=ordinal, slotSha256=digest(f"native-phase-{ordinal}.slot"),
                         reservationSha256=digest(f"{f.chapter}.{step}.native-reserved.json"),
                         consumedSha256=digest(f"{f.chapter}.{step}.consumed")))
    return sha(json.dumps(rows, separators=(",", ":")))


def prepare_second(f, dll, selected):
    first, first_version = f.chapter, selected["adoptionVersion"]
    prior = dict(chapterId=first, taskId=first, selectionId=selected["roleSelectionId"], number=1,
                 version=first_version, finalSha256=sha(selected["finalText"]), summarySha256=sha(selected["draftSummary"]))
    first_admission = sha((f.files / "native-chapter-1.slot").read_bytes())
    first_receipts = first_receipt_digest(f)
    inherited = f.sql(f"""SELECT "IdentityPolicyJson" FROM chapters WHERE "Id"='{first}'""")
    records = ",\n".join(f"('{uid()}','{f.owner}','{f.project}','{f.outline}','{first}','{text}','{sha(text)}','manual')"
                          for text in UNSELECTED)
    f.sql(f"""INSERT INTO ms_manual_versions(id,owner_id,project_id,outline_id,chapter_id,content,content_sha,origin)
                VALUES {records};
              INSERT INTO ms_prepared_role_targets(chapter_id,owner_id,project_id,outline_id,initial_version,approval_ref)
                VALUES ('{first}','{f.owner}','{f.project}','{f.outline}','{first_version}','{sha(uid())}');""")
    title, goal, plan = "长廊", "将纸灯收起", "沿长廊走到木柜前，将纸灯放入柜内。"
    expiry = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(minutes=5)).strftime("%Y-%m-%dT%H:%M:%SZ")
    marks = f.root / "placement"
    marks.mkdir(mode=0o700)
    placement = support_env(f, PLACER, DotCloud__PlacementOnly="true", FirstCaseNativeDraft__RolePlacementEnabled="true",
                            DotCloud__PlacementOwner=f.owner, DotCloud__PlacementProject=f.project,
                            DotCloud__PlacementOutline=f.outline, DotCloud__PlacementPreviousChapter=first,
                            DotCloud__PlacementPreviousTask=first, DotCloud__PlacementNumber="2",
                            DotCloud__PlacementPreviousVersion=str(first_version),
                            DotCloud__PlacementPreviousFinalSha256=prior["finalSha256"], DotCloud__PlacementTitleSha256=sha(title),
                            DotCloud__PlacementGoalSha256=sha(goal), DotCloud__PlacementSummarySha256=sha(plan),
                            DotCloud__PlacementDatabaseRole=PLACER, DotCloud__PlacementDatabaseName=DB,
                            DotCloud__PlacementExpiresUtc=expiry, MUSESPACE_LOCAL_DOT_PLACEMENT_MARKS=str(marks))
    with f.host(dll, environment=placement, label="second-placement"):
        child = data_of(f.chapter_api + "/place-next-role-chapter", f.token,
                        dict(expectedTaskId=first, expectedChapterVersion=first_version, expectedDraftHash=prior["finalSha256"],
                             expectedSelectionId=prior["selectionId"], title=title, goal=goal, summary=plan))
    f.chapter = f.original_task = child["id"]
    f.page = f"/projects/{f.project}/chapters/{f.chapter}"
    f.chapter_api = "/api" + f.page
    f.original, f.retry, f.request = uid(), uid(), uid()
    materials = [
        ("chapter_title", title), ("chapter_outline", goal), ("chapter_outline", plan),
        ("style_rule", "动作交代清楚。"), ("style_rule", "保持同一视角。"), ("style_rule", "使用简洁句子。"),
    ]
    entries = [dict(purpose=purpose, commit="a" * 40, path="synthetic/sources.txt", line=index,
                    bytes=len(content.encode()), sha=sha(content))
               for index, (purpose, content) in enumerate(materials, 1)]
    slices = [dict(line=n, start=0, end=len(content)) for n, (_, content) in enumerate(materials, 1)]
    version = str(child["adoptionVersion"])
    authority = dict(owner=f.owner, project=f.project, outline=f.outline, chapter=f.chapter, number=2,
                     chapterVersion=version, approvalAuditRef=sha(uid()), sources=entries, title=slices[0],
                     goal=slices[1], plan=slices[2], inheritedIdentitySha256=sha(inherited), prior=[prior],
                     requiredInheritedIds=[], newRoles=[], actions=[], requiredActions=[])
    setup = support_env(f, "postgres", ASPNETCORE_ENVIRONMENT="SyntheticSourceSetup", DOTNET_ENVIRONMENT="SyntheticSourceSetup",
                        PreparedContinuationMaterials__Enabled="true",
                        MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP="true", MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP_OWNER=f.owner,
                        MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP_PROJECT=f.project, MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP_OUTLINE=f.outline,
                        MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP_CHAPTER=f.chapter, MUSESPACE_LOCAL_DOT_PLACEMENT_MARKS=str(marks),
                        PreparedContinuationMaterials__ApprovedManifest=json.dumps(authority, separators=(",", ":")))
    sources = f.chapter_api + "/prepared-continuation-materials-v1"
    with f.host(dll, environment=setup, label="second-source-prepare"):
        pins = []
        for item, (_, content) in zip(entries, materials, strict=True):
            body = {k: item[k] for k in ("purpose", "commit", "path", "line")}
            saved = data_of(sources + "/sources", f.token, dict(body, content=content, expectedChapterVersion=version))
            pins.append(dict(sourceId=saved["id"], version=saved["version"], sha=saved["sha"]))
        imported = data_of(sources + "/identity-import", f.token)
        assert imported["policy"] == role_policy()
        confirmed = data_of(f.chapter_api, f.token, dict(identityPolicy=imported["policy"],
                            identityPolicyExpectedChapterVersion=int(version)), method="PUT")
    f.version = confirmed["adoptionVersion"]
    authority["chapterVersion"] = str(f.version)
    setup["PreparedContinuationMaterials__ApprovedManifest"] = json.dumps(authority, separators=(",", ":"))
    with f.host(dll, environment=setup, label="second-source-grant"):
        grant = data_of(sources + "/grants", f.token, dict(expectedChapterVersion=str(f.version), sources=pins))
        preview = data_of(sources + "/preview", f.token)
    preflight = preview["writerPreflight"]
    assert preview["eligible"] and preview["prior"] == [prior] and preflight["fitsBudget"]
    assert preflight["selectedPriorSha256"] == prior["finalSha256"] and preflight["semanticJudgePriorExcluded"]
    identity = f.sql(f"""SELECT "IdentityPolicyJson" FROM chapters WHERE "Id"='{f.chapter}'""")
    assert sha(identity) == imported["identitySha256"]
    f.seed_failed_task()
    link = dict(version=1, runId=f.batch, ownerId=f.owner, projectId=f.project, branchId=f.branch,
                outlineId=f.outline, chapterId=f.chapter, chapterNumber=2, chapterVersion=f.version,
                requestId=f.original, taskId=f.chapter, runPinSha256=sha((f.files / "native-run.json").read_bytes()),
                previousLinkSha256=None, previousSelection=prior, previousAdmissionSha256=first_admission,
                previousReceiptSetSha256=first_receipts, sourceGrantId=grant["grantId"], sourceGrantSha256=grant["grantSha256"],
                writerOfferSha256Expected=preflight["offerPayloadSha256"], approvalAuditRef=authority["approvalAuditRef"],
                expiresUtc=f.expiry, maxPhaseCalls=13)
    link_path = f.files / "native-continuation-2.json"
    phase.write(link_path, link)
    manifest = {k: link[k] for k in ("runId", "ownerId", "projectId", "branchId", "outlineId",
        "chapterId", "chapterNumber", "chapterVersion", "requestId", "taskId", "sourceGrantId", "sourceGrantSha256", "expiresUtc")}
    manifest.update(contractVersion=5, phaseBudget=7, maxRunPhaseCalls=13, prior=[prior],
                    outlineVersionUtcTicks=f.outline_ticks, goalSha256=sha(goal), planSummarySha256=sha(plan),
                    titleSha256=sha(title), identityPolicySha256=sha(identity),
                    continuationLinkSha256=sha(link_path.read_bytes()))
    original_path = f.approval / "second-original"
    phase.write(original_path, manifest)
    f.env.update(MUSESPACE_LOCAL_DOT_CHAPTER=f.chapter, MUSESPACE_LOCAL_DOT_NUMBER="2",
                 MUSESPACE_LOCAL_DOT_VERSION=str(f.version), MUSESPACE_LOCAL_DOT_PLACEMENT_MARKS=str(marks),
                 MUSESPACE_LOCAL_DOT_FIRST_CASE_MANIFEST=str(original_path),
                 MUSESPACE_LOCAL_DOT_FIRST_CASE_SHA256=sha(original_path.read_bytes()),
                 PreparedContinuationMaterials__ApprovedManifest=setup["PreparedContinuationMaterials__ApprovedManifest"])
    f.install_retry(manifest, original_path, generation_phases=4, cumulative=10, occupied_units=1)
    print("v5 second chapter: product placement, six verified materials, identity and grant, selected source preflight", flush=True)
    return first, pins, preflight["offerPayloadSha256"]


def v5_retained(f, first):
    parent = f.sql(f"""
        SELECT c.xmin::text,to_jsonb(c),t.xmin::text,to_jsonb(t),q.xmin::text,encode(convert_to(q."Payload",'UTF8'),'hex')
        FROM chapters c JOIN background_tasks t ON t."Id"=c."LastDraftTaskId"
        JOIN chapter_draft_traces q ON q."TaskId"=t."Id" WHERE c."Id"='{first}'""")
    prior_versions = f.sql(f"""SELECT to_jsonb(v) FROM ms_manual_versions v WHERE chapter_id='{first}' ORDER BY id""")
    grant = f.sql(f"""SELECT to_jsonb(g) FROM ms_continuation_grants g WHERE chapter_id='{f.chapter}'""")
    media = {p.relative_to(f.root): p.read_bytes() for folder in (f.files, f.mail, f.approval)
             for p in folder.iterdir()
             if not p.name.startswith(f.retry + ".") and p.name != f.chapter + ".synthetic-retry.slot"}
    return parent, prior_versions, grant, f.old_snapshot(), media


@contextlib.contextmanager
def fork_v5_fixture(f, execute, case, copy_mailbox=False):
    # Use a physical copy of this disposable database so fault injection never changes the selected parent in the control.
    database = "muse_retry03b_v5_" + case
    execute(f"CREATE DATABASE {database} TEMPLATE {DB}")
    old_sql, env = f.sql, f.env
    f.sql = lambda query: execute(query, database)
    f.env = dict(env, ConnectionStrings__DefaultConnection=env["ConnectionStrings__DefaultConnection"].replace(
        f"Database={DB};", f"Database={database};"), DotCloud__WriterDatabaseName=database)
    backups = []
    try:
        if copy_mailbox:
            for folder in (f.files, f.mail):
                backup = folder.with_name(f"{folder.name}-{case}-baseline")
                folder.rename(backup)
                backups.append((folder, backup))
                shutil.copytree(backup, folder)
        yield
    finally:
        for folder, backup in reversed(backups):
            if folder.exists():
                folder.rename(folder.with_name(f"{folder.name}-{case}-result"))
            backup.rename(folder)
        f.sql, f.env = old_sql, env
        execute(f"DROP DATABASE {database} WITH (FORCE)")


@contextlib.contextmanager
def author_model_counter():
    calls = []

    class Count(http_server.BaseHTTPRequestHandler):
        def do_POST(self):
            calls.append(self.command)
            self.send_response(503)
            self.end_headers()

        do_GET = do_POST

        def log_message(self, *_):
            pass

    with http_server.ThreadingHTTPServer(("127.0.0.1", 0), Count) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield f"http://127.0.0.1:{server.server_port}/v1", calls
        finally:
            server.shutdown()
            worker.join()


def check_author_existing_boundary(f, dll, first):
    # The running fixture has already recorded a rejected synthetic writer reply.
    # Keep that record and the prior selected chapter while testing the ordinary entry in this disposable database.
    assert f.env["DotCloud__WriterDatabaseName"] == f.sql("SELECT current_database()") != DB
    project, branch, outline, chapter, foreign = [uid() for _ in range(5)]
    phone = str(secrets.randbelow(10**11)).zfill(11)
    f.sql(f"""INSERT INTO users ("Id","PhoneNumber","Role","CreatedAt") VALUES ('{foreign}','{phone}','User',now());
      INSERT INTO story_projects ("Id","UserId","Name","OutlineType","CreatedAt","UpdatedAt")
        VALUES ('{project}','{f.owner}','合成普通项目','原创主线',now(),now());
      INSERT INTO outline_chains ("Id","StoryProjectId","Name","Mode","DisplayOrder","CreatedAt")
        VALUES ('{branch}','{project}','合成普通分支',0,0,now());
      INSERT INTO story_outlines ("Id","StoryProjectId","ChainId","ChainIndex","Name","Mode","DivergencePolicy","IsDefault","CreatedAt","UpdatedAt")
        VALUES ('{outline}','{project}','{branch}',1,'合成普通大纲',0,0,true,now(),now());
      INSERT INTO chapters ("Id","StoryProjectId","StoryOutlineId","Number","Status","Title")
        VALUES ('{chapter}','{project}','{outline}',1,0,'合成普通章');""")
    def history():
        return f.sql(f"""SELECT t.xmin::text,to_jsonb(t)::text,q.xmin::text,encode(convert_to(q."Payload",'UTF8'),'hex')
            FROM background_tasks t LEFT JOIN chapter_draft_traces q ON q."TaskId"=t."Id"
            WHERE t."StoryProjectId"='{f.project}' ORDER BY t."Id" """)
    before = f.blocked_snapshot(), v5_retained(f, first), history()
    jobs = f.sql("SELECT count(*) FROM hangfire.job")
    ordinary = f"/api/projects/{project}/chapters/{chapter}/manual-manuscript-v1"
    guarded = f.chapter_api + "/manual-manuscript-v1"
    wrong_pair = f"/api/projects/{project}/chapters/{f.chapter}/manual-manuscript-v1"
    first_edit, second_edit = "合成手稿甲。", "经作者修订的合成手稿乙。"
    save = dict(content=first_edit, expectedChoiceId=None, expectedGeneration=0, parentChoiceId=None, parentGeneration=0)
    with author_model_counter() as (base, model_calls):
        provider_pins = {f"{name}__BaseUrl": base for name in ("Llm", "OpenRouter", "DeepSeek", "Venice", "Embedding")}
        ordinary_env = support_env(f, "postgres", ASPNETCORE_ENVIRONMENT="SyntheticAuthorBoundary",
            DOTNET_ENVIRONMENT="SyntheticAuthorBoundary", OrdinaryManualManuscript__Enabled="true", **provider_pins)
        with f.host(dll, environment=ordinary_env, label="author-current-boundary"):
            owner = f.token
            foreign_token = jwt(foreign, ordinary_env["Auth__JwtSecret"])
            selection = dict(versionId=uid(), requestId=uid(), expectedChoiceId=None, expectedGeneration=0)
            assert http(guarded, owner)[0] == 404
            assert http(guarded + "/versions", owner, save)[0] == 404
            assert http(guarded + "/choices", owner, selection)[0] == 404
            assert http(f.chapter_api, owner, {"draftText": first_edit}, "PUT")[0] == 409
            assert http(f.chapter_api + "/adopt-draft", owner, {})[0] == 409
            assert http(wrong_pair + "/versions", owner, save)[0] == 404
            assert http(ordinary + "/versions", foreign_token, save)[0] in (403, 404)
            first_version = data_of(ordinary + "/versions", owner, save)
            second_version = data_of(ordinary + "/versions", owner, dict(save, content=second_edit))
            assert first_version["id"] != second_version["id"]
            assert first_version["contentSha"] == sha(first_edit) and second_version["contentSha"] == sha(second_edit)
            detached = data_of(ordinary, owner)
            assert not detached["choices"] and detached["current"]["id"] is None
            assert {v["contentSha"]: v["content"] for v in detached["versions"]} == {
                sha(first_edit): first_edit, sha(second_edit): second_edit}
            pick = dict(selection, versionId=second_version["id"])
            with concurrent.futures.ThreadPoolExecutor(max_workers=2) as workers:
                choices = list(workers.map(lambda _: data_of(ordinary + "/choices", owner, pick), range(2)))
            assert choices[0]["id"] == choices[1]["id"] and sum(v.get("replay", False) for v in choices) == 1
            assert http(ordinary + "/versions", owner, save)[0] == 409
            reread = data_of(ordinary, owner)
            assert reread["current"]["id"] == choices[0]["id"] and len(reread["choices"]) == 1
            assert {v["id"] for v in reread["versions"]} == {first_version["id"], second_version["id"]}
            assert f.sql(f"""SELECT count(*) FROM background_tasks WHERE "StoryProjectId"='{project}'""") == "0"
        assert not model_calls
    assert f.sql("SELECT count(*) FROM hangfire.job") == jobs
    assert (f.blocked_snapshot(), v5_retained(f, first), history()) == before
    print("AUTHOR-01 current API: protected GET/save/choose 404, chapter update/adopt 409, non-owner/cross-project blocked", flush=True)
    print("AUTHOR-01 ordinary control: two versions reread, one concurrent selection, stale save rejected", flush=True)
    print("AUTHOR-01 isolation: selected predecessor, held tasks/traces, approvals, fee and phase files unchanged; queue delta 0, model requests 0", flush=True)


def check_v5_refusals(f, dll, execute, first, source_id):
    replacement = "被替换的前章，不允许承接。"
    for case, change in (
        ("parent", f"""UPDATE chapters SET "FinalText"='{replacement}',"DraftText"='{replacement}' WHERE "Id"='{first}'"""),
        ("source", f"""INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{source_id}')"""),
        ("version", f"""UPDATE chapters SET "Goal"="Goal" WHERE "Id"='{f.chapter}'"""),
    ):
        with fork_v5_fixture(f, execute, case):
            f.sql(change)
            before = f.blocked_snapshot(), v5_retained(f, first)
            with f.host(dll, label="v5-" + case):
                assert data_of(f.path, f.token)["state"] == "held", case
                assert f.post()[0] == 409 and f.count_new() == 0, case
            assert (f.blocked_snapshot(), v5_retained(f, first)) == before, case
        print(f"v5 {case}: HOLD and 409, zero retry task/reservation/dispatch/fee/consumption, preserved history", flush=True)

    with fork_v5_fixture(f, execute, "budget"):
        original_grant, original_fee = f.grant_path.read_bytes(), f.fee_path.read_bytes()
        try:
            grant = json.loads(original_grant)
            grant["cumulativePhaseLimit"] = 9  # Six spent by the selected first chapter, four required by V5.
            altered_grant = phase.raw_json(grant)
            f.grant_path.write_bytes(altered_grant)
            altered_fee = phase.raw_json(dict(json.loads(original_fee), retryApprovalSha256=sha(altered_grant)))
            f.fee_path.write_bytes(altered_fee)
            f.env.update(MUSESPACE_NATIVE_SYNTHETIC_RETRY_SHA256=sha(altered_grant),
                         MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE_SHA256=sha(altered_fee))
            before = f.blocked_snapshot(), v5_retained(f, first)
            with f.host(dll, label="v5-budget"):
                assert data_of(f.path, f.token)["state"] == "held"
                assert f.post(dict(f.body, approvalSha256=sha(altered_grant)))[0] == 409
            assert f.count_new() == 0 and (f.blocked_snapshot(), v5_retained(f, first)) == before
        finally:
            f.grant_path.write_bytes(original_grant)
            f.fee_path.write_bytes(original_fee)
    print("v5 budget: pinned cumulative allowance 9 below 6+4, HOLD and 409, zero retry side effects", flush=True)

    with fork_v5_fixture(f, execute, "late", copy_mailbox=True):
        before = v5_retained(f, first)
        with f.host(dll, label="v5-late"):
            assert f.post()[0] == 202
            wait(lambda: f.offer("LlmGenerate").exists())
            f.sql(f"""INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{source_id}')""")
            f.answer("LlmGenerate", role_reply(SECOND_LINE))
            wait(lambda: f.get()[1] and f.get()[1]["state"] == "held")
            assert data_of(f.chapter_api, f.token)["draftText"] is None
            assert f.get()[1]["requestId"] == f.request and f.count_new() == 1
            assert not f.sql(f"""SELECT "Payload"::jsonb->>'originalWriterReply' FROM chapter_draft_traces
                                 WHERE "TaskId"='{f.retry}'""")
            f.evidence(0)
        assert v5_retained(f, first) == before
        check_author_existing_boundary(f, dll, first)
    print("v5 late writer reply: valid original ticket after revocation, HOLD, one reservation, zero consumption or saved reply", flush=True)


def create_collaboration_grant(f, first, selected, pins):
    grant = uid()
    ids = ",".join("'" + p["sourceId"] + "'" for p in pins)
    versions = ",".join(str(p["version"]) for p in pins)
    hashes = ",".join("'" + p["sha"] + "'" for p in pins)
    f.sql(f"""INSERT INTO ms_author_collaboration_grants
        (id,owner_id,project_id,outline_id,outline_updated_at,chapter_id,chapter_version,
         previous_chapter_id,previous_version,previous_selection_id,previous_sha,
         source_ids,source_versions,source_sha256,expires_at)
        SELECT '{grant}','{f.owner}','{f.project}','{f.outline}',o."UpdatedAt",'{f.chapter}',c.xmin::text::bigint,
               '{first}',{selected["adoptionVersion"]},'{selected["roleSelectionId"]}','{sha(selected["finalText"])}',
               ARRAY[{ids}]::uuid[],ARRAY[{versions}]::integer[],ARRAY[{hashes}]::text[],clock_timestamp()+interval '8 minutes'
        FROM story_outlines o JOIN chapters c ON c."StoryOutlineId"=o."Id"
        WHERE o."Id"='{f.outline}' AND c."Id"='{f.chapter}';""")
    return grant


def exercise_author_browser(f, author_base, role="save", **fields):
    phone = f.sql(f"""SELECT "PhoneNumber" FROM users WHERE "Id"='{f.owner}'""")
    profile = f.root / f"author-browser-{role}.json"
    phase.write(profile, dict(api=author_base, path=f.page, authorManuscript=True, phone=phone,
                              authorStage=role, **fields))
    try:
        result = subprocess.run(["node", "scripts/verify-native-synthetic-retry.cjs", str(profile)], env=ENV,
                                capture_output=True, timeout=85)
    except subprocess.TimeoutExpired as failure:
        for output in (failure.stdout, failure.stderr):
            if output:
                print(output.decode(errors="replace")[-3500:], file=sys.stderr, flush=True)
        raise
    print(result.stdout.decode(errors="replace"), end="", flush=True)
    if result.returncode:
        print(result.stderr.decode(errors="replace")[-3500:], file=sys.stderr)
    assert result.returncode == 0


@contextlib.contextmanager
def mixed_continuation(f, dll, author_env, version, review):
    third, title, goal, plan = uid(), "门后的光", "探明光线从何而来", "沿台阶观察光线，先确认方向再靠近。"
    f.sql(f"""INSERT INTO chapters ("Id","StoryProjectId","StoryOutlineId","Number","Title","Goal","Summary","Status")
              VALUES ('{third}','{f.project}','{f.outline}',3,'{title}','{goal}','{plan}',0)""")
    chapter_version = int(f.sql(f"""SELECT xmin::text FROM chapters WHERE "Id"='{third}'"""))
    approval = dict(projectId=f.project, chapterId=third, chapterVersion=chapter_version,
                    previousChapterId=f.chapter, versionId=version["id"], reviewId=review["id"],
                    titleSha256=sha(title), goalSha256=sha(goal), planSha256=sha(plan),
                    styleRules=["动作清楚。", "保留悬念。", "句子简洁。"], expiresUtc=f.expiry)
    base = f"http://127.0.0.1:{port()}"
    environment = dict(author_env, ASPNETCORE_URLS=base, PreparedContinuationMaterials__Enabled="true",
                       ProtectedAuthorManuscript__SyntheticMixedApproval=json.dumps(approval, ensure_ascii=False))
    page = f"/projects/{f.project}/chapters/{third}"
    preview = "/api" + page + "/prepared-continuation-materials-v1/mixed-preview"
    with f.host(dll, environment=environment, label="mixed-continuation"):
        assert http(preview, f.token, base=author_env["ASPNETCORE_URLS"])[0] == 404
        assert http(preview, f.token, base=base)[0] == 409
        assert http(preview + "/capture", f.token, base=base)[0] == 409
        assert http(preview.replace("/mixed-preview", "/preview"), f.token, base=base)[0] in (404, 409)
        yield base, page, preview, approval


def check_mixed_writer(f, dll, author_env, route, author, previous_a, first, reviewer_token, shared_facts):
    base, page, path, approval = route
    version_a = previous_a["version"]
    current = author()[1]
    adopted, version, review = current["adoption"], current["version"], current["review"]
    assert adopted["versionId"] == approval["versionId"] == version["id"]
    third_snapshot = f.sql(f"""SELECT xmin::text,to_jsonb(c)::text FROM chapters c WHERE "Id"='{approval["chapterId"]}'""")
    protected_before = f.blocked_snapshot(), v5_retained(f, first), shared_facts()
    jobs = f.sql("SELECT count(*) FROM hangfire.job")
    adopted_snapshot = f.sql("SELECT xmin::text,to_jsonb(a)::text FROM ms_author_collaboration_adoptions a")
    preview = data_of(path, f.token, base=base)
    assert not preview["dispatchAuthorized"] and not preview["captured"]
    native, collab = preview["native"], preview["collaboration"]
    native_selection = f.sql(f"""SELECT previous_selection_id FROM ms_author_collaboration_grants WHERE id='{adopted["grantId"]}'""")
    native_request = f.sql(f"""SELECT "RequestId" FROM background_tasks WHERE "Id"='{first}'""")
    assert native["source"] == "native" and native["chapterId"] == native["taskId"] == first
    assert native["selectionId"] == native_selection and native["requestId"] == native_request
    assert collab["source"] == "author-collaboration" and collab["pin"]["chapterId"] == f.chapter
    assert collab["pin"]["selectionId"] == adopted["id"] and collab["pin"]["reviewId"] == review["id"]
    assert collab["pin"]["versionId"] == version["id"] and collab["pin"]["origin"] == version["origin"]
    assert collab["pin"]["contentSha256"] == version["contentSha256"] and "taskId" not in collab["pin"]
    assert http(path, reviewer_token, base=base)[0] in (403, 404)

    wrong_review_base = f"http://127.0.0.1:{port()}"
    environment = dict(author_env, ASPNETCORE_URLS=wrong_review_base,
                       ProtectedAuthorManuscript__SyntheticMixedApproval=json.dumps(
                           dict(approval, reviewId=previous_a["review"]["id"]), ensure_ascii=False))
    with f.host(dll, environment=environment, label="mixed-wrong-review"):
        assert http(path, f.token, base=wrong_review_base)[0] == 409

    request = dict(selectionId=adopted["id"], chapterVersion=preview["chapterVersion"],
                   offerSha256=preview["writerPreflight"]["offerPayloadSha256"])
    capture = path + "/capture"
    assert http(capture, f.token, dict(request, selectionId=version_a["id"]), base=base)[0] == 409
    assert http(capture, f.token, dict(request, chapterVersion=request["chapterVersion"] + 1), base=base)[0] == 409
    assert http(capture, f.token, dict(request, offerSha256="0" * 64), base=base)[0] == 409
    source = f.sql(f"SELECT source_ids[1] FROM ms_author_collaboration_grants WHERE id='{adopted["grantId"]}'")
    f.sql(f"INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{source}')")
    assert http(path, f.token, base=base)[0] == 409 and http(capture, f.token, request, base=base)[0] == 409
    f.sql(f"DELETE FROM ms_continuation_deactivations WHERE source_id='{source}'")
    assert http(capture, f.token, base=base)[0] == 404
    print("AUTHOR-01C controls: unadopted, legacy lane, wrong review, source withdrawal, wrong selection/version/digest rejected; zero captures", flush=True)

    exercise_author_browser(f, base, "mixed", thirdPath=page, nativeSelection=native_selection,
                            collaborationSelection=adopted["id"], selectedVersion=version["id"])
    assert data_of(capture, f.token, request, base=base)["captured"]
    assert data_of(path, f.token, base=base)["captured"]
    recorded = data_of(capture, f.token, base=base)
    system, user = recorded["systemPrompt"], recorded["userPrompt"]
    assert recorded["selectionId"] == adopted["id"]
    assert sha(system + "\0" + user) == recorded["offerSha256"] == request["offerSha256"]
    assert sha(version["content"]) == preview["writerPreflight"]["selectedPriorSha256"]
    assert user.count(version["content"]) == 1 and version["content"] not in system
    assert all(text not in system + user for text in (version_a["content"], SECOND_LINE, *UNSELECTED))
    assert http(capture, f.token, request, base=base)[0] == 409
    assert data_of(capture, f.token, base=base) == recorded
    assert f.sql(f"""SELECT count(*) FROM background_tasks WHERE "ChapterId"='{approval["chapterId"]}'""") == "0"
    assert f.sql("SELECT count(*) FROM hangfire.job") == jobs
    assert f.sql("SELECT xmin::text,to_jsonb(a)::text FROM ms_author_collaboration_adoptions a") == adopted_snapshot
    assert f.sql(f"""SELECT xmin::text,to_jsonb(c)::text FROM chapters c WHERE "Id"='{approval["chapterId"]}'""") == third_snapshot
    assert (f.blocked_snapshot(), v5_retained(f, first), shared_facts()) == protected_before
    print("AUTHOR-01C capture: one fake writer input, selected B exactly once; A, unselected variants and late HOLD reply absent; native task and author choice IDs distinct", flush=True)
    print("AUTHOR-01C snapshots: original task/HOLD, fees, approval, first final, author choice and Ch3 plan unchanged; zero Ch3 tasks or generation receipts", flush=True)

    f.sql(f"""UPDATE chapters SET "Goal"="Goal" WHERE "Id"='{approval["chapterId"]}'""")
    assert http(path, f.token, base=base)[0] == 409
    assert http(capture, f.token, request, base=base)[0] == 409


def check_author_review(f, dll, author_base, author_env, synthetic_author, grant, first, shared_facts):
    reviewer, participant = uid(), uid()
    reviewer_phone, participant_phone = (str(secrets.randbelow(10**11)).zfill(11) for _ in range(2))
    f.sql(f"""INSERT INTO users ("Id","PhoneNumber","Role","CreatedAt") VALUES
                  ('{reviewer}','{reviewer_phone}','User',now()),('{participant}','{participant_phone}','User',now());
              INSERT INTO ms_author_collaboration_members(grant_id,user_id,role,expires_at)
                  VALUES ('{grant}','{reviewer}','reviewer',clock_timestamp()+interval '8 minutes'),
                         ('{grant}','{participant}','participant',clock_timestamp()+interval '8 minutes'),
                         ('{grant}','{f.owner}','reviewer',clock_timestamp()+interval '8 minutes');""")
    reviewer_token = jwt(reviewer, author_env["Auth__JwtSecret"])
    participant_token = jwt(participant, author_env["Auth__JwtSecret"])
    version_a = synthetic_author()[1]["version"]
    revised_text = "合成作者修订因果，并保留门缝后的悬念。"
    first_notes = dict(characters="作者稿中人物主动等待。", causality="第一版已见行动起点。",
                       priorContext="承接已确认的首章选择。", suspense="未解释门后的动静。",
                       language="句子读来清晰。", readingInterest="愿意继续看门后的情况。",
                       revisionBasis="第一版保留行动与悬念，作者可补上行动缘由。")
    revised_notes = dict(first_notes, causality="修订增加了行动缘由。",
                         revisionBasis="第二版核对行动缘由和原悬念，修订依据已对应正文。")
    browser = dict(reviewerPhone=reviewer_phone, reviewPath=f"/collaboration-review/{f.project}/{f.chapter}",
                   firstText=version_a["content"], revisionText=revised_text,
                   firstNotes=first_notes, revisedNotes=revised_notes)
    original = f.blocked_snapshot(), v5_retained(f, first), shared_facts()
    jobs = f.sql("SELECT count(*) FROM hangfire.job")
    path = f.chapter_api + "/protected-author-manuscript-v1"
    provider_pins = {k: v for k, v in author_env.items() if k.endswith("__BaseUrl")}
    permission = dict(grantId=grant, reviewerId=reviewer, expiresUtc=f.expiry)
    expiry = "2000-01-01T00:00:00Z"
    env = support_env(f, ROLE, ASPNETCORE_ENVIRONMENT="PrivateAuthorCollaboration",
                      DOTNET_ENVIRONMENT="PrivateAuthorCollaboration", ProtectedAuthorAdmission__Enabled="true",
                      ProtectedAuthorAdmission__Grant=json.dumps(dict(
                          ownerId=f.owner, projectId=f.project, outlineId=f.outline, chapterId=f.chapter,
                          grantId=grant, basisSha256=version_a["basisSha256"], expiresUtc=f.expiry)),
                      **provider_pins)

    @contextlib.contextmanager
    def formal(label, **settings):
        base = f"http://127.0.0.1:{port()}"
        with f.host(dll, environment=dict(env, ASPNETCORE_URLS=base, **settings), label=label):
            def call(suffix="", body=None, token=f.token):
                return http(path + suffix, token, body, base=base)
            yield base, call

    def binding(version):
        return dict(grantId=grant, versionId=version["id"], contentSha256=version["contentSha256"],
                    basisSha256=version["basisSha256"])

    submit_a = dict(binding(version_a), requestId=uid(), decision="passed", notes=first_notes)
    review_cases = [
        ("expired", json.dumps(dict(permission, expiresUtc=expiry)), reviewer_token),
        ("duplicate", '{"ExpiresUtc":' + json.dumps(expiry) + "," + json.dumps(permission)[1:], reviewer_token),
        ("participant", json.dumps(dict(permission, reviewerId=participant)), participant_token),
        ("owner", json.dumps(dict(permission, reviewerId=f.owner)), f.token),
    ]
    for label, raw, actor in review_cases:
        with formal("formal-review-" + label, ProtectedAuthorAdmission__ReviewEnabled="true",
                    ProtectedAuthorAdmission__ReviewGrant=raw) as (_, author):
            assert author("/independent-review", token=actor)[0] == 404
            assert author("/independent-review", submit_a, token=actor)[0] == 404
    assert f.sql("SELECT count(*) FROM ms_author_collaboration_reviews") == "0"

    review_settings = dict(ProtectedAuthorAdmission__ReviewEnabled="true",
                           ProtectedAuthorAdmission__ReviewGrant=json.dumps(permission))
    with formal("formal-review", **review_settings) as (base, author):
        for actor in (f.token, participant_token):
            assert author("/independent-review", token=actor)[0] == 404
            assert author("/independent-review", submit_a, token=actor)[0] == 404
        assert author("/independent-review", dict(submit_a, basisSha256="0" * 64), token=reviewer_token)[0] == 409
        exercise_author_browser(f, base, "review", formalReviewOnly=True, **browser)
        a, b = author("/versions/" + version_a["id"])[1], author()[1]
        version_b, review_b = b["version"], b["review"]
        assert a["review"]["id"] != review_b["id"] and version_b["parentId"] == version_a["id"]
        assert a["review"]["notes"] == first_notes and review_b["notes"] == revised_notes
        assert review_b["reviewerId"] == reviewer and review_b["versionId"] == version_b["id"]
        assert review_b["contentSha256"] == version_b["contentSha256"] == sha(revised_text)
        assert review_b["basisSha256"] == version_b["basisSha256"] == version_a["basisSha256"]
        assert a["adoption"] is b["adoption"] is None and not b["canAdopt"]
        same_review = dict(binding(version_b), requestId=review_b["requestId"], decision="passed", notes=revised_notes)
        assert author("/independent-review", same_review, token=reviewer_token) == (200, b)
        assert author("/independent-review", dict(same_review, decision="needs-revision"), token=reviewer_token)[0] == 409
        adopt = dict(binding(version_b), reviewId=review_b["id"], requestId=uid())
        assert author("/adoptions", adopt)[0] == 404
    assert f.sql("SELECT count(*) FROM ms_author_collaboration_adoptions") == "0"
    assert f.sql("SELECT count(*) FROM ms_author_collaboration_reviews") == "2"
    assert (f.blocked_snapshot(), v5_retained(f, first), shared_facts()) == original

    adopt_permission = dict(grantId=grant, versionId=version_b["id"], reviewId=review_b["id"],
                            contentSha256=version_b["contentSha256"], expiresUtc=f.expiry)
    adoption_cases = [
        ("expired", json.dumps(dict(adopt_permission, expiresUtc=expiry))),
        ("duplicate", '{"' + r'\u0072eviewId' + '":' + json.dumps(review_b["id"]) + "," + json.dumps(adopt_permission)[1:]),
    ]
    for label, raw in adoption_cases:
        with formal("formal-adoption-" + label, ProtectedAuthorAdmission__AdoptionEnabled="true",
                    ProtectedAuthorAdmission__AdoptionGrant=raw, **review_settings) as (_, author):
            assert author("/independent-review", token=reviewer_token)[0] == 200
            assert author("/adoptions", adopt)[0] == 404
            assert author("/adoptions/requests/" + adopt["requestId"])[0] == 404
    assert f.sql("SELECT count(*) FROM ms_author_collaboration_adoptions") == "0"

    with formal("formal-adoption", ProtectedAuthorAdmission__AdoptionEnabled="true",
                ProtectedAuthorAdmission__AdoptionGrant=json.dumps(adopt_permission), **review_settings) as (base, author):
        assert author("/adoptions", adopt, token=reviewer_token)[0] in (403, 404)
        assert author("/adoptions", dict(adopt, **binding(version_a), reviewId=a["review"]["id"]))[0] == 409
        assert author("/adoptions", dict(adopt, reviewId=a["review"]["id"]))[0] == 409
        f.sql(f"""UPDATE ms_author_collaboration_members SET revoked_at=clock_timestamp()
                  WHERE grant_id='{grant}' AND user_id='{reviewer}'""")
        assert author("/independent-review", token=reviewer_token)[0] == 404
        assert not author()[1]["canAdopt"] and author("/adoptions", adopt)[0] == 409
        f.sql(f"""UPDATE ms_author_collaboration_members SET revoked_at=NULL
                  WHERE grant_id='{grant}' AND user_id='{reviewer}'""")
        f.sql(f"UPDATE ms_author_collaboration_grants SET expires_at=clock_timestamp() WHERE id='{grant}'")
        assert author("/adoptions", adopt)[0] == 409
        f.sql(f"UPDATE ms_author_collaboration_grants SET expires_at=clock_timestamp()+interval '8 minutes' WHERE id='{grant}'")
        source = f.sql(f"SELECT source_ids[1] FROM ms_author_collaboration_grants WHERE id='{grant}'")
        f.sql(f"INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{source}')")
        assert author("/adoptions", adopt)[0] == 409
        f.sql(f"DELETE FROM ms_continuation_deactivations WHERE source_id='{source}'")
        selection = f.sql(f"SELECT previous_selection_id FROM ms_author_collaboration_grants WHERE id='{grant}'")
        f.sql(f"UPDATE ms_author_collaboration_grants SET previous_selection_id='{uid()}' WHERE id='{grant}'")
        assert author("/adoptions", adopt)[0] == 409
        f.sql(f"UPDATE ms_author_collaboration_grants SET previous_selection_id='{selection}' WHERE id='{grant}'")
        assert f.sql("SELECT count(*) FROM ms_author_collaboration_adoptions") == "0"
        assert (f.blocked_snapshot(), v5_retained(f, first), shared_facts()) == original
        print("AUTHOR-02B API: independent gates, participant and owner review denied; expired/duplicate approvals, stale review, revocation, source and predecessor changes denied", flush=True)

        with mixed_continuation(f, dll, author_env, version_b, review_b) as mixed:
            exercise_author_browser(f, base, "adopt", formalAdoption=True, **browser)
            check_mixed_writer(f, dll, author_env, mixed, synthetic_author, a, first, reviewer_token, shared_facts)
        selected = author()[1]
        choice = selected["adoption"]
        exact = "/adoptions/requests/" + choice["requestId"]
        assert choice["versionId"] == version_b["id"] and choice["reviewId"] == review_b["id"]
        assert choice["contentSha256"] == version_b["contentSha256"] and choice["basisSha256"] == version_b["basisSha256"]
        assert author(exact) == (200, selected)
        assert author("/adoptions/requests/" + uid())[0] == 404
        assert author(exact, token=reviewer_token)[0] in (403, 404)
        assert author("/adoptions", dict(adopt, requestId=choice["requestId"])) == (200, selected)
        assert author("/adoptions", dict(adopt, requestId=choice["requestId"], reviewId=a["review"]["id"]))[0] == 409
        assert author("/versions", dict(grantId=grant, requestId=uid(), parentId=version_b["id"],
                                      origin="author", content="采用后修订对照。"))[0] == 409
        assert author("/versions/" + version_a["id"])[1] == a
        saved_choice = f.sql("SELECT xmin::text,to_jsonb(a)::text FROM ms_author_collaboration_adoptions a")
        f.sql(f"""UPDATE ms_author_collaboration_members SET revoked_at=clock_timestamp()
                  WHERE grant_id='{grant}' AND user_id='{reviewer}'""")
        assert author(exact)[0] == 409 and author("/adoptions", dict(adopt, requestId=choice["requestId"]))[0] == 409
        f.sql(f"""UPDATE ms_author_collaboration_members SET revoked_at=NULL
                  WHERE grant_id='{grant}' AND user_id='{reviewer}'""")
        assert f.sql("SELECT xmin::text,to_jsonb(a)::text FROM ms_author_collaboration_adoptions a") == saved_choice
    assert http(f.chapter_api + "/adopt-draft", f.token, {}, base=author_base)[0] == 409
    assert f.sql("SELECT count(*) FROM ms_author_collaboration_adoptions") == "1"
    assert f.sql("SELECT count(*) FROM ms_author_collaboration_reviews") == "2"
    assert f.sql("SELECT count(*) FROM hangfire.job") == jobs
    assert (f.blocked_snapshot(), v5_retained(f, first), shared_facts()) == original
    print("AUTHOR-02B snapshots: one exact adoption; original task, trace, approvals, reservations, fee and first selection unchanged; zero generation, jobs, or shared fact changes", flush=True)

    f.sql(f"""UPDATE chapters SET "Goal"="Goal" WHERE "Id"='{first}'""")
    assert synthetic_author("/adoptions", dict(adopt, requestId=choice["requestId"]))[0] == 409
    assert f.sql("SELECT xmin::text,to_jsonb(a)::text FROM ms_author_collaboration_adoptions a") == saved_choice


def check_formal_ambiguous_admission(f, dll, env, first, grant, path, request_path, save, shared_facts, calls):
    approval = env["ProtectedAuthorAdmission__Grant"]
    expires = json.dumps("2000-01-01T00:00:00Z")
    duplicates = {
        "expiry-duplicate": '"expiresUtc":' + expires,
        "expiry-case-alias": '"ExpiresUtc":' + expires,
        "expiry-escaped-alias": r'"\u0065xpiresUtc":' + expires,
        "owner-conflict": '"OwnerId":' + json.dumps(uid()),
        "owner-same": '"ownerId":' + json.dumps(f.owner),
        "basis-conflict": '"basisSha256":' + json.dumps("b" * 64),
    }

    def snapshot():
        return (f.blocked_snapshot(), v5_retained(f, first), shared_facts(),
                f.sql(f"SELECT xmin::text,to_jsonb(g) FROM ms_author_collaboration_grants g WHERE id='{grant}'"),
                f.sql(f"SELECT xmin::text,to_jsonb(v) FROM ms_author_collaboration_versions v WHERE grant_id='{grant}' ORDER BY revision"),
                f.sql("SELECT count(*) FROM hangfire.job"), len(calls))

    before = snapshot()
    for label, field in duplicates.items():
        variants = {
            "first": "{" + field + "," + approval[1:],
            "last": approval[:-1] + "," + field + "}",
        }
        for order, payload in variants.items():
            base = f"http://127.0.0.1:{port()}"
            invalid = dict(env, ASPNETCORE_URLS=base, ProtectedAuthorAdmission__Grant=payload)
            with f.host(dll, environment=invalid, label=f"formal-ambiguous-{label}-{order}"):
                statuses = (http(path, f.token, base=base)[0],
                            http(path + request_path, f.token, base=base)[0],
                            http(path + "/versions", f.token, save, base=base)[0])
                assert statuses == (404, 404, 404), (label, order, statuses)
        assert snapshot() == before, label
        print(f"AUTHOR-02A P1 {label}: both orders, latest GET / exact request GET / save POST all 404; snapshots unchanged", flush=True)


def check_formal_author_save(f, dll, first, grant, shared_facts):
    basis = f.sql(f"""SELECT encode(sha256(convert_to(jsonb_build_array(
        id,owner_id,project_id,outline_id,extract(epoch FROM outline_updated_at),chapter_id,chapter_version,
        previous_chapter_id,previous_version,previous_selection_id,previous_sha,source_ids,source_versions,source_sha256
        )::text,'UTF8')),'hex') FROM ms_author_collaboration_grants WHERE id='{grant}'""")
    approval = json.dumps(dict(ownerId=f.owner, projectId=f.project, outlineId=f.outline,
                               chapterId=f.chapter, grantId=grant, basisSha256=basis, expiresUtc=f.expiry))
    path = f.chapter_api + "/protected-author-manuscript-v1"
    before = f.blocked_snapshot(), v5_retained(f, first), shared_facts()
    job_count = f.sql("SELECT count(*) FROM hangfire.job")
    with author_model_counter() as (upstream, calls):
        pins = {f"{provider}__BaseUrl": upstream for provider in ("Llm", "DeepSeek", "OpenRouter", "Venice", "Embedding")}
        disabled = f"http://127.0.0.1:{port()}"
        env = support_env(f, ROLE, ASPNETCORE_ENVIRONMENT="PrivateAuthorCollaboration",
                         DOTNET_ENVIRONMENT="PrivateAuthorCollaboration", ASPNETCORE_URLS=disabled,
                         ProtectedAuthorAdmission__Grant=approval, **pins)
        with f.host(dll, environment=env, label="formal-author-disabled"):
            assert http(path, f.token, base=disabled)[0] == 404
        base = f"http://127.0.0.1:{port()}"
        env.update(ASPNETCORE_URLS=base, ProtectedAuthorAdmission__Enabled="true")
        with f.host(dll, environment=env, label="formal-author"):
            def call(suffix="", body=None, token=f.token):
                return http(path + suffix, token, body, base=base)

            first_text, second_text = "正式入口合成第一版。", "正式入口合成第二版。"
            save = dict(grantId=grant, requestId=uid(), parentId=None, origin="author", content=first_text)
            assert call()[1]["saveOnly"] and call()[1]["version"] is None
            assert call("/versions", dict(save, grantId=uid()))[0] == 409
            assert call("/versions", save, token=jwt(uid(), env["Auth__JwtSecret"]))[0] in (403, 404)
            assert http(path.replace(f.chapter, first, 1) + "/versions", f.token, save, base=base)[0] == 404
            assert http(path.replace(f.project, uid(), 1) + "/versions", f.token, save, base=base)[0] in (403, 404)
            assert call("/independent-review")[0] == 404
            assert call("/adoptions", dict(grantId=grant, requestId=uid(), versionId=uid(), reviewId=uid()))[0] == 404
            assert http(f.chapter_api + "/generate-draft", f.token, {}, base=base)[0] == 404
            assert f.sql(f"SELECT count(*) FROM ms_author_collaboration_versions WHERE grant_id='{grant}'") == "0"

            exercise_author_browser(f, base, "formal", firstText=first_text, revisionText=second_text)
            latest = call()[1]["version"]
            original = call("/versions/" + latest["parentId"])[1]["version"]
            request_path = "/requests/" + original["requestId"]
            assert original["content"] == first_text and latest["content"] == second_text
            assert original["basisSha256"] == latest["basisSha256"] == basis
            assert call(request_path)[1]["version"] == original and call("/requests/" + uid())[0] == 404
            assert call("/versions", dict(save, requestId=original["requestId"]))[1]["version"] == original
            assert call("/versions", dict(save, requestId=original["requestId"], content="异参对照"))[0] == 409

            pending = dict(save, parentId=latest["id"])
            forks = [dict(pending, requestId=uid(), content=body) for body in ("并发正式合成甲。", "并发正式合成乙。")]
            with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
                results = list(pool.map(lambda candidate: call("/versions", candidate), forks))
            assert sorted(status for status, _ in results) == [200, 409]
            winner = next(result["version"] for status, result in results if status == 200)
            rows = f.sql(f"SELECT xmin::text,to_jsonb(v) FROM ms_author_collaboration_versions v WHERE grant_id='{grant}' ORDER BY revision")
            assert f.sql(f"SELECT count(*) FROM ms_author_collaboration_versions WHERE grant_id='{grant}'") == "3"
            check_formal_ambiguous_admission(f, dll, env, first, grant, path, request_path,
                dict(save, parentId=winner["id"], requestId=uid(), content="授权配置反例。"), shared_facts, calls)

            def rejected():
                assert call()[0] == 409 and call(request_path)[0] == 409 and call("/versions", pending)[0] == 409

            f.sql(f"UPDATE ms_author_collaboration_grants SET expires_at=clock_timestamp() WHERE id='{grant}'")
            rejected()
            f.sql(f"UPDATE ms_author_collaboration_grants SET expires_at=clock_timestamp()+interval '8 minutes' WHERE id='{grant}'")
            source = f.sql(f"SELECT source_ids[1] FROM ms_author_collaboration_grants WHERE id='{grant}'")
            f.sql(f"INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{source}')")
            rejected()
            f.sql(f"DELETE FROM ms_continuation_deactivations WHERE source_id='{source}'")
            f.sql(f"UPDATE ms_author_collaboration_grants SET chapter_version=chapter_version+1 WHERE id='{grant}'")
            rejected()
            f.sql(f"UPDATE ms_author_collaboration_grants SET chapter_version=chapter_version-1 WHERE id='{grant}'")
            selection = f.sql(f"SELECT previous_selection_id FROM ms_author_collaboration_grants WHERE id='{grant}'")
            f.sql(f"UPDATE ms_author_collaboration_grants SET previous_selection_id='{uid()}' WHERE id='{grant}'")
            rejected()
            f.sql(f"UPDATE ms_author_collaboration_grants SET previous_selection_id='{selection}' WHERE id='{grant}'")
            f.sql(f"UPDATE ms_author_collaboration_grants SET revoked_at=clock_timestamp() WHERE id='{grant}'")
            rejected()
            assert f.sql(f"SELECT xmin::text,to_jsonb(v) FROM ms_author_collaboration_versions v WHERE grant_id='{grant}' ORDER BY revision") == rows
            assert f.sql("SELECT count(*) FROM hangfire.job") == job_count
            assert not calls and (f.blocked_snapshot(), v5_retained(f, first), shared_facts()) == before
            print("AUTHOR-02A formal host: default off; wrong owner/project/chapter/grant, expiry, revocation, source and stale predecessor/target blocked; exact same-key replay and one concurrent revision; legacy HOLD, approvals, fees and chosen first chapter unchanged; zero model, jobs or generation", flush=True)


def late_original_finished(f):
    return f.sql(f"""SELECT EXISTS (
        SELECT 1 FROM background_tasks t JOIN hangfire.job j ON j.id::text=t."HangfireJobId"
        WHERE t."Id"='{f.chapter}' AND t."RequestId"='{f.original}'
          AND t."Status"=3 AND t."FailureCode"='LOCAL_DOT_HOLD'
          AND t."FinishedAt" IS NOT NULL AND j.statename='Succeeded'
    )""") == "t"


def check_author_collaboration(f, dll, execute, first, selected, pins):
    with fork_v5_fixture(f, execute, "author01a", copy_mailbox=True):
        assert f.env["DotCloud__WriterDatabaseName"] == f.sql("SELECT current_database()") != DB
        # The shared fixture seeds an unstarted history for its retry tests. This copy instead runs
        # a fresh synthetic original request so the late reply uses the original task and ticket.
        f.sql(f"""DELETE FROM background_tasks WHERE "Id"='{f.chapter}'
                  AND "RequestId"='{f.original}' AND "FailureCode"='QUEUE_TIMEOUT';""")
        for sealed in f.old_files:
            sealed.unlink()
        f.sql((ROOT / "muse-space/tests/author-collaboration-fixture.sql").read_text(encoding="utf-8"))
        f.sql(f"""GRANT SELECT,UPDATE ON ms_author_collaboration_grants TO {ROLE};
                  GRANT SELECT,UPDATE(revoked_at) ON ms_author_collaboration_members TO {ROLE};
                  GRANT SELECT,INSERT ON ms_author_collaboration_versions,ms_author_collaboration_reviews,
                      ms_author_collaboration_adoptions TO {ROLE};""")
        native_path = f.chapter_api + "/first-case-native-draft-v1"
        original_sha = f.env["MUSESPACE_LOCAL_DOT_FIRST_CASE_SHA256"]
        original_body = dict(runId=f.batch, requestId=f.original, taskId=f.chapter,
                             approvedChapterVersion=f.version, approvalSha256=original_sha)
        old_attempt = f.retry, f.request, f.grant_sha
        f.retry, f.request, f.grant_sha = f.chapter, f.original, original_sha
        native_env = {k: v for k, v in f.env.items() if not k.startswith("MUSESPACE_NATIVE_SYNTHETIC_RETRY_")}
        author_base = f"http://127.0.0.1:{port()}"
        try:
            with contextlib.ExitStack() as hosts:
                upstream, model_calls = hosts.enter_context(author_model_counter())
                provider_pins = {f"{name}__BaseUrl": upstream for name in ("Llm", "OpenRouter", "DeepSeek", "Venice", "Embedding")}
                author_env = support_env(f, ROLE, ASPNETCORE_ENVIRONMENT="SyntheticAuthorCollaboration",
                    DOTNET_ENVIRONMENT="SyntheticAuthorCollaboration", ASPNETCORE_URLS=author_base,
                    ProtectedAuthorManuscript__SyntheticEnabled="true", **provider_pins)
                hosts.enter_context(f.host(dll, environment=native_env, label="author-original-writer"))
                hosts.enter_context(f.host(dll, environment=author_env, label="author-collaboration"))
                path = f.chapter_api + "/protected-author-manuscript-v1"
                assert http(native_path, f.token, original_body)[0] == 202
                wait(lambda: f.offer("LlmGenerate").exists())
                f.sql(f"""INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{pins[0]["sourceId"]}')""")
                approved = pins[1:]
                grant = create_collaboration_grant(f, first, selected, approved)
                before = f.blocked_snapshot(), v5_retained(f, first)
                original_proofs = [
                    *f.old_files, f.files / "native-phase-7.slot",
                    f.files / f"{f.chapter}.LlmGenerate.native-reserved.json",
                    *f.approval.iterdir(),
                ]
                proof_bytes = {path: path.read_bytes() for path in original_proofs}
                jobs = f.sql("SELECT count(*) FROM hangfire.job")
                def shared_facts():
                    return tuple(f.sql(f"""SELECT xmin::text,to_jsonb(t)::text FROM {table} t
                        WHERE "StoryProjectId"='{f.project}' ORDER BY "Id" """)
                        for table in ("chapter_events", "canon_facts", "plot_threads"))
                shared = shared_facts()
                assert http(path, f.token, base=author_base) == (
                    200, dict(grantId=grant, version=None, review=None, adoption=None, canAdopt=False))
                print("AUTHOR-01A API: independent author grant found with no saved versions", flush=True)
                first_text, revised_text = "合成作者写下第一版。", "合成作者确认修订版。"
                exercise_author_browser(f, author_base, firstText=first_text, revisionText=revised_text)

                def author(path_suffix="", body=None, token=f.token):
                    return http(path + path_suffix, token, body, base=author_base)

                status, latest = author()
                assert status == 200 and latest["version"]["content"] == revised_text
                second = latest["version"]
                assert second["revision"] == 2 and second["origin"] == "agent-assisted"
                assert second["contentSha256"] == sha(revised_text)
                version_status, earlier = author("/versions/" + second["parentId"])
                assert version_status == 200 and earlier["version"]["content"] == first_text
                assert earlier["version"]["contentSha256"] == sha(first_text)
                replay = dict(grantId=grant, requestId=second["requestId"],
                              parentId=second["parentId"], origin=second["origin"], content=revised_text)
                assert author("/versions", replay) == (200, latest)
                assert author("/versions", dict(replay, content="同键异参合成对照。"))[0] == 409
                foreign_token = jwt(uid(), author_env["Auth__JwtSecret"])
                foreign_project = path.replace(f.project, uid(), 1)
                assert author(token=foreign_token)[0] in (401, 403, 404)
                assert author("/versions", replay, token=foreign_token)[0] in (401, 403, 404)
                assert http(foreign_project, f.token, base=author_base)[0] in (403, 404)
                assert http(foreign_project + "/versions", f.token, replay, base=author_base)[0] in (403, 404)
                forks = [dict(replay, requestId=uid(), parentId=second["id"], content=word)
                         for word in ("并发修订甲。", "并发修订乙。")]
                with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
                    results = list(pool.map(lambda candidate: author("/versions", candidate), forks))
                assert sorted(code for code, _ in results) == [200, 409], results
                version = next(result["version"] for code, result in results if code == 200)
                assert version["revision"] == 3
                assert f.sql("SELECT count(*) FROM ms_author_collaboration_versions") == "3"
                assert f.sql("SELECT count(*) FROM hangfire.job") == jobs
                assert (f.blocked_snapshot(), v5_retained(f, first)) == before and shared_facts() == shared
                assert not model_calls
                print("AUTHOR-01A API: exact revision read, same-key replay, conflicting key, foreign owner/project and concurrent overwrite blocked; model, queue and shared facts delta 0", flush=True)

                versions = f.sql("SELECT xmin::text,to_jsonb(v)::text FROM ms_author_collaboration_versions v ORDER BY revision")
                f.answer("LlmGenerate", role_reply(SECOND_LINE))
                def original_held():
                    code, found = http(native_path + "/requests/" + f.original, f.token)
                    return code == 200 and found["taskId"] == f.chapter and found["outcome"] == "unconfirmed"
                # Readback may be unconfirmed while the job's terminal transaction is still pending.
                wait(lambda: original_held() and late_original_finished(f))
                assert not (f.files / (f.chapter + ".LlmGenerate.consumed")).exists()
                assert not f.sql(f"""SELECT "Payload"::jsonb->>'originalWriterReply' FROM chapter_draft_traces
                                     WHERE "TaskId"='{f.chapter}'""")
                terminal = f.blocked_snapshot()
                assert http(native_path, f.token, original_body)[0] == 409
                assert f.blocked_snapshot() == terminal
                assert {path: path.read_bytes() for path in original_proofs} == proof_bytes
                assert v5_retained(f, first)[:3] == before[1][:3]
                assert f.sql("SELECT xmin::text,to_jsonb(v)::text FROM ms_author_collaboration_versions v ORDER BY revision") == versions
                assert f.sql("SELECT count(*) FROM hangfire.job") == jobs
                assert f.count_new() == 0
                print("AUTHOR-01A original writer: late reply held, zero consumption or saved reply; original approval, reservation, fee proof and collaboration versions byte-stable", flush=True)

                pending = dict(replay, requestId=uid(), parentId=version["id"])
                f.sql(f"UPDATE ms_author_collaboration_grants SET expires_at=clock_timestamp()-interval '1 second' WHERE id='{grant}'")
                assert author()[0] == 409 and author("/versions", pending)[0] == 409
                f.sql(f"UPDATE ms_author_collaboration_grants SET expires_at=clock_timestamp()+interval '8 minutes' WHERE id='{grant}'")
                f.sql(f"UPDATE ms_author_collaboration_grants SET previous_selection_id='{uid()}' WHERE id='{grant}'")
                assert author()[0] == 409 and author("/versions", pending)[0] == 409
                f.sql(f"""UPDATE ms_author_collaboration_grants SET previous_selection_id='{selected["roleSelectionId"]}'
                          WHERE id='{grant}'""")
                expired_source, replacement = approved[0], uid()
                approved_text = "新批准的合成来源。"
                f.sql(f"""INSERT INTO ms_continuation_deactivations(source_id) VALUES ('{expired_source["sourceId"]}');
                    INSERT INTO ms_continuation_sources(id,chapter_id,owner_id,project_id,outline_id,version,purpose,
                        repository_commit,repository_path,line_number,content,byte_length,sha)
                    SELECT '{replacement}',chapter_id,owner_id,project_id,outline_id,1,purpose,repository_commit,
                        repository_path,777,'{approved_text}',{len(approved_text.encode())},'{sha(approved_text)}'
                    FROM ms_continuation_sources WHERE id='{expired_source["sourceId"]}';""")
                assert author()[0] == 409 and author("/versions", pending)[0] == 409
                f.sql(f"UPDATE ms_author_collaboration_grants SET revoked_at=clock_timestamp() WHERE id='{grant}'")
                active_pins = [dict(sourceId=replacement, version=1, sha=sha(approved_text)), *approved[1:]]
                formal_grant = create_collaboration_grant(f, first, selected, active_pins)
                check_formal_author_save(f, dll, first, formal_grant, shared_facts)
                remaining_versions = f"SELECT count(*) FROM ms_author_collaboration_versions WHERE grant_id<>'{formal_grant}'"
                fresh = create_collaboration_grant(f, first, selected, active_pins)
                assert author("/versions", pending)[0] == 409
                current = dict(replay, grantId=fresh, requestId=uid(), parentId=None, content="新授权下的合成版本。")
                assert author("/versions", current)[0] == 200
                assert author("/versions/" + version["id"])[0] == 404
                chapter_page = data_of(f.chapter_api, f.token, base=author_base)
                assert chapter_page["draftText"] is None and chapter_page["finalText"] is None
                assert f.sql(remaining_versions) == "4"
                check_author_review(f, dll, author_base, author_env, author, fresh, first, shared_facts)
                f.sql(f"""UPDATE chapters SET "Goal"="Goal" WHERE "Id"='{f.chapter}'""")
                assert author()[0] == 409 and author("/versions", current)[0] == 409
                assert f.sql(remaining_versions) == "5"
                assert f.sql("SELECT count(*) FROM hangfire.job") == jobs
                assert f.count_new() == 0
                assert shared_facts() == shared and not model_calls
                print("AUTHOR-01A grants: expired, wrong selected parent, replaced-source, revoked-grant and stale-target blocked; new pinned source authorized", flush=True)
        finally:
            f.retry, f.request, f.grant_sha = old_attempt


def run_v5(root, dll, execute, connection):
    canonical = json.dumps(role_policy(), ensure_ascii=False, separators=(",", ":"))
    f = Fixture(root, execute, connection, "continuation-v5", role_policy=canonical)
    selected = adopt_first(f, dll)
    first, pins, expected_offer = prepare_second(f, dll, selected)
    before = v5_retained(f, first)
    check_v5_refusals(f, dll, execute, first, pins[0]["sourceId"])
    check_author_collaboration(f, dll, execute, first, selected, pins)
    assert v5_retained(f, first) == before
    with f.host(dll, label="v5-writer"):
        status, state = http(f.path, f.token)
        assert status == 200 and state["state"] == "ready", ("v5 retry readiness", status, state)
        before_bad_sha = f.blocked_snapshot()
        assert f.post({**f.body, "approvalSha256": "d" * 64})[0] == 409
        assert f.count_new() == 0 and f.blocked_snapshot() == before_bad_sha
        print("v5 incorrect approval digest: 409, zero retry side effects", flush=True)
        fixture = f.root / "v5-browser.json"
        expected = ROLE_NAME + SECOND_LINE
        phase.write(fixture, dict(api=BASE, path=f.page, user={"id": f.owner, "role": "User"}, token=f.token,
                                  expectedDraft=expected, requestId=f.request))
        with (f.root / "browser.log").open("wb") as output:
            browser = subprocess.Popen(["node", "scripts/verify-native-synthetic-retry.cjs", str(fixture)], env=ENV,
                                       stdout=output, stderr=output)
            try:
                def writer(projection):
                    prompt = projection["userPrompt"]
                    system = projection["systemPrompt"]
                    selected_body = selected["finalText"]
                    assert prompt.count(selected_body) == 1 and selected_body not in system
                    assert all(text not in prompt + system for text in UNSELECTED)
                    assert sha(system + "\0" + prompt) == expected_offer == projection["binding"]["promptSha256"]
                    assert ROLE_ID in prompt
                    print("v5 captured fake writer projection: exact adopted text once, wrong/unselected text absent, preflight digest equal", flush=True)
                    return role_reply(SECOND_LINE)
                f.answer("LlmGenerate", writer)
                f.answer("SemanticJudge", dict(scores=REVIEW_SCORES, must_include_checks=[]))
                f.answer("SummaryGround", summary_review(SECOND_LINE))
                def selected_evidence(projection):
                    scope = json.loads(projection["userPrompt"])
                    assert scope["sourceFinal"] == selected["finalText"] and scope["pin"]["sourceChapterId"] == first
                    assert scope["pin"]["sourceTaskId"] == selected["lastDraftTaskId"]
                    return dict(policyVersion=1, candidateSha256=scope["candidateSha256"], sourceFinalSha256=scope["sourceFinalSha256"],
                                coverage=[dict(u, kind="new", verdict="compatible", reason="本章新行动", claims=[])
                                          for u in scope["candidateUnits"]])
                f.answer("SelectedSourceEvidence", selected_evidence)
                wait(lambda: f.get()[1] and f.get()[1]["state"] == "draftSaved")
                assert browser.wait(timeout=25) == 0
                assert data_of(f.chapter_api, f.token)["draftText"] == expected
                assert f.count_new() == 1
                f.evidence(1)
                assert len(list(f.files.glob(f.retry + ".*.synthetic-retry-reserved.json"))) == 4
                assert len(list(f.files.glob("native-phase-*.slot"))) == 6
                assert v5_retained(f, first) == before
                print("v5 browser/private HTTP/PG: one new task, one writer reservation and consumption, four retry phases, exact refresh", flush=True)
                f.sql(f"""UPDATE chapters SET "Goal"="Goal" WHERE "Id"='{f.chapter}'""")
                held_chapter = data_of(f.chapter_api, f.token)
                assert held_chapter["managedPublicationState"] == "held"
                assert held_chapter["protectedDraftWithheld"] is True
                assert all(held_chapter[key] is None for key in ("draftText", "draftSummary", "draftTextHash"))
                assert f.get()[1]["state"] == "held"
                assert f.count_new() == 1
                f.evidence(1)
                assert v5_retained(f, first) == before
                print("v5 readback: identical saved text withheld after chapter version drift; original evidence untouched", flush=True)
            finally:
                if browser.poll() is None:
                    browser.terminate()
                    browser.wait(timeout=8)
                print((f.root / "browser.log").read_text()[-2500:])


def run_cases(root, dll, execute, connection):
    good = Fixture(root, execute, connection, "browser")
    with good.host(dll):
        assert http(good.chapter_api + "/generate-draft", good.token, {})[0] == 405
        assert good.post({**good.body, "approvalSha256": "d" * 64})[0] == 409
        fixture = good.root / "browser.json"
        phase.write(fixture, dict(api=BASE, path=good.page, user={"id": good.owner, "role": "User"}, token=good.token))
        with (good.root / "browser.log").open("wb") as output:
            browser = subprocess.Popen(["node", "scripts/verify-native-synthetic-retry.cjs", str(fixture)], env=ENV,
                                       stdout=output, stderr=output)
            try:
                scheduler = concurrent.futures.ThreadPoolExecutor(max_workers=6)
                # The browser drives the initial request; parallel copies test the durable binding while the writer waits.
                wait(lambda: good.offer("LlmGenerate").exists() or browser.poll() is not None)
                if not good.offer("LlmGenerate").exists():
                    raise RuntimeError("Browser never admitted a writer")
                with scheduler:
                    codes = list(scheduler.map(lambda _: good.post()[0], range(6)))
                assert codes == [202] * 6 and good.count_new() == 1
                assert good.post({**good.body, "requestId": uid()})[0] == 409
                good.answer("LlmGenerate", {"scene_text": BODY, "summary": SUMMARY})
                scores = dict.fromkeys(("goal_adherence","character_fidelity","temporal_boundary","continuity","reveal_compliance"), .95)
                good.answer("SemanticJudge", {"scores": scores, "must_include_checks": []})
                good.answer("SummaryGround", {"accurate": True, "corrected": "", "issues": []})
                wait(lambda: good.get()[1] and good.get()[1]["state"] == "draftSaved")
                assert browser.wait(timeout=25) == 0
                assert http(good.chapter_api, good.token)[1]["draftText"] == BODY
                assert good.count_new() == 1
                good.evidence(1)
                print("browser/private HTTP/PG: one writer reservation, one writer consumption, draft reread, old order unchanged", flush=True)
            finally:
                if browser.poll() is None:
                    browser.terminate()
                    browser.wait(timeout=8)
                print((good.root / "browser.log").read_text()[-2500:])
    check_duplicate_dispatch(root, dll, execute, connection)
    check_duplicate_approvals(root, dll, execute, connection)
    for case in ("sealInterrupted", "taskInterrupted", "ackInterrupted", "receiptInterrupted", "consumeInterrupted",
                 "wrongReply", "feeRevoked", "conflictingOriginal", "versionChanged", "retainedDraft", "ownerRevoked"):
        f = Fixture(root, execute, connection, case)
        if case == "conflictingOriginal":
            execute(f"""INSERT INTO chapter_draft_traces ("TaskId","Payload") VALUES
              ('{f.chapter}','{{"buildVersion":"fixture","writerInputTokens":"invalid","modelDispatchStarted":true}}');""")
            f.before = f.old_snapshot()
        with f.fault(case), f.host(dll):
            if case == "sealInterrupted":
                phase.write(f.files / (f.retry + ".native-admission.json.publishing"), {})
            if case == "feeRevoked":
                f.fee_path.unlink()
            if case == "versionChanged":
                execute(f"""UPDATE chapters SET "Goal"='版本变化' WHERE "Id"='{f.chapter}'""")
            if case == "retainedDraft":
                execute(f"""UPDATE chapters SET "DraftText"='原稿', "LastDraftTaskId"='{f.chapter}'
                             WHERE "Id"='{f.chapter}'""")
            if case == "ownerRevoked":
                execute(f"""UPDATE story_projects SET "UserId"=NULL WHERE "Id"='{f.project}'""")
            if case in ("wrongReply", "ackInterrupted", "receiptInterrupted", "consumeInterrupted"):
                with concurrent.futures.ThreadPoolExecutor(max_workers=6) as workers:
                    replies = list(workers.map(lambda i: f.post() if i % 2 == 0 else
                                              f.post({**f.body, "requestId": uid()}), range(6)))
                assert all(code == 409 for code, _ in replies[1::2])
                assert all(code in (202,409) for code, _ in replies[::2])
                if case == "ackInterrupted":
                    assert any(code == 409 for code, _ in replies[::2])
                assert f.post()[0] == 202
                assert f.count_new() == 1
                wait(lambda: f.offer("LlmGenerate").exists())
                if case == "consumeInterrupted":
                    phase.write(f.mail / (f.retry + ".LlmGenerate.consumed.publishing"), {})
                f.answer("LlmGenerate", {"scene_text": BODY, "summary": SUMMARY},
                         corrupt=case in ("wrongReply", "ackInterrupted"))
                wait(lambda: f.get()[1] and f.get()[1]["state"] == "held")
                f.evidence(0)
                assert http(f.chapter_api, f.token)[1]["draftText"] is None
                if case == "consumeInterrupted":
                    trace = f.sql(f"""SELECT "Payload"::jsonb ->> 'originalWriterReply'
                                     FROM chapter_draft_traces WHERE "TaskId"='{f.retry}'""")
                    assert json.loads(trace)["scene_text"] == BODY
            else:
                expected = (403, 404) if case == "ownerRevoked" else (409,)
                assert f.post()[0] in expected and f.count_new() == 0
                assert not list(f.files.glob("*.synthetic-retry-reserved.json"))
                assert f.old_snapshot() == f.before
            print(f"protected case {case} passed", flush=True)
        if case in ("sealInterrupted", "taskInterrupted"):
            with f.host(dll):
                assert f.get()[1]["state"] == "held" and f.post()[0] == 409 and f.count_new() == 0
                assert f.old_snapshot() == f.before
                print("restart after seal: exact hold, no enqueue", flush=True)
        if case in ("ackInterrupted", "consumeInterrupted"):
            with f.host(dll):
                assert f.get()[1]["state"] == "held" and f.post()[0] == 202 and f.count_new() == 1
                f.evidence(0)
                print("restart after uncertain dispatch: retained exact task, no new offer", flush=True)
    crashed = Fixture(root, execute, connection, "workerCrash")
    with crashed.host(dll) as host:
        assert crashed.post()[0] == 202
        wait(lambda: crashed.offer("LlmGenerate").exists())
        assert crashed.get()[1]["state"] == "running"
        host.kill()
        host.wait(timeout=8)
    with crashed.host(dll):
        assert crashed.get()[1]["state"] == "held" and crashed.post()[1]["state"] == "held"
        assert crashed.count_new() == 1
        crashed.evidence(0)
        print("worker crash after offer: exact HOLD after restart, one writer reservation", flush=True)


def main():
    global BASE
    assert len(sys.argv) == 2 and Path("/var/run/docker.sock").is_socket(), "requires explicit disposable sandbox"
    assert len(sys.argv[1]) == 64 and all(c in "0123456789abcdef" for c in sys.argv[1])
    assert run("docker", "inspect", "-f", "{{.Config.Image}}", sys.argv[1]).strip() == b"pgvector/pgvector:pg17"
    BASE = f"http://127.0.0.1:{port()}"
    with tempfile.TemporaryDirectory(prefix="native-synthetic-retry-") as temp, private_db(sys.argv[1]) as (execute, conn):
        root = Path(temp)
        api = Path("src/MuseSpace.Api/bin/Release/net10.0")
        shutil.copytree(ROOT / "muse-space" / api, root / api, ignore=shutil.ignore_patterns("appsettings*.json"))
        shutil.copytree(ROOT / "muse-space/prompts", root / "prompts")
        run_v5(root, root / api / "MuseSpace.Api.dll", execute, conn)
        run_cases(root, root / api / "MuseSpace.Api.dll", execute, conn)


if __name__ == "__main__":
    main()
