"""Protected chapter button + real MVC + separate PG databases. Only synthetic SSE, auth and page metadata."""
import json
import os
import tempfile
from pathlib import Path
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright, expect
from slow_http import FIXTURE, WEB, port, service
from smoke import go

# This marker only satisfies the browser's expiry check. The loopback MVC fixture recognizes
# only its own fixed test identity. Never forward any real browser credentials.
TOKEN = "fixture.eyJleHAiOjQxMDI0NDQ4MDB9.test"


def scenario(case, browser, web, api_port, d, manifest, m, env, sql):
    command = ["dotnet", str(FIXTURE), str(manifest), str(api_port), case]
    api = f"http://127.0.0.1:{api_port}"
    project = f"/api/projects/{m['projectId']}"
    chapter = f"{project}/chapters/{m['chapterId']}"
    endpoint = chapter + "/first-case-original-draft-v1"
    trace = chapter + "/generate-draft/runs/" + m["taskId"]
    outline = f"{project}/outlines/{m['outlineId']}"
    metadata = {
        project: dict(id=m["projectId"], userId=m["ownerId"], outlineType="原创主线", name="合成项目"),
        chapter: dict(id=m["chapterId"], storyProjectId=m["projectId"], storyOutlineId=m["outlineId"],
                      number=1, title="合成章节", status=0, keyCharacterIds=[], mustIncludePoints=[]),
        outline: dict(id=m["outlineId"], storyProjectId=m["projectId"], chainId=m["branchId"],
                      chainIndex=1, isDefault=True, mode="Original"),
        chapter + "/generate-draft": None,
        "/api/llm-provider": dict(provider="DeepSeek"),
    }
    posts, exact_reads = [], []
    saved = case in ("combined", "settled")
    settled = case not in ("no-done", "uncertain")
    expected = "saved" if saved else "held"

    def observe(response):
        url = urlsplit(response.url)
        if url.path == endpoint and url.query and response.status == 200:
            assert url.query == "taskId=" + m["taskId"]
            exact_reads.append(response)

    def route_request(route):
        req = route.request
        if not req.url.startswith(web + "/"):
            return route.abort()
        url = urlsplit(req.url)
        if req.method == "POST" and url.path.startswith("/api/"):
            posts.append(url.path)
        if url.path in (endpoint, trace):
            assert req.headers.get("authorization") == "Bearer " + TOKEN
            assert req.method in ("GET", "POST")
            assert url.path == endpoint or req.method == "GET"
            return route.continue_(headers={**req.headers, "authorization": "Bearer fixture-owner"})
        if url.path.startswith("/api/"):
            assert req.method == "GET"
            return route.fulfill(json={"success": True, "data": metadata.get(url.path, [])})
        if url.path.startswith("/hubs/"):
            return route.abort()
        return route.continue_()

    with service(command, env, d / "api.log", api + "/probe"):
        page = browser.new_page(service_workers="block")
        try:
            page.on("response", observe)
            page.route("**/*", route_request)
            page.add_init_script(f"""
                localStorage.setItem('musespace_token', '{TOKEN}');
                localStorage.setItem('musespace_user', JSON.stringify({{id:'{m["ownerId"]}',role:'User'}}));
            """)
            page.goto(web + chapter.removeprefix("/api"))
            page.locator("button.cl-btn").click()
            panel = page.locator("aside.original-draft-trial")
            start = panel.get_by_role("button", name="只生成首稿", exact=True)
            expect(start).to_be_enabled(timeout=20000)
            start.click()
            state = "原任务初稿已保存，尚未评审。" if saved else "原任务结果尚未确认。只重查原任务，不要再次提交。"
            expect(panel.get_by_role("status")).to_have_text(state, timeout=20000)
            if not saved:
                panel.get_by_role("button", name="重查原任务").click()
                expect(panel.get_by_role("status")).to_have_text(state)
            states = [r.json()["data"]["state"] for r in exact_reads]
            assert states == [expected] * (1 if saved else 2), states
            page.reload()
            expect(panel.get_by_role("status")).to_have_text(state, timeout=15000)
            expect(start).to_be_disabled()
            if saved:
                expect(panel.locator("pre")).to_have_text("Synthetic writer result.")
            else:
                expect(panel.locator("pre")).to_have_count(0)
            trace_row = sql("fixture_app", 'SELECT "Payload" FROM chapter_draft_traces')
            if saved:
                # A historical Completed flag alone must not silently promote an unverified draft.
                alter = ("- 'originalWriter'" if case == "combined" else
                         "|| jsonb_build_object('originalDraft', 'Different synthetic body')")
                sql("fixture_app", f'''UPDATE chapter_draft_traces SET "Payload" = ("Payload"::jsonb {alter})::text''')
                page.reload()
                expect(panel.get_by_role("status")).to_have_text("原任务结果尚未确认。只重查原任务，不要再次提交。")
                expect(start).to_be_disabled()
                expect(panel.locator("pre")).to_have_count(0)
            assert posts == [endpoint]
            assert page.request.get(api + "/events").json()["sends"] == 1
        finally:
            page.close()

    intent = "settled" if settled else "uncertain"
    assert sql("fixture_meter", "SELECT count(*) FROM first_case_meter.intent") == "1"
    assert sql("fixture_meter", "SELECT state FROM first_case_meter.intent") == intent
    assert sql("fixture_app", 'SELECT count(*) FROM background_tasks') == "1"
    assert sql("fixture_app", 'SELECT count(*) FROM background_tasks WHERE "HangfireJobId" IS NULL AND "CandidateText" IS NULL') == "1"
    assert sql("fixture_app", 'SELECT count(*) FROM chapters WHERE "DraftText" IS NOT NULL OR "FinalText" IS NOT NULL') == "0"
    if case != "uncertain":
        data = json.loads(trace_row)
        assert (data["writerInputTokens"], data["writerOutputTokens"]) == (12, 10)
        receipt = data["originalWriter"]
        assert receipt["settled"] == settled and receipt["done"] == settled
        assert receipt["finish"] == {"length": "length", "conflict": "inconsistent", "missing": "missing"}.get(case, "stop")
        assert (data.get("originalDraft") is not None) is saved
        if settled:
            assert sql("fixture_meter", "SELECT inp,outp,response_hash FROM first_case_meter.intent") == (
                "12|10|" + receipt["responseSha256"])
    print(f"PASS {case}: {expected} on exact GET + refresh, meter={intent}, 1 POST, 1 synthetic send, chapter unchanged")


if __name__ == "__main__":
    web_port = port()
    web = f"http://127.0.0.1:{web_port}"
    api_port = port()
    while api_port == web_port:
        api_port = port()
    os.chdir(WEB)
    vite = ["node", "--input-type=module", "-e", """
        import {createServer} from "vite"
        const server = await createServer({server:{
            host:"127.0.0.1", port:Number(process.argv[1]), strictPort:true, open:false,
            proxy:{"/api":{target:"http://127.0.0.1:"+process.argv[2],secure:true}},
        }})
        await server.listen()
    """, str(web_port), str(api_port)]
    env = {k: os.environ[k] for k in ("PATH", "HOME", "TMPDIR") if k in os.environ}
    env.update(VITE_FIRST_CASE_ORIGINAL_DRAFT="true", BROWSER="none")
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        with service(vite, env, Path(tmp) / "vite.log", web):
            browser = p.chromium.launch(executable_path=os.environ["MUSE_TEST_CHROMIUM"],
                                        args=["--disable-background-networking"])
            try:
                for case in ("combined", "settled", "length", "missing", "conflict", "no-done", "uncertain"):
                    with tempfile.TemporaryDirectory() as d:
                        go(d, lambda *args: scenario(case, browser, web, api_port, *args))
            finally:
                browser.close()
