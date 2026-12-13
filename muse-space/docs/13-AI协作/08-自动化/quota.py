"""Read only Codex's two allowance windows. No prompts, tokens or account IDs saved."""
import json
import math
import shutil
import subprocess
import threading
import time
from pathlib import Path


def evaluate(windows, now=None):
    now = time.time() if now is None else now
    remaining = {}
    for duration in (300, 10080):
        samples = []
        for item in windows:
            if not isinstance(item, dict) or item.get("windowDurationMins") != duration:
                continue
            used, reset = item.get("usedPercent"), item.get("resetsAt")
            if type(used) not in (int, float) or not math.isfinite(used) or not 0 <= used <= 100:
                continue
            if type(reset) is not int or reset <= now:
                continue
            samples.append((100 - used, reset))
        if samples:
            pct, reset = min(samples)
            remaining[str(duration)] = {"left": pct, "reset": reset}
    low = min((r["left"] for r in remaining.values()), default=100)
    level = ("emergency" if low <= 5 else "handover" if low <= 15 else "warning" if low <= 30
             else "unknown" if len(remaining) != 2 else "watch" if low <= 50 else "normal")
    return {"checked": int(now), "windows": remaining, "level": level,
            "partial": len(remaining) != 2}


def read_limits(executable=None):
    exe = executable or shutil.which("codex")
    if not exe or not Path(exe).is_absolute():
        return evaluate([])
    try:
        with subprocess.Popen([exe, "app-server", "--listen", "stdio://"],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL, cwd=Path.home(),
                              creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)) as proc:
            timer = threading.Timer(18, proc.kill)
            timer.start()

            def send(**payload):
                proc.stdin.write(json.dumps(payload).encode() + b"\n")
                proc.stdin.flush()

            try:
                send(method="initialize", id=1, params={"clientInfo": {
                    "name": "musespace-checkpoint", "version": "1.0"}})
                for line in proc.stdout:
                    msg = json.loads(line)
                    if "error" in msg:
                        break
                    if msg.get("id") == 1 and "result" in msg:
                        send(method="initialized")
                        send(method="account/rateLimits/read", id=2)
                    elif msg.get("id") == 2:
                        data = msg["result"]
                        buckets = data.get("rateLimitsByLimitId") or {}
                        bucket = buckets.get("codex") if buckets else data.get("rateLimits")
                        if not bucket or bucket.get("limitId") not in (None, "codex"):
                            break
                        return evaluate([bucket.get("primary"), bucket.get("secondary")])
            finally:
                timer.cancel()
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=2)
                    except subprocess.TimeoutExpired:
                        proc.kill()
    except (OSError, ValueError, KeyError, TypeError, AttributeError, subprocess.SubprocessError):
        pass
    return evaluate([])
