#!/usr/bin/env python3
"""Real private API and mailbox on loopback, with a dedicated synthetic PostgreSQL database."""
import base64
import concurrent.futures
import contextlib
import datetime as dt
import hashlib
import hmac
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
import time
import urllib.error
import urllib.request
import uuid

ROOT = Path(__file__).resolve().parents[1]
DB = "muse_retry03b_fixture"
ROLE = "muse_retry03b_writer"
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


def http(path, token, data=None):
    req = urllib.request.Request(BASE + path, None if data is None else json.dumps(data).encode(),
                                 {"Authorization": "Bearer " + token, "Content-Type": "application/json"})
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
        def execute(text):
            return run("docker", "exec", "-i", container, "psql", "-p", str(pg_port), "-U", "postgres",
                       "-XAtq", "-v", "ON_ERROR_STOP=1", "-d", DB, data=text.encode()).decode().strip()
        dump = ("docker", "exec", sandbox, "pg_dump", "-U", "postgres", "-d", "muse_sandbox",
                "--no-owner", "--no-privileges")
        execute(run(*dump, "--schema-only").decode())
        execute(run(*dump, "--data-only", "-t", 'public."__EFMigrationsHistory"', "-t",
                    "public.schema_migrations", "-t", "hangfire.schema").decode())
        execute(f"""CREATE ROLE {ROLE} LOGIN PASSWORD '{password}';
            GRANT USAGE ON SCHEMA public,hangfire,memory TO {ROLE};
            GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA public,hangfire,memory TO {ROLE};
            GRANT USAGE,SELECT ON ALL SEQUENCES IN SCHEMA public,hangfire,memory TO {ROLE};""")
        yield execute, f"Host=127.0.0.1;Port={pg_port};Database={DB};Username={ROLE};Password={password}"
    finally:
        run("docker", "stop", "-t", "3", container)


class Fixture:
    def __init__(self, root, execute, connection, mode):
        self.sql = execute
        self.connection = connection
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
        branch, outline = stable("branch", project), stable("outline", project)
        phone = str(secrets.randbelow(10**11)).zfill(11)
        execute(f"""INSERT INTO users ("Id","PhoneNumber","Role","CreatedAt") VALUES ('{self.owner}','{phone}','User',now());
          INSERT INTO story_projects ("Id","UserId","Name","OutlineType","CreatedAt","UpdatedAt")
            VALUES ('{project}','{self.owner}','合成首案','原创主线',now(),now());
          INSERT INTO outline_chains ("Id","StoryProjectId","Name","Mode","DisplayOrder","CreatedAt")
            VALUES ('{branch}','{project}','合成分支',0,0,now());
          INSERT INTO story_outlines ("Id","StoryProjectId","ChainId","ChainIndex","Name","Mode","DivergencePolicy","IsDefault","CreatedAt","UpdatedAt")
            VALUES ('{outline}','{project}','{branch}',1,'合成大纲',0,0,true,now(),now());
          INSERT INTO chapters ("Id","StoryProjectId","StoryOutlineId","Number","Status","Title","Goal","Summary","IdentityPolicyJson")
            VALUES ('{chapter}','{project}','{outline}',1,0,'窗边','写玛拉看雪','玛拉在窗边看雪。','{POLICY}');""")
        ticks = int(execute(f"""SELECT 621355968000000000+(extract(epoch FROM "UpdatedAt")*10000000)::bigint
                                  FROM story_outlines WHERE "Id"='{outline}'"""))
        self.version = int(execute(f"""SELECT xmin::text FROM chapters WHERE "Id"='{chapter}'"""))
        execute(f"""INSERT INTO background_tasks ("Id","TaskType","Status","Progress","Title","CreatedAt","UpdatedAt","FinishedAt",
         "StoryProjectId","ChapterId","UserId","Provider","RequestId","ChapterVersion","FailureCode")
           VALUES ('{chapter}',2,3,0,'合成旧单未发',now()-interval '30 minutes',now(),now(),'{project}','{chapter}',
                   '{self.owner}','DotCloud','{self.original}',{self.version},'QUEUE_TIMEOUT');""")
        expiry = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(minutes=30)).strftime("%Y-%m-%dT%H:%M:%SZ")
        m = dict(contractVersion=2, runId=self.batch, ownerId=self.owner, projectId=project, branchId=branch,
                 outlineId=outline, chapterId=chapter, chapterNumber=1, chapterVersion=self.version,
                 requestId=self.original, taskId=chapter, maxRunPhaseCalls=6, phaseBudget=6, expiresUtc=expiry,
                 outlineVersionUtcTicks=ticks, goalSha256=sha("写玛拉看雪"), planSummarySha256=sha(SUMMARY),
                 titleSha256=sha("窗边"), identityPolicySha256=sha(POLICY), prior=[])
        original_path = self.approval / "original"
        phase.write(original_path, m)
        original_sha = sha(original_path.read_bytes())
        admitted = {k: m[k] for k in ("runId", "requestId", "taskId", "ownerId", "projectId", "branchId",
                                      "outlineId", "chapterId", "chapterNumber", "chapterVersion",
                                      "phaseBudget", "maxRunPhaseCalls")}
        admitted["approvalSha256"] = original_sha
        self.old_files = [self.files / (chapter + ".native-admission.json"), self.files / "native-chapter-1.slot"]
        for path in self.old_files:
            phase.write(path, admitted)
        run_pin = dict(run=self.batch, owner=self.owner, project=project, branch=branch, outline=outline,
                       max=6, root=str(self.files))
        phase.write(self.files / "native-run.json", run_pin)
        grant_path = self.grant_path = self.approval / "retry"
        phase.write(grant_path, dict(taskId=self.retry, requestId=self.request, originalTaskId=chapter,
                    originalRequestId=self.original, originalApprovalSha256=original_sha, chapterVersion=self.version,
                    expiresUtc=expiry, phaseLimit=3, cumulativePhaseLimit=6))
        self.grant_sha = sha(grant_path.read_bytes())
        self.fee_path = self.approval / "fee"
        phase.write(self.fee_path, dict(authorizationId=uid(), retryApprovalSha256=self.grant_sha, ownerId=self.owner,
                    taskId=self.retry, requestId=self.request, expiresUtc=expiry,
                    priorOccupiedUnits=1, writerUnits=1, totalUnits=2))
        secret = secrets.token_hex(32)
        self.token = jwt(self.owner, secret)
        self.body = dict(runId=self.batch, requestId=self.request, taskId=self.retry,
                         approvedChapterVersion=self.version, approvalSha256=self.grant_sha)
        self.page = f"/projects/{project}/chapters/{chapter}"
        self.chapter_api = "/api" + self.page
        self.path = self.chapter_api + "/first-case-native-draft-v1/retry"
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
                        MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS=str(self.files),
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_MANIFEST=str(grant_path),
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_SHA256=self.grant_sha,
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE=str(self.fee_path),
                        MUSESPACE_NATIVE_SYNTHETIC_RETRY_FEE_SHA256=sha(self.fee_path.read_bytes()))
        self.before = self.old_snapshot()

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
    def host(self, dll, expect_startup_hold=False):
        inspect = ROOT / "muse-space/src/MuseSpace.Api/Extensions/PrivateWriterSchema.cs"
        catalog = inspect.read_text().split('CatalogSql = """')[1].split('""";')[0]
        self.env["DotCloud__InstalledSchemaSha256"] = self.sql("SET search_path TO pg_catalog,public;" + catalog)
        log = self.root / "api.log"
        with log.open("wb") as stream:
            process = subprocess.Popen(["dotnet", str(dll)], cwd=dll.parent, env=self.env, stdout=stream, stderr=stream)
            try:
                def ready():
                    code = process.poll()
                    if code is not None:
                        if expect_startup_hold:
                            return True
                        raise RuntimeError("private host exited before listen")
                    return http("/api/version", self.token)[0] == 200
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
        run_cases(root, root / api / "MuseSpace.Api.dll", execute, conn)


if __name__ == "__main__":
    main()
