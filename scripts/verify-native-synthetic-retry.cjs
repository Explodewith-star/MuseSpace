const assert = require('node:assert/strict')
const { createHash, randomUUID } = require('node:crypto')
const fs = require('node:fs')
const http = require('node:http')
const path = require('node:path')
const { chromium } = require('playwright-core')

const fixture = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'))
const root = path.resolve(fixture.webRoot || path.resolve(__dirname, '../muse-space-web/dist'))
const api = new URL(fixture.api)
assert.equal(api.hostname, '127.0.0.1')
const proxy = http.createServer((req, res) => {
  const pathname = new URL(req.url, 'http://127.0.0.1').pathname
  if (pathname.startsWith('/api/')) {
    const upstream = http.request(new URL(req.url, api), { method: req.method, headers: req.headers }, response => {
      res.writeHead(response.statusCode, response.headers)
      response.pipe(res)
    })
    upstream.setTimeout(10000, () => upstream.destroy())
    upstream.on('error', () => res.writeHead(502).end())
    req.pipe(upstream)
    return
  }
  if (pathname.startsWith('/hubs/')) return res.writeHead(404).end()
  const file = path.resolve(root, '.' + pathname)
  const target = file.startsWith(root + path.sep) && fs.existsSync(file) && fs.statSync(file).isFile()
    ? file : path.join(root, 'index.html')
  const mime = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' }
  res.setHeader('content-type', mime[path.extname(target)] || 'application/octet-stream')
  fs.createReadStream(target).pipe(res)
})

async function verify() {
  await new Promise(resolve => proxy.listen(0, '127.0.0.1', resolve))
  const origin = 'http://127.0.0.1:' + proxy.address().port
  const browser = await chromium.launch({ executablePath: process.env.CHROME_BIN || '/usr/bin/google-chrome',
    args: ['--disable-background-networking', '--disable-dev-shm-usage'] })
  try {
    if (fixture.authorManuscript) {
      if (fixture.authorStage === 'review') await verifyAuthorReview(browser, origin)
      else if (fixture.authorStage === 'adopt') await verifyAuthorAdoption(browser, origin)
      else if (fixture.authorStage === 'mixed') await verifyMixedPreflight(browser, origin)
      else if (fixture.authorStage === 'formal') await verifyFormalSave(browser, origin)
      else if (fixture.authorStage === 'a2-export') await verifyA2Export(browser, origin)
      else if (fixture.authorStage === 'b01-baseline') await verifyB01Baseline(browser, origin)
      else if (fixture.authorStage === 'b01') await verifyB01(browser, origin)
      else await verifyAuthor(browser, origin)
      return
    }
    const ctx = await browser.newContext()
    await ctx.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort())
    await ctx.addInitScript(({ user, token }) => {
      localStorage.setItem('musespace_token', token)
      localStorage.setItem('musespace_user', JSON.stringify(user))
    }, fixture)
    const page = await ctx.newPage()
    page.setDefaultTimeout(20000)
    const writes = []
    const lookups = []
    ctx.on('request', req => {
      if (req.method() === 'POST' && new URL(req.url()).pathname.startsWith('/api/')) writes.push(req.url())
      else if (req.url().includes('/first-case-native-draft-v1/retry?')) lookups.push(req.url())
    })
    await page.goto(origin + fixture.path)
    const guide = page.getByRole('button', { name: '知道了', exact: true })
    if (await guide.isVisible()) await guide.click()
    const panel = page.getByRole('region', { name: '首案合成新尝试' })
    await panel.getByText('本次合成尝试已独立批准。').waitFor()
    const submit = panel.getByRole('button', { name: '提交合成新尝试' })
    await submit.dblclick()
    const second = await ctx.newPage()
    await second.goto(origin + fixture.path)
    await panel.getByText('合成草稿已保存，刷新本章可读回正文。').waitFor({ timeout: 35000 })
    await page.reload()
    await panel.getByText('合成草稿已保存，刷新本章可读回正文。').waitFor()
    const response = await page.request.get(origin + '/api' + fixture.path,
      { headers: { Authorization: 'Bearer ' + fixture.token } })
    assert.equal(response.status(), 200)
    const chapter = (await response.json()).data
    if (fixture.expectedDraft) {
      assert.equal(chapter.draftText, fixture.expectedDraft)
      const expectedLookup = origin + '/api' + fixture.path + '/first-case-native-draft-v1/retry?requestId=' + fixture.requestId
      assert.ok(lookups.includes(expectedLookup))
      const exact = await page.request.get(expectedLookup, { headers: { Authorization: 'Bearer ' + fixture.token } })
      const status = (await exact.json()).data
      assert.equal(status.requestId, fixture.requestId)
      assert.equal(status.state, 'draftSaved')
      assert.equal(status.taskId, chapter.lastDraftTaskId)
    } else {
      assert.match(chapter.draftText, /玛拉停在窗边/)
    }
    assert.deepEqual(writes, [origin + '/api' + fixture.path + '/first-case-native-draft-v1/retry'])
    assert.ok(lookups.length && new Set(lookups).size === 1)
    console.log('browser: two tabs, one POST, exact request refresh and synthetic draft reread')
  } finally {
    proxy.close()
    proxy.closeAllConnections()
    await browser.close()
  }
}

const authorApi = '/api' + fixture.path + '/protected-author-manuscript-v1'

async function signIn(browser, origin, phone) {
  const context = await browser.newContext()
  await context.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort())
  const page = await context.newPage()
  page.setDefaultTimeout(20000)
  page.setDefaultNavigationTimeout(20000)
  await page.goto(origin + '/login')
  await page.getByRole('button', { name: '知道了', exact: true }).click()
  await page.getByLabel('手机号', { exact: true }).fill(phone)
  const [login] = await Promise.all([
    page.waitForResponse(response => new URL(response.url()).pathname === '/api/auth/login'),
    page.getByRole('button', { name: '登录', exact: true }).click(),
  ])
  assert.equal(login.status(), 200, 'ordinary login')
  await page.waitForURL(origin + '/projects')
  return { context, page }
}

async function readPanel(page, origin, path, apiPath) {
  const [response] = await Promise.all([
    page.waitForResponse(result => new URL(result.url()).pathname === apiPath),
    page.goto(origin + path),
  ])
  assert.equal(response.status(), 200, 'authorized collaboration panel lookup')
}

async function authorPage(browser, origin) {
  const { context, page } = await signIn(browser, origin, fixture.phone)
  await readPanel(page, origin, fixture.path, authorApi)
  return { context, page, panel: page.getByRole('region', { name: '作者协作稿' }) }
}

async function verifyB01Baseline(browser, origin) {
  const author = await authorPage(browser, origin)
  assert.equal(await author.panel.getByLabel('协作稿正文').inputValue(), fixture.firstText)
  assert.equal(await author.panel.getByRole('button', { name: '核对局部修订' }).count(), 0)
  await author.context.close()
  const { page, context } = await signIn(browser, origin, fixture.reviewerPhone)
  const path = '/collaboration-review' + fixture.path.replace('/projects', '').replace('/chapters', '')
  const endpoint = authorApi + '/independent-review'
  await readPanel(page, origin, path, endpoint)
  const notes = ['人物', '因果', '前情', '悬念', '语言', '阅读意愿', '修订依据']
  const fill = async () => {
    for (const label of notes) await page.getByLabel(label, { exact: true }).fill('合成审读：走廊有人经过。她停下来。')
  }
  const attempts = []
  let sent = false
  await page.route(origin + endpoint, async route => {
    if (route.request().method() !== 'POST') return route.continue()
    attempts.push(route.request().postDataJSON())
    if (sent) assert.equal((await route.fetch()).status(), 200)
    await route.abort('connectionreset')
  })
  await fill()
  await page.getByRole('button', { name: '提交独立审读' }).click()
  await page.getByText('提交尚未确认，可重试同一次审读。', { exact: true }).waitFor()
  await page.reload()
  await page.getByRole('button', { name: '提交独立审读' }).waitFor()
  assert.equal(await page.getByLabel('修订依据', { exact: true }).inputValue(), '')
  await fill()
  sent = true
  await page.getByRole('button', { name: '提交独立审读' }).click()
  await page.getByText('提交尚未确认，可重试同一次审读。', { exact: true }).waitFor()
  assert.notEqual(attempts[0].requestId, attempts[1].requestId)
  assert.ok(attempts.every(x => x.versionId === fixture.versionId))
  const reads = []
  page.on('request', req => {
    if (new URL(req.url()).pathname.startsWith(endpoint)) reads.push(req.url())
  })
  await page.reload()
  await page.getByText('独立审读建议修订', { exact: true }).waitFor()
  assert.equal(attempts.length, 2)
  assert.ok(reads.length > 0 && reads.every(url => new URL(url).pathname === endpoint))
  console.log('B-01 BASELINE: no targeted diff; preparation interrupted before send loses request identity; committed review reloads as latest without original-request lookup')
  await context.close()
}

async function verifyB01(browser, origin) {
  const reviewer = await signIn(browser, origin, fixture.reviewerPhone)
  const page = reviewer.page
  const reviewPath = '/collaboration-review' + fixture.path.replace('/projects', '').replace('/chapters', '')
  const endpoint = authorApi + '/independent-review'
  const posted = []
  await page.route(origin + endpoint, async route => {
    if (route.request().method() !== 'POST') return route.continue()
    posted.push(route.request().postDataJSON())
    if (posted.length === 1) {
      assert.equal((await route.fetch()).status(), 200)
      return route.abort('connectionreset')
    }
    return route.continue()
  })
  const lookup = request => page.waitForResponse(response =>
    new URL(response.url()).pathname === endpoint + '/requests/' + request.requestId)
  const stored = () => page.evaluate(() => JSON.parse(
    Object.entries(sessionStorage).find(([key]) => key.startsWith('author-review/'))[1]))
  async function fillReview() {
    for (const label of ['人物', '因果', '前情', '悬念', '语言', '阅读意愿', '修订依据'])
      await page.getByLabel(label, { exact: true }).fill('核对当前准确版本。')
    await page.getByLabel('审读结论', { exact: true }).selectOption('passed')
  }
  await readPanel(page, origin, reviewPath, endpoint)
  await fillReview()
  await page.getByRole('button', { name: '保留审读编号' }).click()
  const prepared = await stored()
  assert.deepEqual(Object.keys(prepared).sort(), ['basisSha256', 'contentSha256', 'grantId', 'requestId', 'stage', 'versionId'])
  assert.equal(prepared.stage, 'prepared')
  const preparedRead = lookup(prepared)
  await page.reload()
  assert.equal((await preparedRead).status(), 200)
  await page.getByText('已找回原审读编号，可在同一版本重新填写意见。').waitFor()
  assert.deepEqual(await stored(), prepared)
  assert.equal(await page.getByLabel('修订依据', { exact: true }).inputValue(), '')
  await fillReview()
  await page.getByRole('button', { name: '提交独立审读', exact: true }).click()
  await page.getByText('提交尚未确认，请按原编号查询。').waitFor()
  const committedRead = lookup(prepared)
  await page.reload()
  assert.equal((await committedRead).status(), 200)
  await page.getByText('已按原请求找回独立审读。').waitFor()
  assert.equal(posted.length, 1)
  assert.equal(posted[0].requestId, prepared.requestId)
  assert.equal(posted[0].versionId, prepared.versionId)
  assert.equal(posted[0].basisSha256, prepared.basisSha256)

  const { context, page: author, panel } = await authorPage(browser, origin)
  await panel.getByText('独立审读通过', { exact: true }).waitFor()
  await panel.getByText('核对局部修订', { exact: true }).click()
  await panel.getByLabel('目标原句').fill('她停下来。')
  await panel.getByLabel('替换为').fill('她继续往前走。')
  const save = panel.getByRole('button', { name: '确认并保存局修' })
  assert.equal(await save.isDisabled(), true, 'ambiguous')
  await panel.getByLabel('左侧原文').fill('不存在的上下文')
  assert.equal(await save.isDisabled(), true, 'no match')
  await panel.getByLabel('左侧原文').fill('走廊有人经过。')
  await panel.getByText('从第 5 行开始，按正文换行从 1 计数，空行计入。').waitFor()
  const ownerToken = await author.evaluate(() => localStorage.getItem('musespace_token'))
  const state = await (await author.request.get(origin + authorApi, { headers: { Authorization: 'Bearer ' + ownerToken } })).json()
  const active = state.data
  const candidate = {
    grantId: active.grantId, parentId: active.version.id, origin: 'author', content: fixture.editedText,
    revision: { reviewId: active.review.id, contentSha256: active.version.contentSha256,
      basisSha256: active.version.basisSha256, before: '走廊有人经过。', original: '她停下来。',
      after: '', replacement: '她继续往前走。' },
  }
  for (const revision of [{ ...candidate.revision, before: '' },
    { ...candidate.revision, before: '不存在的上下文' }, { ...candidate.revision, basisSha256: '0'.repeat(64) }]) {
    const refused = await author.request.post(origin + authorApi + '/versions', {
      headers: { Authorization: 'Bearer ' + ownerToken }, data: { ...candidate, revision, requestId: randomUUID() },
    })
    assert.equal(refused.status(), 409)
  }
  await author.route(origin + authorApi + '/versions', async route => {
    if (route.request().method() !== 'POST') return route.continue()
    const [one, twice] = await Promise.all([route.fetch(), route.fetch()])
    assert.equal(one.status(), 200)
    assert.deepEqual(await one.json(), await twice.json())
    await route.fulfill({ response: one })
  })
  const submitted = author.waitForRequest(req => req.method() === 'POST' && new URL(req.url()).pathname === authorApi + '/versions')
  await save.click()
  const body = (await submitted).postDataJSON()
  await panel.getByText('第 2 版', { exact: true }).waitFor()
  assert.equal(await panel.getByLabel('协作稿正文').inputValue(), fixture.editedText)
  assert.equal(await panel.getByRole('button', { name: '采用此版本' }).count(), 0)
  const competing = await author.request.post(origin + authorApi + '/versions', {
    headers: { Authorization: 'Bearer ' + ownerToken }, data: { ...body, requestId: randomUUID() },
  })
  assert.equal(competing.status(), 409)
  await context.close()

  await readPanel(page, origin, reviewPath, endpoint)
  await fillReview()
  await page.getByRole('button', { name: '提交独立审读', exact: true }).click()
  await page.getByText('审读已提交', { exact: true }).waitFor()
  assert.equal(posted.length, 2)
  assert.notEqual(posted[0].versionId, posted[1].versionId)
  assert.notEqual(posted[0].requestId, posted[1].requestId)
  console.log(JSON.stringify({ phase: 'B-01', postCount: posted.length, reviewA: posted[0].requestId, reviewB: posted[1].requestId,
    versionA: posted[0].versionId, versionB: posted[1].versionId, saveRevision: body.requestId }))
  await reviewer.context.close()
}

async function verifyA2Export(browser, origin) {
  if (fixture.choose) {
    const author = await authorPage(browser, origin)
    await author.panel.getByRole('button', { name: '采用此版本', exact: true }).click()
    await author.page.getByRole('button', { name: '确认采用', exact: true }).click()
    await author.panel.getByText('已采用第 2 版', { exact: true }).waitFor()
    await author.context.close()
  }
  const started = performance.now()
  const { context, page } = await signIn(browser, origin, fixture.phone)
  const loggedIn = performance.now()
  try {
    await readPanel(page, origin, fixture.path, authorApi)
    const panel = page.getByRole('region', { name: '作者协作稿' })
    await panel.getByText('已采用第 2 版', { exact: true }).waitFor()
    await panel.locator('dt').filter({ hasText: /^修订依据$/ })
      .locator('xpath=following-sibling::dd[1]').filter({ hasText: /^核对当前准确版本。$/ }).waitFor()
    assert.equal(await panel.getByLabel('协作稿正文').inputValue(), fixture.selectedText)
    const readBack = performance.now()
    await page.getByRole('button', { name: '导出本章', exact: true }).click()
    if (fixture.baseline) {
      await page.getByText('本次将导出 0 / 1 章。', { exact: true }).waitFor()
      assert.equal(await page.getByRole('button', { name: '下载', exact: true }).isDisabled(), true)
      console.log('A2-01 BASELINE: selected B and its review visible; final-only preview 0/1; download disabled')
      return
    }
    await panel.getByText(fixture.protected ? '独立副本已验证' : '已保存，保护待确认', { exact: true }).waitFor()
    await page.getByText('本次将导出 1 / 1 章。', { exact: true }).waitFor()
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      page.getByRole('button', { name: '下载', exact: true }).click(),
    ])
    const bytes = fs.readFileSync(await download.path())
    const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes)
    const heading = '## 第 2 章 合成目标章\n\n'
    const start = text.indexOf(heading)
    assert.ok(start > 0 && text.endsWith('\n\n---\n\n'), 'known Markdown envelope')
    const body = text.slice(start + heading.length, -'\n\n---\n\n'.length)
    assert.equal(body, fixture.selectedText, 'exact body including interior spacing and punctuation')
    assert.equal(text.split(fixture.selectedText).length, 2)
    assert.ok(!text.includes('版甲标记') && !text.includes('旧稿标记'))
    const hash = value => createHash('sha256').update(value).digest('hex')
    const seconds = elapsed => Math.round(elapsed / 10) / 100
    console.log(JSON.stringify({ exportedFileSha256: hash(bytes), exportedBodySha256: hash(body), count: 1,
      loginSeconds: seconds(loggedIn - started), readbackSeconds: seconds(readBack - loggedIn),
      exportSeconds: seconds(performance.now() - readBack) }))
  } finally {
    await context.close()
  }
}

async function verifyMixedPreflight(browser, origin) {
  const { context, page } = await signIn(browser, origin, fixture.phone)
  const api = '/api' + fixture.thirdPath + '/prepared-continuation-materials-v1/mixed-preview'
  const [response] = await Promise.all([
    page.waitForResponse(result => new URL(result.url()).pathname === api),
    page.goto(origin + fixture.thirdPath),
  ])
  assert.equal(response.status(), 200)
  const preview = (await response.json()).data
  assert.equal(preview.native.source, 'native')
  assert.equal(preview.native.selectionId, fixture.nativeSelection)
  assert.equal(preview.collaboration.source, 'author-collaboration')
  assert.equal(preview.collaboration.pin.selectionId, fixture.collaborationSelection)
  assert.equal(preview.collaboration.pin.versionId, fixture.selectedVersion)
  assert.equal(preview.dispatchAuthorized, false)
  const section = page.getByRole('region', { name: '第三章承接预检' })
  await section.getByText('前稿与写手输入已核验。', { exact: true }).waitFor()
  await section.getByText('第二章 · 作者已采用的协作稿', { exact: true }).waitFor()
  await context.close()
  console.log('AUTHOR-01C browser: real third chapter preflight and exact Native/collaboration selection IDs')
}

async function verifyFormalSave(browser, origin) {
  const first = await authorPage(browser, origin)
  const editor = first.panel.getByLabel('协作稿正文')
  let postCount = 0
  let lostRequest
  await first.page.route(origin + authorApi + '/versions', async route => {
    postCount++
    lostRequest = route.request().postDataJSON().requestId
    const committed = await route.fetch()
    await route.abort('connectionreset')
    assert.equal(committed.status(), 200)
  })
  await editor.fill(fixture.firstText)
  await first.panel.getByRole('button', { name: '保存协作稿' }).click()
  await first.panel.getByText('保存尚未确认，可按原请求查询或重试同一次提交。', { exact: true }).waitFor()
  const recovered = first.page.waitForResponse(response =>
    new URL(response.url()).pathname === authorApi + '/requests/' + lostRequest && response.request().method() === 'GET')
  await first.page.reload()
  assert.equal((await recovered).status(), 200)
  await first.panel.getByText('按原请求找回第 1 版。', { exact: true }).waitFor()
  assert.equal(postCount, 1)
  assert.equal(await editor.inputValue(), fixture.firstText)
  await first.page.unroute(origin + authorApi + '/versions')
  await editor.fill(fixture.revisionText)
  await first.panel.getByLabel('创作来源').selectOption('agent-assisted')
  await first.panel.getByRole('button', { name: '保存修订' }).click()
  await first.panel.getByText('第 2 版', { exact: true }).waitFor()
  assert.equal(await first.panel.getByRole('link', { name: '独立审读入口' }).count(), 0)
  await first.context.close()

  const reopened = await authorPage(browser, origin)
  await reopened.panel.getByText('第 2 版', { exact: true }).waitFor()
  assert.equal(await reopened.panel.getByLabel('协作稿正文').inputValue(), fixture.revisionText)
  assert.equal(await reopened.panel.getByLabel('创作来源').inputValue(), 'agent-assisted')
  await reopened.context.close()
  console.log('AUTHOR-02A browser: commit acknowledgement dropped, original request recovered by GET after reload, revision reread after new owner login')
}

async function verifyAuthor(browser, origin) {
  const first = await authorPage(browser, origin)
  const editor = first.panel.getByLabel('协作稿正文')
  await editor.fill(fixture.firstText)
  await first.panel.getByRole('button', { name: '保存协作稿' }).click()
  await first.panel.getByText('第 1 版', { exact: true }).waitFor()
  console.log('AUTHOR-01A browser: initial revision displayed')
  await editor.fill(fixture.revisionText)
  await first.panel.getByLabel('创作来源').selectOption('agent-assisted')
  await first.panel.getByRole('button', { name: '保存修订' }).click()
  await first.panel.getByText('第 2 版', { exact: true }).waitFor()
  console.log('AUTHOR-01A browser: second revision displayed')
  await first.page.reload()
  await first.panel.getByText('第 2 版', { exact: true }).waitFor()
  assert.equal(await editor.inputValue(), fixture.revisionText)
  await first.context.close()

  const reopened = await authorPage(browser, origin)
  await reopened.panel.getByText('第 2 版', { exact: true }).waitFor()
  assert.equal(await reopened.panel.getByLabel('协作稿正文').inputValue(), fixture.revisionText)
  assert.equal(await reopened.panel.getByLabel('创作来源').inputValue(), 'agent-assisted')
  await reopened.context.close()
  console.log('AUTHOR-01A browser: two real logins, initial save, author-confirmed revision, refresh and exact reread')
}

async function verifyAuthorReview(browser, origin) {
  const author = await authorPage(browser, origin)
  const { panel } = author
  const editor = panel.getByLabel('协作稿正文')
  assert.equal(await editor.inputValue(), fixture.firstText)
  await panel.getByText('等待独立审读', { exact: true }).waitFor()
  assert.equal(await panel.getByRole('button', { name: '采用此版本' }).count(), 0)
  const reviewPath = await panel.getByRole('link', { name: '独立审读入口' }).getAttribute('href')
  assert.equal(reviewPath, fixture.reviewPath)

  const reviewer = await signIn(browser, origin, fixture.reviewerPhone)
  const reviewPanel = reviewer.page.getByRole('region', { name: '协作稿独立审读' })
  const reviewApi = authorApi + '/independent-review'
  const noteLabels = {
    characters: '人物', causality: '因果', priorContext: '前情', suspense: '悬念',
    language: '语言', readingInterest: '阅读意愿', revisionBasis: '修订依据',
  }
  async function review(content, notes) {
    await readPanel(reviewer.page, origin, reviewPath, reviewApi)
    await reviewPanel.getByText(content, { exact: true }).waitFor()
    for (const [key, label] of Object.entries(noteLabels)) {
      await reviewPanel.getByLabel(label, { exact: true }).fill(notes[key])
    }
    await reviewPanel.getByLabel('审读结论', { exact: true }).selectOption('passed')
    await reviewPanel.getByRole('button', { name: '提交独立审读' }).click()
    await reviewPanel.getByText('审读已提交', { exact: true }).waitFor()
  }

  await review(fixture.firstText, fixture.firstNotes)
  const [reviewedA] = await Promise.all([
    author.page.waitForResponse(response => new URL(response.url()).pathname === authorApi),
    panel.getByRole('button', { name: '刷新审读' }).click(),
  ])
  const a = (await reviewedA.json()).data
  await panel.getByText('独立审读通过', { exact: true }).waitFor()
  await panel.getByText(fixture.firstNotes.revisionBasis, { exact: true }).waitFor()
  await editor.fill(fixture.revisionText)
  const adoptButton = panel.getByRole('button', { name: '采用此版本' })
  if (fixture.formalReviewOnly) assert.equal(await adoptButton.count(), 0)
  else assert.equal(await adoptButton.isDisabled(), true)
  await panel.getByLabel('创作来源').selectOption('agent-assisted')
  const [savedB] = await Promise.all([
    author.page.waitForResponse(response => new URL(response.url()).pathname === authorApi + '/versions'),
    panel.getByRole('button', { name: '保存修订' }).click(),
  ])
  const b = (await savedB.json()).data.version
  await panel.getByText('第 2 版', { exact: true }).waitFor()
  await panel.getByText('等待独立审读', { exact: true }).waitFor()
  assert.equal(await panel.getByRole('button', { name: '采用此版本' }).count(), 0)
  const token = await author.page.evaluate(() => localStorage.getItem('musespace_token'))
  for (const version of [a.version, b]) {
    const refused = await author.page.request.post(origin + authorApi + '/adoptions', {
      headers: { Authorization: 'Bearer ' + token },
      data: {
        grantId: version.grantId, versionId: version.id, contentSha256: version.contentSha256,
        basisSha256: version.basisSha256, reviewId: a.review.id, requestId: randomUUID(),
      },
    })
    assert.equal(refused.status(), fixture.formalReviewOnly ? 404 : 409)
  }

  await review(fixture.revisionText, fixture.revisedNotes)
  await panel.getByRole('button', { name: '刷新审读' }).click()
  await panel.getByText(fixture.revisedNotes.revisionBasis, { exact: true }).waitFor()
  if (fixture.formalReviewOnly) assert.equal(await adoptButton.count(), 0)
  else assert.equal(await adoptButton.isEnabled(), true)
  assert.equal(await reviewPanel.getByRole('button', { name: '采用此版本' }).count(), 0)
  await reviewer.context.close()
  await author.context.close()
  console.log(fixture.formalReviewOnly
    ? 'AUTHOR-02B browser: separately authorized reviewer reviewed A and B; revision cleared current review; adoption still disabled'
    : 'AUTHOR-01B browser: separate reviewer logged in, reviewed A, revision B required its own review before adoption became available')
}

async function verifyAuthorAdoption(browser, origin) {
  const { context, page, panel } = await authorPage(browser, origin)
  await panel.getByText(fixture.revisedNotes.revisionBasis, { exact: true }).waitFor()
  let requests = 0
  let race
  let lostRequest
  await page.route(origin + authorApi + '/adoptions', async route => {
    requests++
    const body = route.request().postDataJSON()
    const alternate = { ...body, requestId: randomUUID() }
    if (fixture.formalAdoption) {
      lostRequest = body.requestId
      race = Promise.all([route.fetch(), route.fetch()]).then(async results =>
        [...results, await route.fetch({ postData: alternate })])
      await race
      await route.abort('connectionreset')
      return
    }
    race = Promise.all([route.fetch(), route.fetch(), route.fetch({ postData: alternate })])
    await route.fulfill({ response: (await race)[0] })
  })
  await panel.getByRole('button', { name: '采用此版本' }).click()
  const confirm = page.getByRole('button', { name: '确认采用', exact: true })
  await confirm.waitFor()
  assert.equal(requests, 0, 'opening confirmation must not submit')
  if (fixture.formalAdoption) {
    await confirm.click()
    await panel.getByText('采用尚未确认，可按原请求查询或重试同一次提交。', { exact: true }).waitFor()
  } else {
    await Promise.all([
      page.waitForResponse(response => new URL(response.url()).pathname === authorApi + '/adoptions'),
      confirm.click(),
    ])
  }
  const [submission, duplicate, alternate] = await race
  assert.equal(duplicate.status(), submission.status())
  assert.deepEqual([submission.status(), alternate.status()].sort(), [200, 409])
  if (submission.status() === 200) {
    assert.deepEqual((await submission.json()).data.adoption, (await duplicate.json()).data.adoption)
    if (!fixture.formalAdoption) await panel.getByText('协作稿已采用', { exact: true }).waitFor()
  } else {
    await panel.getByText('采用被拒绝，请核对当前版本、审读和授权。', { exact: true }).waitFor()
  }
  assert.equal(requests, 1)
  if (fixture.formalAdoption) {
    const read = page.waitForResponse(response =>
      new URL(response.url()).pathname === authorApi + '/adoptions/requests/' + lostRequest && response.request().method() === 'GET')
    await page.reload()
    assert.equal((await read).status(), 200)
    await panel.getByText('按原请求找回采用结果。', { exact: true }).waitFor()
    assert.equal(requests, 1)
  } else {
    await page.reload()
  }
  await panel.getByText('已采用第 2 版', { exact: true }).waitFor()
  await context.close()

  const reopened = await authorPage(browser, origin)
  await reopened.panel.getByText('已采用第 2 版', { exact: true }).waitFor()
  await reopened.panel.getByText(fixture.revisedNotes.revisionBasis, { exact: true }).waitFor()
  assert.equal(await reopened.panel.getByLabel('协作稿正文').inputValue(), fixture.revisionText)
  assert.equal(await reopened.panel.getByLabel('创作来源').inputValue(), 'agent-assisted')
  assert.equal(await reopened.panel.getByRole('button', { name: '采用此版本' }).count(), 0)
  await reopened.context.close()
  console.log(fixture.formalAdoption
    ? 'AUTHOR-02B browser: owner confirmed, concurrent same-key adopts and alternate key yielded one decision; lost acknowledgement recovered by exact GET, fresh login recovered chosen B and review'
    : 'AUTHOR-01B browser: explicit confirmation, concurrent same-key and different-key requests yield one decision, adopted B reloaded after new login')
}
verify().catch(error => { console.error(error); proxy.close(); proxy.closeAllConnections(); process.exitCode = 1 })
