"""Read-only comparison of GitHub main, the image workflow and the live containers."""

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path
from urllib.request import Request, urlopen


REPOSITORY = "Explodewith-star/MuseSpace"
WORKFLOW = "docker-publish.yml"
SERVICES = ("api", "web")
LABEL = "org.opencontainers.image.revision"


def github(path):
    url = f"https://api.github.com/repos/{REPOSITORY}/{path}"
    req = Request(url, headers={"User-Agent": "MuseSpace-release-status"})
    with urlopen(req, timeout=12) as response:
        return json.load(response)


def main_sha():
    sha = github("git/ref/heads/main")["object"]["sha"]
    if not re.fullmatch("[0-9a-f]{40}", sha):
        raise ValueError("Invalid main revision")
    return sha


def command(*args):
    return subprocess.run(args, capture_output=True, check=True, timeout=30, text=True).stdout.strip()


def live_revision(service):
    fmt = '{{.State.Status}} {{index .Config.Labels "' + LABEL + '"}}'
    result = command("docker", "inspect", "--type", "container", "--format", fmt,
                     f"musespace-{service}")
    if not re.fullmatch("running [0-9a-f]{40}", result):
        raise ValueError("Container not running or missing revision")
    return result.split()[1]


def registry_revision(service, sha):
    image = f"docker://ghcr.io/{REPOSITORY.split('/')[0].lower()}/musespace-{service}:{sha}"
    config = command("skopeo", "inspect", "--config", "--authfile",
                     str(Path.home() / ".docker/config.json"), image)
    return json.loads(config)["config"]["Labels"][LABEL]


def inspect_release(check_registry=False):
    sha = main_sha()
    runs = github(f"actions/workflows/{WORKFLOW}/runs?branch=main&event=push&head_sha={sha}&per_page=1")
    live = {name: live_revision(name) for name in SERVICES}
    result = {"main": sha, "running": live, "status": "no_matching_success", "registry": "unchecked"}
    if not runs["workflow_runs"]:
        return result
    run = runs["workflow_runs"][0]
    result.update(run_id=run["id"], conclusion=run["conclusion"])
    if (run["event"], run["head_branch"], run["head_sha"], run["status"], run["conclusion"]) != (
            "push", "main", sha, "completed", "success"):
        return result
    if check_registry:
        for name in SERVICES:
            if registry_revision(name, sha) != sha:
                result.update(status="registry_mismatch", registry=name + "_mismatch")
                return result
        result["registry"] = "labels_match"
    if main_sha() != sha:
        result["status"] = "main_changed"
    elif len(set(live.values())) != 1:
        result["status"] = "mixed_revisions"
    else:
        result["status"] = "current" if live["api"] == sha else "different_revision"
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--registry", action="store_true", help="also check remote GHCR image labels")
    args = parser.parse_args()
    try:
        report = inspect_release(args.registry)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        # Avoid exposing Docker or registry diagnostics, which can contain credentials.
        print(json.dumps({"status": "unknown", "error": type(exc).__name__}), file=sys.stderr)
        sys.exit(2)
    print(json.dumps(report, sort_keys=True))
    sys.exit(0 if report["status"] == "current" else 1)
