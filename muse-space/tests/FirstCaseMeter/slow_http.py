#!/usr/bin/env python3
"""Fresh PG TLS + real MVC + Chromium + local Nginx; fake SSE, no production or model network."""
import json
import os
import pathlib
import re
import socket
import subprocess
import tempfile
import time
from contextlib import contextmanager
from urllib.request import Request, urlopen

from playwright.sync_api import sync_playwright

from smoke import ROOT, go

P = pathlib.Path
HERE = P(__file__).resolve().parent
FIXTURE = HERE / "http/bin/Debug/net10.0/MuseSpace.UnitTests.dll"
WEB = ROOT.parent / "muse-space-web"

def port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]

@contextmanager
def service(command, env, file, url):
    with file.open("wb") as log:
        process = subprocess.Popen(command, env=env, stdout=log, stderr=log)
        try:
            for _ in range(150):
                if process.poll() is not None:
                    raise AssertionError(file.read_text()[-1500:])
                try:
                    with urlopen(url, timeout=.3) as r:
                        if r.status == 200:
                            break
                except OSError:
                    time.sleep(.06)
            else:
                raise AssertionError("Loopback service didn't start.")
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()

def proxy(d, upstream, listen, legacy):
    text = (WEB / "nginx.conf").read_text()
    ordinary = re.search(r"(?m)^    location /api/ \{.*?^    \}", text, re.S).group()
    protected = re.search(r"(?m)^    location ~\* \S*first-case-original-draft-v1\$ \{.*?^    \}",
                          text, re.S).group()
    assert "proxy_read_timeout 120s;" in ordinary
    assert "proxy_read_timeout 210s;" in protected and "proxy_next_upstream off;" in protected
    timeout = int(re.search(r"const submitTimeoutMs = (\d+_\d+)", (
        WEB / "src/api/first-case-original-draft.ts").read_text()).group(1))
    assert timeout == 225_000 and timeout > 210_000 > 195_000 > 180_000
    # Scale gateway and client wait times 1:60; real writer deadline remains unchanged.
    blocks = ordinary + ("" if legacy else protected)
    blocks = blocks.replace("musespace-api:8080", f"127.0.0.1:{upstream}")
    blocks = blocks.replace("proxy_read_timeout 120s", "proxy_read_timeout 2000ms")
    blocks = blocks.replace("proxy_read_timeout 210s", "proxy_read_timeout 3500ms")
    conf = d / "nginx.conf"
    conf.write_text(f"""
pid {d}/nginx.pid;
error_log {d}/proxy.error warn;
master_process off;
events {{ worker_connections 32; }}
http {{
    access_log {d}/proxy.access;
    client_body_temp_path {d}/body;
    proxy_temp_path {d}/proxy;
    fastcgi_temp_path {d}/fastcgi;
    uwsgi_temp_path {d}/uwsgi;
    scgi_temp_path {d}/scgi;
    server {{
        listen 127.0.0.1:{listen};
        {blocks}
        location / {{ proxy_pass http://127.0.0.1:{upstream}; }}
    }}
}}
""")
    return conf, timeout//60

JS = """async ({ bindings, timeout, caseName }) => {
    const api = `/api/projects/${bindings.projectId}/chapters/${bindings.chapterId}/first-case-original-draft-v1`;
    const headers = { Authorization: 'Bearer fixture-owner', 'Content-Type': 'application/json' };
    const original = api + '?taskId=' + bindings.taskId;
    const get = async () => (await json(await fetch(original, {headers, cache:'no-store'}))).data;
    const events = async () => (await fetch('/events', {cache:'no-store'})).json();
    const sleep = ms => new Promise(resolve => setTimeout(resolve,ms));
    async function json(r) {
        if (!r.ok) throw Error('read failed with HTTP ' + r.status);
        return r.json();
    }
    if ((await json(await fetch(api, {headers, cache:'no-store'}))).data?.state !== 'ready')
        throw Error('not ready before first submission');
    const manual = new AbortController();
    const body = JSON.stringify({taskId: bindings.taskId, requestId: bindings.requestId, chapterVersion: bindings.chapterVersion});
    const submit = (signal) => fetch(api, {method:'POST', mode:'same-origin', credentials:'same-origin',
        cache:'no-store', redirect:'error', headers, body, signal});
    const send = submit(caseName === 'disconnect' ? manual.signal : AbortSignal.timeout(timeout))
        .then(async r => [r.status, r.ok ? (await r.json()).data?.state : null], e => [0, e.name]);
    if (caseName === 'disconnect') {
        for (let i=0; (await events()).sends===0 && i<150; ++i) await sleep(20);
        if ((await events()).sends!==1 || (await get()).state!=='waiting') throw Error('not durably admitted');
        manual.abort();
    }
    const post = await send;
    for (let i=0; i<160; ++i) {
        const current = await get();
        if (current?.taskId !== bindings.taskId || current?.requestId !== bindings.requestId)
            throw Error('unexpected original task');
        if (current.state !== 'waiting') {
            const raw = (await (await fetch('/fixture-trace', {headers,cache:'no-store'})).json()).raw;
            return { post, status:current.state, raw, events:await events() };
        }
        await sleep(40);
    }
    throw Error('bounded lookup found no terminal outcome');
}"""

def scenario(case, browser, d, manifest, m, env, sql):
    app_port, proxy_port = port(), port()
    if proxy_port == app_port:
        proxy_port = port()
    reply = "uncertain" if case == "uncertain" else "settled"
    app = ["dotnet", str(FIXTURE), str(manifest), str(app_port), reply]
    base = f"http://127.0.0.1:{proxy_port}"
    conf, timeout = proxy(d, app_port, proxy_port, legacy=case=="legacy")
    nginx = [os.environ["MUSE_TEST_NGINX"], "-p", str(d), "-c", str(conf), "-g", "daemon off;"]
    with service(app, env, d/"api.log", f"http://127.0.0.1:{app_port}/probe"):
        # Warm MVC/EF and authenticated route metadata outside the scaled timing measurement.
        warm = (f"http://127.0.0.1:{app_port}/api/projects/{m['projectId']}/chapters/"
                f"{m['chapterId']}/first-case-original-draft-v1")
        with urlopen(Request(warm, headers={"Authorization":"Bearer fixture-owner"}), timeout=20) as r:
            assert json.load(r)["data"]["state"] == "ready"
        with service(nginx, env, d/"nginx.log", base+"/probe"):
            page = browser.new_page()
            try:
                page.goto(base+"/probe")
                r = page.evaluate(JS, {"bindings":m, "timeout":timeout, "caseName":case})
            finally:
                page.close()
    assert r["events"]["sends"] == 1, r
    if case == "legacy":
        assert r["post"] == [504, None], r
        assert r["events"]["aborts"] == 1, r
    elif case == "disconnect":
        assert r["post"] == [0, "AbortError"], r
        assert r["events"]["aborts"] == 1, r
    else:
        assert r["post"] == [200, "held" if case=="uncertain" else "saved"], r
        assert r["events"]["aborts"] == 0, r
    expected = "uncertain" if case=="uncertain" else "settled"
    hash_expected = "NULL" if case=="uncertain" else "NOT NULL"
    assert sql("fixture_meter",
               f"SELECT count(*) FROM first_case_meter.intent WHERE state='{expected}' AND response_hash IS {hash_expected}")=="1"
    assert sql("fixture_meter", "SELECT count(*) FROM first_case_meter.intent")=="1"
    assert sql("fixture_app", 'SELECT count(*) FROM background_tasks WHERE "HangfireJobId" IS NULL')=="1"
    assert sql("fixture_app", 'SELECT count(*) FROM chapters WHERE "DraftText" IS NOT NULL OR "FinalText" IS NOT NULL')=="0"
    assert r["status"]==("held" if case=="uncertain" else "saved"), r
    assert r["raw"]==(None if case=="uncertain" else "Synthetic writer result."), r
    print(f"PASS {case}: POST={r['post']}; exact GET={r['status']}; committed intent={expected}; sends=1; no chapter overwrite")

if __name__ == "__main__":
    with sync_playwright() as p:
        browser = p.chromium.launch(executable_path=os.environ["MUSE_TEST_CHROMIUM"],
                                    args=["--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking"])
        try:
            for case in ("legacy", "slow", "disconnect", "uncertain"):
                with tempfile.TemporaryDirectory(prefix="muse-slow-fixture-") as d:
                    go(d, lambda *a: scenario(case, browser, *a))
        finally:
            browser.close()
