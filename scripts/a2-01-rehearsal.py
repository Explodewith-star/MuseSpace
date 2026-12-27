#!/usr/bin/env python3
"""Run A2-01 in newly created loopback-only disposable PostgreSQL containers."""
import argparse
import contextlib
import importlib.util
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("a2_fixture", ROOT / "scripts/a2-01-fixture.py")
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
restore_spec = importlib.util.spec_from_file_location("a2_restoration", ROOT / "scripts/a2-01-restoration.py")
restoration = importlib.util.module_from_spec(restore_spec)
restore_spec.loader.exec_module(restoration)
native = fixture.native
IMAGE = "pgvector/pgvector@sha256:ac08538c6f8b9904c33c8224c5e5706dbe760aca29db1d096972b4052c22a75d"
DB = "muse_a201_synthetic"
ROLE = "muse_a201_author"
PROOF = "/a2/proof"
PROXY = """
import asyncio
async def relay(reader, writer):
    try:
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()
    except OSError:
        pass
    finally:
        writer.close()
async def client(reader, writer):
    upstream, backend = await asyncio.open_connection('127.0.0.1', 5180)
    await asyncio.gather(relay(reader, backend), relay(upstream, writer))
async def main():
    server = await asyncio.start_server(client, '0.0.0.0', 5181)
    async with server:
        await server.serve_forever()
asyncio.run(main())
"""


def call(*args, data=None, env=None, timeout=45):
    result = subprocess.run(args, input=data, capture_output=True, env=env, timeout=timeout)
    if result.returncode:
        error = result.stderr.decode(errors="replace")[-1800:]
        raise RuntimeError(f"{Path(args[0]).name} failed ({result.returncode}): {error}")
    return result.stdout


def docker(*args, data=None, env=None, timeout=45):
    return call("docker", *args, data=data, env=env, timeout=timeout)


def text(*args):
    return docker(*args).decode().strip()


def version_probe():
    return call("git", "-C", str(ROOT), "rev-parse", "HEAD").decode().strip()


class Sandbox:
    def __init__(self, name, runtime, artifacts, volume=None):
        self.name = name
        self.proxy = name + "-proxy"
        self.runtime = runtime
        self.artifacts = artifacts
        self.volume = volume
        self.password = secrets.token_hex(24)
        self.secret = secrets.token_hex(32)

    def __enter__(self):
        env = dict(os.environ, POSTGRES_PASSWORD=self.password, POSTGRES_DB=DB)
        mapping = ["--mount", f"type=volume,src={self.volume},dst=/var/lib/postgresql/data"] if self.volume else []
        docker("run", "-d", "--rm", "--name", self.name, "--label", "musespace.a201.synthetic=true",
               "-e", "POSTGRES_PASSWORD", "-e", "POSTGRES_DB", *mapping,
               "-p", "127.0.0.1::5432", "-p", "127.0.0.1::5181", IMAGE, env=env)
        try:
            native.wait(lambda: subprocess.run(
                ["docker", "exec", self.name, "pg_isready", "-q", "-h", "127.0.0.1", "-d", DB],
                capture_output=True).returncode == 0, 40)
            self.pg_port = text("port", self.name, "5432/tcp").split(":")[-1]
            self.data_volume = text("inspect", "--format",
                '{{range .Mounts}}{{if eq .Destination "/var/lib/postgresql/data"}}{{.Name}}{{end}}{{end}}', self.name)
            if not self.data_volume:
                raise RuntimeError("dedicated synthetic PostgreSQL volume is required")
            port = text("port", self.name, "5181/tcp").split(":")[-1]
            self.origin = f"http://127.0.0.1:{port}"
            if self.runtime is None:
                return self
            docker("exec", self.name, "mkdir", "-p", "/a2/runtime", "/a2/api", PROOF)
            if self.runtime.is_dir():
                docker("cp", str(self.runtime) + "/.", self.name + ":/a2/runtime", timeout=90)
            else:
                docker("cp", str(self.runtime), self.name + ":/a2/runtime.tar.gz")
                docker("exec", self.name, "tar", "-xzf", "/a2/runtime.tar.gz", "-C", "/a2/runtime")
            docker("cp", str(self.artifacts / "api") + "/.", self.name + ":/a2/api")
            docker("run", "-d", "--rm", "--name", self.proxy, "--label", "musespace.a201.synthetic=true",
                   "--network", "container:" + self.name, "python:3.12-slim-bookworm", "python", "-c", PROXY)
            return self
        except BaseException:
            self.__exit__(None, None, None)
            raise

    def __exit__(self, *_):
        for name in (self.proxy, self.name):
            subprocess.run(["docker", "stop", "-t", "3", name], capture_output=True, timeout=18)
            # docker stop may return before --rm releases its named-volume reference.
            native.wait(lambda: subprocess.run(["docker", "container", "inspect", name],
                capture_output=True, timeout=8).returncode != 0, 20)

    def sql(self, command):
        return docker("exec", "-i", self.name, "psql", "-U", "postgres", "-d", DB,
                      "-XAtq", "-v", "ON_ERROR_STOP=1", data=command.encode()).decode().strip()

    def initialize(self, ef):
        connection = f"Host=127.0.0.1;Port={self.pg_port};Database={DB};Username=postgres;Password={self.password}"
        env = dict(os.environ, MUSESPACE_CONN=connection, ConnectionStrings__DefaultConnection=connection,
                   DOTNET_ROLL_FORWARD="Major")
        # The design-time factory runs migrations in this fresh container only.
        call(str(ef), "database", "update", "--configuration", "Release", "--no-build",
             "--project", str(ROOT / "muse-space/src/MuseSpace.Infrastructure"),
             "--startup-project", str(ROOT / "muse-space/src/MuseSpace.Api"), env=env, timeout=90)
        self.sql(f"""CREATE ROLE {ROLE} LOGIN PASSWORD '{self.password}';
            CREATE SCHEMA IF NOT EXISTS hangfire;
            CREATE TABLE IF NOT EXISTS hangfire.job (id bigint PRIMARY KEY);
            GRANT USAGE ON SCHEMA public,hangfire TO {ROLE};
            GRANT SELECT,INSERT,UPDATE,DELETE ON ALL TABLES IN SCHEMA public TO {ROLE};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT,INSERT,UPDATE,DELETE ON TABLES TO {ROLE};
            GRANT SELECT ON ALL TABLES IN SCHEMA hangfire TO {ROLE};""")

    def install_proof(self, proofs, folder):
        folder.mkdir(exist_ok=True)
        for filename, data in proofs.items():
            (folder / filename).write_text(fixture.compact(data), encoding="utf-8")
        self.install_proof_directory(folder)

    def install_proof_directory(self, folder):
        docker("cp", str(folder) + "/.", self.name + ":" + PROOF)
        docker("exec", self.name, "sh", "-ec",
               'chown -R "$(id -u):$(id -g)" /a2/proof; chmod 700 /a2/proof; chmod 600 /a2/proof/*')

    def host(self, profile, adoption=None, protection=None, read_only=False):
        keys = dict(ownerId=profile["owner"], projectId=profile["project"], outlineId=profile["outline"],
                    chapterId=profile["chapter"], grantId=profile["grant"], basisSha256=profile["basis"],
                    expiresUtc=profile["expires"])
        review = dict(grantId=profile["grant"], reviewerId=profile["reviewer"], expiresUtc=profile["expires"])
        role = "muse_a201_reader" if read_only else ROLE
        settings = dict(ASPNETCORE_ENVIRONMENT="PrivateAuthorCollaboration",
                        DOTNET_ENVIRONMENT="PrivateAuthorCollaboration", ASPNETCORE_URLS="http://127.0.0.1:5180",
                        ConnectionStrings__DefaultConnection=f"Host=127.0.0.1;Database={DB};Username={role};Password={self.password}",
                        Auth__JwtSecret=self.secret, FirstCaseNativeDraft__Enabled="true",
                        ProtectedAuthorAdmission__Enabled="true", ProtectedAuthorAdmission__Grant=fixture.compact(keys),
                        ProtectedAuthorAdmission__ReviewEnabled="true", ProtectedAuthorAdmission__ReviewGrant=fixture.compact(review),
                        MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS=PROOF, Data__BasePath="/a2/data",
                        Serilog__Using__0="Serilog.Sinks.Console", Serilog__WriteTo__0__Name="Console")
        if adoption:
            settings.update(ProtectedAuthorAdmission__AdoptionEnabled="true",
                            ProtectedAuthorAdmission__AdoptionGrant=fixture.compact(adoption))
        if read_only:
            settings["ProtectedAuthorAdmission__RecoveryReadOnly"] = "true"
        if protection:
            settings["ProtectedAuthorAdmission__VerifiedBackup"] = fixture.compact(protection)
        flags = [argument for key in settings for argument in ("-e", key)]
        docker("exec", "-d", *flags, self.name, "sh", "-c",
               "cd /a2/api && echo $$ >/a2/host.pid && exec /a2/runtime/dotnet MuseSpace.Api.dll >/a2/host.log 2>&1",
               env=dict(os.environ, **settings))
        try:
            native.wait(lambda: native.http("/api/version", "", base=self.origin)[0] == 200, 24)
        except Exception:
            print(text("exec", self.name, "tail", "-12", "/a2/host.log"), flush=True)
            raise

    def stop_host(self):
        docker("exec", self.name, "sh", "-c", 'kill -TERM "$(cat /a2/host.pid)"')
        time.sleep(1)

    def api(self, path, token="", data=None):
        code, out = native.http(path, token, data, base=self.origin)
        if code != 200:
            print(text("exec", self.name, "/a2/runtime/dotnet", "--list-runtimes"), flush=True)
            print(self.sql("SELECT version()"), flush=True)
            print(text("exec", self.name, "stat", "-c", "%u %g %a", PROOF, PROOF + "/native-run.json"), flush=True)
        assert code == 200, (path.rsplit("/", 1)[-1], code)
        return out

    def backup(self, archive):
        docker("exec", "-u", "postgres", self.name, "pg_basebackup", "-D", "/tmp/a201-physical",
               "-U", "postgres", "-X", "stream", "--checkpoint=fast", timeout=90)
        docker("exec", self.name, "pg_verifybackup", "/tmp/a201-physical", timeout=45)
        with archive.open("wb") as output:
            subprocess.run(["docker", "exec", self.name, "tar", "-C", "/tmp/a201-physical", "-cf", "-", "."],
                           stdout=output, check=True, timeout=60)
        manifest = json.loads(text("exec", self.name, "cat", "/tmp/a201-physical/backup_manifest"))
        return dict(walRanges=manifest["WAL-Ranges"], manifestChecksum=manifest["Manifest-Checksum"])

    def initialize_recovery_role(self):
        # Startup installs only an isolated login role, with no chapter/business update rights.
        self.sql(f"""CREATE ROLE muse_a201_reader LOGIN PASSWORD '{self.password}';
            GRANT USAGE ON SCHEMA public,hangfire TO muse_a201_reader;
            GRANT SELECT ON ALL TABLES IN SCHEMA public,hangfire TO muse_a201_reader;
            GRANT UPDATE ("LastLoginAt") ON users TO muse_a201_reader;""")


def product_adoption(box, profile):
    owner = box.api("/api/auth/login", data=dict(phoneNumber=profile["ownerPhone"]))["token"]
    reviewer = box.api("/api/auth/login", data=dict(phoneNumber=profile["reviewerPhone"]))["token"]
    path = f"/api/projects/{profile['project']}/chapters/{profile['chapter']}/protected-author-manuscript-v1"

    def save(text, parent, origin):
        return box.api(path + "/versions", owner, dict(grantId=profile["grant"], requestId=native.uid(),
                       parentId=parent, content=text, origin=origin))["version"]

    a = save(fixture.A, None, "author")
    b = save(fixture.B, a["id"], "agent-assisted")
    assert b["parentId"] == a["id"] and b["contentSha256"] == native.sha(fixture.B)
    binding = dict(grantId=profile["grant"], versionId=b["id"], contentSha256=b["contentSha256"], basisSha256=b["basisSha256"])
    review = box.api(path + "/independent-review", reviewer,
                     dict(binding, requestId=native.uid(), decision="passed", notes=fixture.NOTES))["review"]
    admission = {k: v for k, v in binding.items() if k != "basisSha256"}
    admission.update(reviewId=review["id"], expiresUtc=profile["expires"])
    box.stop_host()
    box.host(profile, admission)
    selected = box.api(path + "/adoptions", owner, dict(binding, reviewId=review["id"], requestId=native.uid()))
    assert selected["adoption"]["versionId"] == b["id"] and selected["review"]["id"] == review["id"]
    return selected, admission


def browse(box, profile, artifacts, folder, baseline, protected=False, selected_text=fixture.B, choose=False):
    config = folder / "browser.json"
    config.write_text(fixture.compact(dict(api=box.origin,
        path=f"/projects/{profile['project']}/chapters/{profile['chapter']}", phone=profile["ownerPhone"],
        webRoot=str(artifacts / "web"), authorManuscript=True, authorStage="a2-export",
        baseline=baseline, protected=protected, selectedText=selected_text, choose=choose)), encoding="utf-8")
    result = call("node", str(artifacts / "browser.cjs"), str(config), timeout=75).decode()
    print(result, end="", flush=True)
    return None if baseline else json.loads(result.strip().splitlines()[-1])


def cipher(openssl, key_file, source, destination, decrypt=False):
    passphrase = key_file.read_text(encoding="utf-8").strip()
    if len(passphrase) < 24:
        raise ValueError("A2-01 requires a separately available fixture key")
    flags = ["-d"] if decrypt else ["-salt"]
    call(str(openssl), "enc", "-aes-256-cbc", "-pbkdf2", "-iter", "200000", *flags,
         "-pass", "env:MUSE_A201_BACKUP_KEY", "-in", str(source), "-out", str(destination),
         env=dict(os.environ, MUSE_A201_BACKUP_KEY=passphrase), timeout=90)


@contextlib.contextmanager
def imported_volume(cluster):
    name = "muse-a201-data-" + secrets.token_hex(5)
    docker("volume", "create", "--label", "musespace.a201.synthetic=true", name)
    try:
        # The named volume was just created and the import fails before opening a nonempty target.
        with cluster.open("rb") as stream:
            subprocess.run(["docker", "run", "--rm", "--network", "none", "-i", "--entrypoint", "sh",
                            "--mount", f"type=volume,src={name},dst=/restore", IMAGE, "-ec",
                            'test -z "$(ls -A /restore)" && tar -xf - -C /restore && chown -R postgres:postgres /restore && chmod 700 /restore'],
                           stdin=stream, capture_output=True, check=True, timeout=70)
        docker("run", "--rm", "--network", "none", "--mount", f"type=volume,src={name},dst=/restore,readonly",
               "--entrypoint", "pg_verifybackup", IMAGE, "/restore", timeout=60)
        yield name
    finally:
        docker("volume", "rm", name)


def running_container(name):
    result = subprocess.run(["docker", "ps", "-q", "--filter", f"name=^/{name}$"], capture_output=True, check=True)
    return bool(result.stdout.strip())


def database_refusals(cluster, witness, proof):
    """Each mutation is confined to a separate copy, before any application access."""
    expected, scope = witness["facts"], witness["profile"]
    for code, sql in (
        ("N1", None),
        ("N3", "DELETE FROM ms_author_collaboration_adoptions; DELETE FROM ms_author_collaboration_reviews;"),
        ("N4", 'UPDATE background_tasks SET "Status"=1;'),
        ("N5", "UPDATE ms_continuation_sources SET repository_path='equally-sized-source-set';"),
    ):
        with imported_volume(cluster) as volume, Sandbox(
            "muse-a201-" + code.lower() + "-" + secrets.token_hex(5), None, None, volume
        ) as box:
            if sql:
                box.sql(sql)
            target = dict(scope, project=native.uid()) if code == "N1" else scope
            state = restoration.snapshot(box, target)
            try:
                restoration.verify_snapshot(state, expected, proof)
            except restoration.Held as held:
                assert held.reason.startswith(code + ":"), held.reason
                assert restoration.snapshot(box, target) == state
                print(held.reason + "，拒绝前后快照相同", flush=True)
            else:
                raise AssertionError(f"{code}: unexpected release")


def recover(args, artifacts, scratch, witness):
    clock = time.monotonic
    start = clock()
    bundle = args.bundle_dir / "payload.tar.enc"
    restoration.read_bundle(bundle, witness, version_probe(), running_container)
    taken = clock()
    raw = scratch / "payload.tar"
    cipher(args.openssl, args.key_file, bundle, raw, decrypt=True)
    restored_proof = restoration.unpack(raw, scratch)
    proof = restoration.proof_manifest(restored_proof)
    if proof != witness["facts"]["_proof"]:
        raise restoration.Held("N2: 必需关联文件缺失或指纹与见证不符")
    checked = clock()
    with imported_volume(scratch / "cluster.tar") as volume, Sandbox(
        "muse-a201-restored-" + secrets.token_hex(5), args.runtime, artifacts, volume
    ) as box:
        scope = witness["profile"]
        before = restoration.snapshot(box, scope)
        restoration.verify_snapshot(before, witness["facts"], proof)
        box.initialize_recovery_role()
        box.install_proof_directory(restored_proof)
        recovered = clock()
        choice = before["selection"]
        protection = dict(grantId=choice["grant_id"], versionId=choice["version_id"], adoptionId=choice["id"],
                          contentSha256=choice["content_sha"], archiveSha256=witness["archiveSha256"])
        box.host(scope, protection=protection, read_only=True)
        ready = clock()
        browser = browse(box, scope, artifacts, scratch, False, protected=True)
        completed = clock()
        token = box.api("/api/auth/login", data=dict(phoneNumber=scope["ownerPhone"]))["token"]
        chapter = f"/api/projects/{scope['project']}/chapters/{scope['chapter']}"
        export = f"/api/projects/{scope['project']}/export"
        assert native.http(chapter + "/protected-author-manuscript-v1/versions", token, {}, base=box.origin)[0] == 404
        assert native.http(chapter + "/protected-author-manuscript-v1/adoptions", token, {}, base=box.origin)[0] == 404
        assert native.http(chapter + "/generate-draft", token, {}, base=box.origin)[0] == 404
        assert native.http(export + "?chapterId=" + scope["chapter"] + "&previewVersion=stale",
                           token, base=box.origin)[0] == 409
        assert native.http(export + "?chapterId=" + scope["first"], token, base=box.origin)[0] in (404, 409)
        after = restoration.snapshot(box, scope)
        assert before == after and restoration.proof_manifest(restored_proof) == proof
        assert box.sql("""SELECT NOT has_table_privilege('muse_a201_reader','chapters','UPDATE')
           AND NOT has_table_privilege('muse_a201_reader','ms_author_collaboration_versions','INSERT')""") == "t"
        print(json.dumps(dict(takeSeconds=round(taken-start, 2), verifySeconds=round(checked-taken, 2),
            restoreSeconds=round(recovered-checked, 2), hostSeconds=round(ready-recovered, 2),
            loginSeconds=browser["loginSeconds"], readbackSeconds=browser["readbackSeconds"],
            exportSeconds=browser["exportSeconds"], totalSeconds=round(completed-start, 2))), flush=True)
        for code, path, info in (
            ("N2", scratch / "absent", witness),
            ("N6", bundle, dict(witness, fence=dict(witness["fence"], source=box.name))),
        ):
            try:
                restoration.read_bundle(path, info, version_probe(), running_container)
            except restoration.Held as held:
                assert held.reason.startswith(code + ":"), held.reason
                print(held.reason, flush=True)
            else:
                raise AssertionError(f"{code}: unexpected release")
        assert restoration.snapshot(box, scope) == after
    database_refusals(scratch / "cluster.tar", witness, proof)


def main():
    if not __debug__:
        raise SystemExit("A2-01 requires Python assertions to remain enabled")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True)
    parser.add_argument("--ef", type=Path)
    parser.add_argument("--baseline", action="store_true")
    parser.add_argument("--b01-baseline", action="store_true")
    parser.add_argument("--b01", action="store_true")
    parser.add_argument("--recover-only", action="store_true")
    parser.add_argument("--bundle-dir", type=Path)
    parser.add_argument("--witness", type=Path)
    parser.add_argument("--witness-sha256")
    parser.add_argument("--key-file", type=Path)
    parser.add_argument("--openssl", type=Path)
    args = parser.parse_args()
    if not args.recover_only and not args.ef:
        parser.error("--ef is required to create a new synthetic source database")
    if args.baseline and args.recover_only:
        parser.error("baseline and recover-only are separate runs")
    if not args.baseline and not args.b01_baseline and not args.b01:
        if not all((args.bundle_dir, args.witness, args.key_file, args.openssl)):
            parser.error("provide a bundle directory, independent witness, separate key file and OpenSSL")
        if args.bundle_dir.resolve() in args.key_file.resolve().parents:
            parser.error("store the fixture key outside the backup directory")
        if args.recover_only and (
            not args.witness_sha256 or restoration.sha_file(args.witness) != args.witness_sha256.lower()
        ):
            parser.error("verify the independently supplied witness SHA-256 before recovery")
    with tempfile.TemporaryDirectory(prefix="muse-a201-") as temp:
        root = Path(temp)
        shutil.copytree(ROOT / "muse-space/src/MuseSpace.Api/bin/Release/net10.0", root / "api",
                        ignore=shutil.ignore_patterns("appsettings*.json", "*.pdb"))
        shutil.copytree(ROOT / "muse-space-web/dist", root / "web")
        shutil.copyfile(ROOT / "scripts/verify-native-synthetic-retry.cjs", root / "browser.cjs")
        if args.recover_only:
            recover(args, root, root, json.loads(args.witness.read_text(encoding="utf-8")))
            return
        with tempfile.TemporaryDirectory(prefix="muse-a201-source-") as source_temp, Sandbox(
            "muse-a201-" + secrets.token_hex(5), args.runtime, root
        ) as box:
            source = Path(source_temp)
            box.initialize(args.ef)
            profile, proof = fixture.seed(box.sql, PROOF)
            box.install_proof(proof, source / "proof")
            prerequisite = restoration.snapshot(box, profile)
            prerequisite_files = restoration.proof_manifest(source / "proof")
            box.host(profile)
            if args.b01_baseline or args.b01:
                owner = box.api("/api/auth/login", data=dict(phoneNumber=profile["ownerPhone"]))["token"]
                path = f"/projects/{profile['project']}/chapters/{profile['chapter']}"
                text_a = "窗边的灯亮着。\n\n她停下来。\n\n走廊有人经过。她停下来。"
                text_b = "窗边的灯亮着。\n\n她停下来。\n\n走廊有人经过。她继续往前走。"
                a = box.api("/api" + path + "/protected-author-manuscript-v1/versions", owner,
                            dict(grantId=profile["grant"], requestId=native.uid(), parentId=None,
                                 origin="author", content=text_a))["version"]
                browser = source / "b01-browser.json"
                browser.write_text(fixture.compact(dict(api=box.origin, path=path, phone=profile["ownerPhone"],
                    reviewerPhone=profile["reviewerPhone"], firstText=text_a, versionId=a["id"],
                    editedText=text_b, webRoot=str(root / "web"), authorManuscript=True,
                    authorStage="b01" if args.b01 else "b01-baseline")), encoding="utf-8")
                print(call("node", str(root / "browser.cjs"), str(browser), timeout=75).decode(), end="", flush=True)
                after = restoration.snapshot(box, profile)
                assert prerequisite["watermark"] == after["watermark"]
                if args.b01:
                    assert len(after["versions"]) == 2 and len(after["reviews"]) == 2 and after["selection"] is None
                    first, second = after["versions"]
                    assert first["id"] == a["id"] and first["content"] == text_a and second["content"] == text_b
                    assert second["parent_id"] == first["id"]
                    current = box.api("/api" + path + "/protected-author-manuscript-v1", owner)
                    version, review = current["version"], current["review"]
                    reviewer = box.api("/api/auth/login", data=dict(phoneNumber=profile["reviewerPhone"]))["token"]
                    endpoint = "/api" + path + "/protected-author-manuscript-v1/independent-review"
                    box.sql(f"UPDATE ms_author_collaboration_members SET revoked_at=now() WHERE grant_id='{profile['grant']}'")
                    assert native.http(endpoint, reviewer, base=box.origin)[0] == 404
                    box.sql(f"UPDATE ms_author_collaboration_members SET revoked_at=NULL WHERE grant_id='{profile['grant']}'")
                    grant = dict(grantId=profile["grant"], versionId=version["id"], reviewId=review["id"],
                                 contentSha256=version["contentSha256"], expiresUtc=profile["expires"])
                    box.stop_host()
                    box.host(profile, grant)
                    browse(box, profile, root, source, False, selected_text=text_b, choose=True)
                    final = restoration.snapshot(box, profile)
                    assert final["selection"]["version_id"] == version["id"] and final["watermark"] == prerequisite["watermark"]
                    print(f"B-01 A/B SHA-256 {native.sha(text_a)} {native.sha(text_b)}; one B selection; unchanged tasks/queue", flush=True)
                    return
                assert len(after["versions"]) == 1 and len(after["reviews"]) == 1 and after["selection"] is None
                print(f"B-01 BASELINE {version_probe()}: PostgreSQL one version, one review, zero choices; unchanged task/queue snapshot", flush=True)
                return
            selected, _ = product_adoption(box, profile)
            print(f"A2-01 {version_probe()}: adopted B, separate review, body SHA-256 {selected['version']['contentSha256']}",
                  flush=True)
            browse(box, profile, root, source, args.baseline)
            after_authoring = restoration.snapshot(box, profile)
            assert prerequisite["watermark"] == after_authoring["watermark"]
            assert len(prerequisite["watermark"]["tasks"]) == 1 and prerequisite["watermark"]["queue"] == 0
            assert prerequisite["chapters"] == after_authoring["chapters"]
            assert restoration.proof_manifest(source / "proof") == prerequisite_files
            assert len(after_authoring["versions"]) == 2 and len(after_authoring["reviews"]) == 1
            assert after_authoring["selection"]["version_id"] == selected["version"]["id"]
            print("A2-01 protected snapshots: original chapter fields, tasks, traces and proof unchanged; "
                  "zero new generation, jobs, reservations or consumption; exactly one collaboration choice", flush=True)
            if args.baseline:
                return
            box.stop_host()
            witness = restoration.metadata(box, profile, source / "proof", version_probe())
            cluster = source / "cluster.tar"
            witness["backupCut"] = box.backup(cluster)
            assert restoration.snapshot(box, profile) == {
                key: value for key, value in witness["facts"].items() if key != "_proof"
            }
            raw = source / "source-package.tar"
            restoration.package(cluster, source / "proof", raw)
            args.bundle_dir.mkdir()
            bundle = args.bundle_dir / "payload.tar.enc"
            cipher(args.openssl, args.key_file, raw, bundle)
            witness["archiveSha256"] = restoration.sha_file(bundle)
        # The source containers are gone before manifest publication or recovery.
        with args.witness.open("x", encoding="utf-8") as log:
            json.dump(witness, log, ensure_ascii=False, indent=2)
        print(json.dumps(dict(build=witness["build"], archiveSha256=witness["archiveSha256"],
                              witnessSha256=restoration.sha_file(args.witness))), flush=True)
        destination = root / "recovery"
        destination.mkdir()
        recover(args, root, destination, witness)


if __name__ == "__main__":
    main()
