"""B-ENV-01R checks for an isolated synthetic browser/API harness only.

The caller supplies a fresh Playwright page, a loopback HTTP adapter returning
(status, JSON), and a disposable instance with no network egress. Never log
the authorization token or the login response.
"""

from uuid import UUID, uuid4


PREPARE = "/api/projects/prepare-first-case-v1"
DENIED = {"code": "PREPARATION_SCOPE_DENIED"}


def login(page, origin, phone, owner):
    page.goto(origin + "/login")
    page.get_by_role("button", name="知道了", exact=True).click()
    page.get_by_placeholder("请输入手机号").fill(phone)
    with page.expect_response("**/api/auth/login") as login_response:
        page.get_by_role("button", name="登录", exact=True).click()
    assert login_response.value.status == 200
    identity = login_response.value.json()["data"]
    assert identity["role"] == "User" and identity["userId"] == owner
    page.get_by_text("我的创作项目", exact=True).wait_for()
    return identity["token"]


def create_from_home(page, name):
    page.get_by_role("button", name="新建首案项目（仅准备）", exact=True).click()
    page.locator("#new-first-case-name").fill(name)
    with page.expect_response("**" + PREPARE) as submitted:
        page.get_by_role("button", name="只创建空白首案项目", exact=True).click()
    response = submitted.value
    assert response.status == 200
    request = response.request.post_data_json
    receipt = response.json()["data"]
    assert request == {"requestId": receipt["requestId"], "name": name}
    assert receipt["outcome"] == "Created" and receipt["generationDispatched"] is False
    ids = {UUID(receipt[key]) for key in ("requestId", "projectId", "branchId", "outlineId")}
    assert len(ids) == 4 and all(item.int for item in ids)
    page.get_by_text("新的原创项目和首案大纲已创建。", exact=True).wait_for()
    return request, receipt


def verify_replay(call, token, request, receipt):
    status, result = call("POST", PREPARE, request, token)
    assert status == 200 and result["data"] == dict(receipt, outcome="Existing")
    assert call("POST", PREPARE, dict(request, name=request["name"] + "改名"), token)[0] == 409


def verify_boundary(call, token, receipt):
    """The marker distinguishes the preparation middleware from auth, MVC and missing chapters."""
    status, identity = call("GET", "/api/auth/me", None, token)
    assert status == 200 and identity["data"]["role"] == "User"
    project = "/api/projects/" + receipt["projectId"]
    chapter_id = str(uuid4())
    chapter = project + "/chapters/" + chapter_id
    native = chapter + "/first-case-native-draft-v1"
    submission = dict(runId=str(uuid4()), requestId=str(uuid4()), taskId=chapter_id,
                      approvedChapterVersion=1, approvalSha256="a" * 64)
    attempts = [
        ("GET", project + "/generation-stats", None),
        ("GET", "/api/admin/users", None),
        ("GET", "/hubs/task-progress", None),
        ("GET", "/api/projects?includeAll=true", None),
        ("POST", "/api/projects", {"name": "合成旁路", "outlineType": "原创主线"}),
        ("POST", project + "/chapters", dict(number=1, title="合成章", storyOutlineId=receipt["outlineId"])),
        ("POST", chapter + "/generate-draft", {"requestId": str(uuid4())}),
        ("POST", native, submission),
        ("POST", native + "/retry", dict(submission, taskId=str(uuid4()), requestId=str(uuid4()))),
        ("POST", chapter + "/adopt-draft", {"overrideExisting": False}),
        ("POST", "/api/admin/users", {"phoneNumber": "19000000309"}),
        ("POST", PREPARE + "/", {"requestId": str(uuid4()), "name": "合成非规范路径"}),
        ("DELETE", project, None),
    ]
    for method, route, body in attempts:
        assert call(method, route, body, token) == (403, DENIED), (method, route)


def verify_readback(page, call, token, owner, name, project_id):
    link = page.get_by_role("link", name=name, exact=True)
    link.wait_for()
    assert link.get_attribute("href") == "/projects/" + project_id + "/overview"
    status, listing = call("GET", "/api/projects", None, token)
    assert status == 200 and len(listing["data"]) == 1
    status, details = call("GET", "/api/projects/" + project_id, None, token)
    assert status == 200 and details["data"] == listing["data"][0]
    project = details["data"]
    assert (project["id"], project["userId"], project["name"]) == (project_id, owner, name)
