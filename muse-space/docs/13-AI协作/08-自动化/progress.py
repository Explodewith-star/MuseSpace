"""Local MuseSpace recovery tool. Never changes the Git index, history or remote."""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile

from quota import read_limits

ROOT = Path(__file__).resolve().parents[4]
TASK = "muse-space/docs/13-AI协作/09-任务检查点/当前任务状态.json"
HANDOFF = "muse-space/docs/13-AI协作/07-会话交接/最新交接记录.md"
MAX_FILE, MAX_TOTAL = 512 * 1024, 6 * 1024 * 1024
SAFE_ROOTS = ("muse-space/src/", "muse-space/tests/", "muse-space-web/src/",
              "scripts/", "muse-space/docs/", ".github/workflows/")
PRIVATE = re.compile(r"(?i)(?:\.env|secret|credentials?|password|auth\.json|keyfile|"
                     r"appsettings|private|token\.json|\.local\b|\.pem|\.pfx|\.key\b)")
SENSITIVE_PATTERN = re.compile(rb"(?i)(-----BEGIN [A-Z ]*PRIVATE KEY|(?:gh[pousr]_|github_pat_|sk-)[\w-]{12,}"
                    rb"|(?:password|pwd|access[_-]?token|api[_-]?key|secret|authorization)"
                    rb"""["']?\s*[:=]\s*["']?[^\s,;]{4,}|https?://[^/\s]+:[^/\s]+@)""")


def git(*args, cwd=ROOT):
    return subprocess.check_output(["git", "--no-optional-locks", *args], cwd=cwd,
                                   stderr=subprocess.DEVNULL, timeout=25,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                                   env=dict(os.environ, GIT_TERMINAL_PROMPT="0", GCM_INTERACTIVE="never"))


def rev(ref, root=ROOT):
    try:
        return git("rev-parse", "--verify", ref + "^{commit}", cwd=root).decode().strip()
    except subprocess.CalledProcessError:
        return None


def storage(root=ROOT):
    p = Path(git("rev-parse", "--absolute-git-dir", cwd=root).decode().strip()) / "ms-progress"
    if p.resolve() != p.absolute():
        raise ValueError("unexpected storage")
    p.mkdir(mode=0o700, exist_ok=True)
    return p


def atomic(path, obj):
    tmp = path.with_name(uuid.uuid4().hex + ".tmp")
    try:
        tmp.write_text(json.dumps(obj, ensure_ascii=False, indent=2) + "\n", encoding="utf8")
        os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)


def read(path):
    try:
        obj = json.loads(path.read_text(encoding="utf-8-sig"))
        return obj if isinstance(obj, dict) else {}
    except (OSError, ValueError):
        return {}


def safe(name):
    parts = PurePosixPath(name).parts
    # Pre-migration snapshots keep their original export paths.
    if name in ("AI协作/09-任务检查点/当前任务状态.json", "AI协作/08-自动化/文档映射.json"):
        return True
    if name in (TASK, "muse-space/docs/13-AI协作/08-自动化/文档映射.json", "muse-space/docs/05-研发工作规范/研发与产品验收流程.md"):
        return True
    return (bool(parts) and PurePosixPath(name).as_posix() == name and
            not any(x in ("..", ".", ".git") or x.endswith((" ", ".")) for x in parts)
            and not any(c in name for c in "\\:\r\n\x00") and not PRIVATE.search(name)
            and name.endswith((".cs", ".csproj", ".vue", ".ts", ".js", ".cjs", ".py",
                               ".sh", ".css", ".yml", ".yaml", ".md", ".sql", ".ps1", ".tsx"))
            and (name == "AGENTS.md" or name.startswith(SAFE_ROOTS + ("AI协作/",))))


def digest(data):
    return hashlib.sha256(data).hexdigest()


def content(root, name, staged):
    path = root / name
    if path.resolve() != path.absolute() or not path.resolve().is_relative_to(root.resolve()):
        raise ValueError("link")
    if staged:
        if int(git("cat-file", "-s", ":" + name, cwd=root)) > MAX_FILE:
            raise ValueError("size")
        data = git("show", ":" + name, cwd=root)
    else:
        if not path.is_file() or path.stat().st_size > MAX_FILE:
            raise ValueError("size")
        with path.open("rb") as f:
            data = f.read(MAX_FILE + 1)
    if len(data) > MAX_FILE or b"\0" in data or SENSITIVE_PATTERN.search(data):
        raise ValueError("filtered")
    data.decode("utf8")
    return data


def workspace(root=ROOT):
    info = {"branch": git("branch", "--show-current", cwd=root).decode().strip() or "DETACHED",
            "head": rev("HEAD", root), "upstream": rev("@{u}", root),
            "record": rev_for_path(TASK, root), "handoff": rev_for_path(HANDOFF, root)}
    raw = git("status", "--porcelain=v1", "-z", "--no-renames", "-uall", cwd=root)
    info["files"] = [{"path": row[3:].decode("utf8"), "status": row[:2].decode()}
                     for row in raw.split(b"\0") if row]
    return info


def rev_for_path(name, root=ROOT):
    return git("log", "-1", "--format=%H", "--", name, cwd=root).decode().strip() or None


def snapshot(root=ROOT, force=False):
    base = storage(root)
    info = workspace(root)
    files = {}
    total = 0
    for row in info["files"]:
        name, status = row["path"], row["status"]
        if not safe(name) or status in ("DD", "AA") or "U" in status or "T" in status:
            row["skip"] = "excluded/conflict"
            continue
        for layer, flag in zip(("index", "work"), status):
            if flag in (" ", "D") or (layer == "index" and flag == "?"):
                continue
            try:
                data = content(root, name, layer == "index")
                if total + len(data) > MAX_TOTAL:
                    raise ValueError("size")
                row[layer] = digest(data)
                files[layer + "/" + name] = data
                total += len(data)
            except (OSError, ValueError, subprocess.SubprocessError):
                row[layer] = "skipped"
    after = workspace(root)
    if any(info[k] != after[k] for k in ("branch", "head", "upstream")) or [
            (x["status"], x["path"]) for x in info["files"]] != [
            (x["status"], x["path"]) for x in after["files"]]:
        raise ValueError("workspace changed during capture, retry")
    info["verification"] = read(base / "verification.json")
    key = digest(json.dumps(info, sort_keys=True).encode())
    previous = read(base / "latest.json")
    if not force and previous.get("key") == key and (base / previous.get("name", "")).is_file():
        return previous
    stamp = time.time_ns()
    archive = base / f"snapshot-{stamp}.zip"
    tmp = archive.with_suffix(".tmp")
    try:
        with zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED) as z:
            z.writestr("manifest.json", json.dumps(dict(info, time=stamp), ensure_ascii=False))
            for path, data in files.items():
                z.writestr(path, data)
        os.replace(tmp, archive)
    finally:
        tmp.unlink(missing_ok=True)
    summary = {"time": stamp, "name": archive.name, "head": info["head"], "key": key,
               "files": len(info["files"]), "copies": len(files),
               "skipped": sum("skip" in x or "skipped" in x.values() for x in info["files"])}
    atomic(base / "latest.json", summary)
    for old in sorted(base.glob("snapshot-*.zip"), reverse=True)[30:]:
        if re.fullmatch(r"snapshot-\d+\.zip", old.name):
            old.unlink(missing_ok=True)
    return summary


def export_copy(base, name):
    if not re.fullmatch(r"snapshot-\d+\.zip", name) or (base / name).is_symlink():
        raise ValueError("invalid snapshot")
    with zipfile.ZipFile(base / name) as z:
        if sum(x.file_size for x in z.infolist()) > MAX_TOTAL + 4 * 1024 * 1024:
            raise ValueError("oversized archive")
        meta = json.loads(z.read("manifest.json"))
        copies = {}
        for row in meta["files"]:
            for layer in ("index", "work"):
                if row.get(layer) in (None, "skipped"):
                    continue
                path = row["path"]
                if not safe(path):
                    raise ValueError("invalid path")
                entry = layer + "/" + path
                data = z.read(entry)
                if digest(data) != row[layer]:
                    raise ValueError("hash mismatch")
                copies[entry] = data
    target = Path(tempfile.mkdtemp(prefix="musespace-review-"))
    atomic(target / "manifest.json", meta)
    for entry, data in copies.items():
        out = target / entry
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(data)
    return str(target)


def limits(base, exe=None):
    result = read_limits(exe)
    atomic(base / "allowance.json", result)
    return result


def intervals(level):
    """Seconds between snapshots and between allowance checks, respectively."""
    snapshot_delay = {"normal": 120, "watch": 60}.get(level, 30)
    query_delay = 120 if level in ("warning", "low", "handover") else 300
    return snapshot_delay, query_delay


def monitor(base):
    # The OS releases this lock even after an abrupt termination.
    lock = (base / "monitor.lock").open("a+b")
    try:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        lock.close()
        return
    heartbeat = base / "monitor.json"
    next_query = 0
    level = "unknown"
    delay, _ = intervals(level)
    exe = shutil.which("codex")
    try:
        while not (base / "stop").exists():
            errors = []
            try:
                snapshot()
            except (OSError, ValueError, subprocess.SubprocessError) as error:
                errors.append(type(error).__name__)
            if time.monotonic() >= next_query:
                level = limits(base, exe)["level"]
                delay, query_delay = intervals(level)
                next_query = time.monotonic() + query_delay
            atomic(heartbeat, {"pid": os.getpid(), "at": int(time.time()), "interval": delay,
                               "level": level, "errors": errors, "running": True})
            for _ in range(delay):
                if (base / "stop").exists():
                    break
                time.sleep(1)
    finally:
        atomic(heartbeat, {"running": False, "at": int(time.time())})
        lock.close()


def start(base):
    (base / "stop").unlink(missing_ok=True)
    flags = ({"creationflags": subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP}
             if os.name == "nt" else {"start_new_session": True})
    p = subprocess.Popen([sys.executable, "-B", "-E", "-s", str(Path(__file__).resolve()), "watch"],
                         cwd=ROOT, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                         stderr=subprocess.DEVNULL, **flags)
    for _ in range(100):
        h = read(base / "monitor.json")
        if h.get("running") and time.time() - h["at"] < 170 and (h["pid"] == p.pid or p.poll() == 0):
            return h
        if p.poll() is not None:
            break
        time.sleep(.3)
    raise RuntimeError("monitor not confirmed; inspect status")


def report(base, remote=False):
    status = workspace()
    task = read(ROOT / TASK)
    status["task"] = {k: task.get(k) for k in ("id", "stage", "next")}
    status["local"] = read(base / "latest.json")
    status["allowance"] = read(base / "allowance.json")
    status["verification"] = read(base / "verification.json")
    now = time.time()
    allowance = status["allowance"]
    status["allowance_stale"] = (not 0 <= now - allowance.get("checked", 0) <= 360 or
                                 any(w["reset"] <= now for w in allowance.get("windows", {}).values()))
    status["comparison"] = "live" if remote else "cached"
    status["verification_matches"] = (status["verification"].get("head") == status["head"]
                                      and not status["verification"].get("dirty") and not status["files"])
    h = read(base / "monitor.json")
    h["fresh"] = bool(h.get("running") and 0 <= time.time() - h["at"] <= h["interval"] + 60)
    status["monitor"] = h
    if remote and status["branch"] != "DETACHED":
        try:
            refs = git("ls-remote", "--heads", "origin", "refs/heads/" + status["branch"])
            status["origin"] = refs.decode().split()[0] if refs else "absent"
        except (OSError, subprocess.SubprocessError):
            status["origin"] = "unknown"
    target = status.get("origin", status["upstream"])
    if target and re.fullmatch("[a-f0-9]{40}", target) and rev(target):
        status["ahead_behind"] = git("rev-list", "--left-right", "--count", "HEAD..." + target).decode().split()
    else:
        status["ahead_behind"] = "unknown"
    status["since_handoff"] = (git("rev-list", "--max-count=15", status["handoff"] + "..HEAD")
                               .decode().split() if status["handoff"] else "unknown")
    status["needs_review"] = bool(status["files"] or target != status["head"] or status["since_handoff"]
                                  or not h["fresh"] or h.get("errors") or status["allowance_stale"] or
                                  allowance.get("partial", True) or status["local"].get("head") != status["head"] or
                                  task.get("branch") != status["branch"] or not status["verification_matches"] or
                                  status["verification"].get("result") != "pass")
    return status


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("start", "stop", "watch", "save", "list", "quota"):
        commands.add_parser(name)
    commands.add_parser("status").add_argument("--remote", action="store_true")
    commands.add_parser("export").add_argument("name")
    verify = commands.add_parser("verified")
    verify.add_argument("result", choices=["pass", "fail", "partial"])
    verify.add_argument("scope", choices=["local", "ci", "product"])
    verify.add_argument("--run", type=int)
    args = parser.parse_args()
    base = storage()
    if args.command == "watch":
        return monitor(base)
    if args.command == "start":
        result = start(base)
    elif args.command == "stop":
        (base / "stop").touch()
        result = "stop requested"
    elif args.command == "save":
        result = snapshot(force=True)
    elif args.command == "list":
        result = sorted(x.name for x in base.glob("snapshot-*.zip"))
    elif args.command == "export":
        result = export_copy(base, args.name)
    elif args.command == "quota":
        result = limits(base)
    elif args.command == "verified":
        info = workspace()
        if args.scope == "ci" and not args.run:
            parser.error("CI requires --run")
        result = dict(head=info["head"], dirty=bool(info["files"]), at=int(time.time()),
                      result=args.result, scope=args.scope, run=args.run)
        atomic(base / "verification.json", result)
        snapshot()
    else:
        result = report(base, args.remote)
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
