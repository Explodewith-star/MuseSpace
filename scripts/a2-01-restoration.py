"""Verify and move a single A2-01 synthetic physical backup; no app writes."""
import hashlib
import json
from pathlib import Path, PurePosixPath
import tarfile
import time
from uuid import UUID
from contextlib import contextmanager

from dataclasses import dataclass


@dataclass(frozen=True)
class Held(Exception):
    reason: str


def sha_file(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def snapshot(box, scope):
    project, chapter, first, owner = (str(UUID(scope[k])) for k in ("project", "chapter", "first", "owner"))
    return json.loads(box.sql(f"""SELECT jsonb_build_object(
      'identity',jsonb_build_object('system',(SELECT system_identifier::text FROM pg_control_system()),
        'database',(SELECT oid::text FROM pg_database WHERE datname=current_database()),
        'migrations',(SELECT jsonb_agg("MigrationId" ORDER BY "MigrationId") FROM "__EFMigrationsHistory"),
        'project',(SELECT "Id" FROM story_projects WHERE "Id"='{project}' AND "UserId"='{owner}'),
        'chapter',(SELECT "Id" FROM chapters WHERE "Id"='{chapter}' AND "StoryProjectId"='{project}')),
      'selection',(SELECT to_jsonb(a) FROM ms_author_collaboration_adoptions a WHERE chapter_id='{chapter}'),
      'versions',(SELECT jsonb_agg(to_jsonb(v) ORDER BY revision) FROM ms_author_collaboration_versions v WHERE chapter_id='{chapter}'),
      'reviews',(SELECT jsonb_agg(to_jsonb(r) ORDER BY id) FROM ms_author_collaboration_reviews r WHERE chapter_id='{chapter}'),
      'grants',(SELECT jsonb_agg(to_jsonb(g) ORDER BY id) FROM ms_author_collaboration_grants g WHERE chapter_id='{chapter}'),
      'members',(SELECT jsonb_agg(to_jsonb(m) ORDER BY user_id) FROM ms_author_collaboration_members m
        WHERE grant_id=(SELECT grant_id FROM ms_author_collaboration_adoptions WHERE chapter_id='{chapter}')),
      'sources',(SELECT jsonb_agg(to_jsonb(s) ORDER BY id) FROM ms_continuation_sources s WHERE chapter_id='{chapter}'),
      'withdrawn',(SELECT jsonb_agg(to_jsonb(d) ORDER BY source_id) FROM ms_continuation_deactivations d
        WHERE source_id IN (SELECT id FROM ms_continuation_sources WHERE chapter_id='{chapter}')),
      'chapters',(SELECT jsonb_agg(jsonb_build_array(xmin::text,to_jsonb(c)) ORDER BY "Number")
        FROM chapters c WHERE "StoryProjectId"='{project}' AND "Id" IN ('{first}','{chapter}')),
      'watermark',jsonb_build_object('tasks',(SELECT jsonb_agg(to_jsonb(t) ORDER BY "Id") FROM background_tasks t),
        'traces',(SELECT jsonb_agg(to_jsonb(t) ORDER BY "TaskId") FROM chapter_draft_traces t),
        'queue',(SELECT count(*) FROM hangfire.job),
        'events',(SELECT count(*) FROM chapter_events),'facts',(SELECT count(*) FROM canon_facts),
        'threads',(SELECT count(*) FROM plot_threads)))""" ))


def proof_manifest(folder):
    return {path.name: sha_file(path) for path in sorted(folder.iterdir()) if path.is_file()}


def verify_identity(actual, expected):
    if not actual or None in actual.values() or actual != expected:
        raise Held("N1: 确切库、迁移、项目与作者身份未匹配")


def verify_snapshot(actual, expected, proof):
    verify_identity(actual.get("identity"), expected.get("identity"))
    choice, versions, reviews = (actual.get(k) for k in ("selection", "versions", "reviews"))
    if not choice or not versions or not reviews:
        raise Held("N3: 缺采用决定、版本或独审")
    version = next((v for v in versions if v["id"] == choice["version_id"]), None)
    review = next((r for r in reviews if r["id"] == choice["review_id"]), None)
    if not version or not review or version["parent_id"] is None or not any(
        v["id"] == version["parent_id"] and v["revision"] == version["revision"] - 1 for v in versions
    ):
        raise Held("N3: 采用版父链或审读断开")
    content_sha = hashlib.sha256(version["content"].encode()).hexdigest()
    if (not version["content"] or content_sha != choice["content_sha"] or content_sha != version["content_sha"] or
        review["version_id"] != version["id"] or review["content_sha"] != content_sha or
        review["basis_sha"] != version["basis_sha"] or version["basis_sha"] != choice["basis_sha"] or
        review["decision"] != "passed"):
        raise Held("N3: 采用正文与独审绑定不完整")
    water = actual.get("watermark")
    if (not water or not water.get("tasks") or water != expected.get("watermark") or
        water.get("queue") != 0 or any(task["Status"] in (0, 1) for task in water["tasks"])):
        raise Held("N4: 任务、队列或外发水位缺失、落后或未决")
    if actual != {key: value for key, value in expected.items() if key != "_proof"} or proof != expected.get("_proof"):
        raise Held("N5: 逐项选择、来源、审读或关联票据与独立见证不一致")


def metadata(box, profile, proof, revision):
    facts = snapshot(box, profile)
    facts["_proof"] = proof_manifest(proof)
    return dict(schema="muse-a201-synthetic-v1", build=revision, profile=profile, facts=facts, sourceVolume=box.data_volume,
                approvedMode="read-only", fence=dict(source=box.name, sourceWritesStopped=True),
                capturedUtc=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()))


def read_bundle(bundle, witness, revision, docker_status):
    if (witness.get("schema") != "muse-a201-synthetic-v1" or witness.get("build") != revision or
        not witness.get("sourceVolume") or not witness.get("backupCut", {}).get("walRanges")):
        raise Held("N1: 恢复版本或见证范围不符")
    if not bundle.is_file() or bundle.stat().st_size == 0 or not witness.get("facts", {}).get("_proof"):
        raise Held("N2: 缺独立 PostgreSQL 载荷或必要文件")
    if sha_file(bundle) != witness.get("archiveSha256"):
        raise Held("N2: 独立载荷完整性校验失败")
    fence = witness.get("fence", {})
    if (witness.get("approvedMode") != "read-only" or fence.get("sourceWritesStopped") is not True or
        not fence.get("source") or docker_status(fence["source"])):
        raise Held("N6: 旧写端未隔离或只读目标未获确认")


def unpack(archive, scratch):
    allowed = {"cluster.tar", "proof.tar"}
    with tarfile.open(archive, "r:") as package:
        members = package.getmembers()
        if len(members) != len(allowed) or {entry.name for entry in members} != allowed or any(
            not entry.isfile() or entry.size <= 0 for entry in members
        ):
            raise Held("N2: 数据库或关联文件载荷不完整")
        package.extractall(scratch, filter="data")
    with tarfile.open(scratch / "cluster.tar", "r:") as cluster:
        entries = cluster.getmembers()
        paths = {PurePosixPath(m.name) for m in entries}
        if not {PurePosixPath("PG_VERSION"), PurePosixPath("backup_manifest"), PurePosixPath("global/pg_control")} <= paths or any(
            not (m.isfile() or m.isdir()) or PurePosixPath(m.name).is_absolute() or ".." in PurePosixPath(m.name).parts
            for m in entries
        ):
            raise Held("N2: PostgreSQL 物理载荷结构无效")
    proof = scratch / "proof"
    proof.mkdir()
    with tarfile.open(scratch / "proof.tar", "r:") as attachment:
        members = attachment.getmembers()
        if not members or any(not m.isfile() or Path(m.name).name != m.name for m in members):
            raise Held("N2: 关联文件包格式错误")
        attachment.extractall(proof, filter="data")
    return proof


def package(cluster, proof, target):
    with tempfile_for_tar(target) as attachments:
        with tarfile.open(attachments, "w:") as out:
            for path in sorted(proof.iterdir()):
                out.add(path, arcname=path.name, recursive=False)
        with tarfile.open(target, "w:") as out:
            out.add(cluster, arcname="cluster.tar", recursive=False)
            out.add(attachments, arcname="proof.tar", recursive=False)


@contextmanager
def tempfile_for_tar(target):
    path = target.with_name("attachments.tar")
    if path.exists():
        raise FileExistsError(path)
    try:
        yield path
    finally:
        path.unlink(missing_ok=True)
