"""Check the committed or staged tree, including renames and deletions."""
import argparse
from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import posixpath
import re
import sys
from urllib.parse import unquote

from progress import git, rev, TASK, HANDOFF

RULES = "muse-space/docs/13-AI协作/08-自动化/文档映射.json"
ENTRY = "muse-space/docs/13-AI协作/README.md"
REQUIRED = {"muse-space/docs/README.md", ENTRY, RULES, TASK, HANDOFF, "AGENTS.md", "muse-space/docs/05-研发工作规范/完整工作流程图.md",
            "muse-space/docs/13-AI协作/08-自动化/progress.py", "muse-space/docs/13-AI协作/08-自动化/quota.py",
            "muse-space/docs/13-AI协作/08-自动化/test_collaboration.py", "muse-space/docs/13-AI协作/08-自动化/check.py"}
EXCEPTION_KINDS = {"格式", "重命名", "内部重构", "测试", "性能"}
LINK = re.compile(r"\]\(([^)\n]+)\)")


def paths(data):
    return {s.decode("utf8") for s in data.split(b"\0") if s}


def matches(name, globs):
    return any(fnmatchcase(name, g) for g in globs)


def validate(tree, changed, get, old):
    errors = ["缺文件 " + p for p in sorted(REQUIRED - tree)]
    if errors:
        return errors
    policy = json.loads(get(RULES))
    state = json.loads(get(TASK))
    for field in ("id", "stage", "goal", "branch", "next", "verification", "updated", "base", "record"):
        if not isinstance(state.get(field), str) or not state[field].strip():
            errors.append("缺状态字段 " + field)
    if state.get("record") not in tree or not state.get("record", "").startswith("muse-space/docs/06-开发记录/"):
        errors.append("任务记录不存在")
    if state.get("id", "") not in get(HANDOFF):
        errors.append("交接与任务编号不一致")
    if not re.fullmatch("[0-9a-f]{40}", state.get("base", "")):
        errors.append("任务基线须为完整提交号")
    for p in sorted(tree):
        if not (p.startswith("muse-space/docs/") or p == "AGENTS.md") or not p.endswith(".md"):
            continue
        for href in LINK.findall(get(p)):
            path = unquote(href.split("#")[0])
            if not path or path.startswith(("https://", "http://")):
                continue
            dest = posixpath.normpath(posixpath.join(posixpath.dirname(p), path))
            if dest not in tree and not any(item.startswith(dest + "/") for item in tree):
                errors.append(f"{p} 中链接无效 {href}")

    docs = {p for p in changed & tree if p.endswith(".md") and get(p).strip() and get(p).strip() != old(p).strip()}
    scopes = {}
    for p in sorted(changed):
        found = False
        for module, files, allowed in policy["rules"]:
            if matches(p, files):
                scopes[module] = allowed
                found = True
        if not found and p != TASK and not p.endswith(".md"):
            scopes["其他"] = policy["fallback"]
    if (scopes or TASK in changed or any(p.lower().endswith(".md") for p in changed)) and HANDOFF not in docs:
        errors.append("变更缺少交接记录 " + HANDOFF)
    if scopes or TASK in changed:
        if TASK not in changed or state == json.loads(old(TASK) or "{}"):
            errors.append("变更缺少任务检查点 " + TASK)
        waived = state.get("exceptions", {})
        previous = json.loads(old(TASK) or "{}").get("exceptions", {})
        for module, allowed in scopes.items():
            if any(matches(p, allowed) for p in docs):
                continue
            item = waived.get(module, {})
            if (item.get("kind") in EXCEPTION_KINDS and len(item.get("reason", "").strip()) >= 8
                    and item != previous.get(module)):
                print(f"需人工复核豁免 {module} {item['kind']}")
            else:
                errors.append(f"缺少 {module} 文档或本次有依据的豁免，范围 {allowed}")
    return errors


def base_for_event():
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf8"))
    if "pull_request" in event:
        return git("merge-base", event["pull_request"]["base"]["sha"], "HEAD").decode().strip()
    before = event.get("before")
    if before and before != "0" * 40:
        return before
    return git("merge-base", "refs/remotes/origin/" + event["repository"]["default_branch"],
               "HEAD").decode().strip()


def check(base, staged=False):
    tree = paths(git("ls-files", "-z") if staged else git("ls-tree", "-rz", "--name-only", "HEAD"))
    if RULES not in tree:
        raise ValueError("missing policy")
    cache = {}

    def get(p):
        if p not in cache:
            cache[p] = git("show", ("" if staged else "HEAD") + ":" + p).decode("utf-8-sig")
        return cache[p]

    if not rev(base):
        raise ValueError("base missing; fetch required history")
    before = paths(git("ls-tree", "-rz", "--name-only", base))
    if RULES not in before:
        # First PR may include the already-reviewed work from before this policy.
        baseline = json.loads(get(RULES))["baseline"]
        if rev(baseline) and rev(base) != rev(baseline):
            if (git("merge-base", base, baseline).decode().strip() == rev(base)
                    and git("merge-base", baseline, "HEAD").decode().strip() == rev(baseline)):
                base = baseline
                before = paths(git("ls-tree", "-rz", "--name-only", base))
    diff = ["diff", "--name-only", "--no-renames", "-z"]
    changed = paths(git(*diff, "--cached", base) if staged else git(*diff, base, "HEAD"))

    def old(p):
        return git("show", base + ":" + p).decode("utf-8-sig") if p in before else ""

    errors = validate(tree, changed, get, old)
    state = json.loads(get(TASK))
    if not rev(state["base"]) or git("merge-base", state["base"], "HEAD").decode().strip() != state["base"]:
        errors.append("任务基线不属于当前历史")
    print(f"基线 {base}，检查 {len(changed)} 个变动路径")
    return errors


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--base")
    mode.add_argument("--ci", action="store_true")
    mode.add_argument("--staged", action="store_true")
    args = parser.parse_args()
    issues = check(base_for_event() if args.ci else (args.base or "HEAD"), args.staged)
    if issues:
        print("\n".join(issues), file=sys.stderr)
        sys.exit(1)
    print("文档路径、检查点及交接结构检查通过")
