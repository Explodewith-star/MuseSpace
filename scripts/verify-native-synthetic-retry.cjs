const assert = require('node:assert/strict')
const fs = require('node:fs')
const http = require('node:http')
const path = require('node:path')
const { chromium } = require('playwright-core')

const fixture = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'))
const root = path.resolve(__dirname, '../muse-space-web/dist')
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
      await verifyAuthor(browser, origin)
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

async function verifyAuthor(browser, origin) {
  async function signIn() {
    const context = await browser.newContext()
    await context.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort())
    const page = await context.newPage()
    page.setDefaultTimeout(20000)
    page.setDefaultNavigationTimeout(20000)
    await page.goto(origin + '/login')
    await page.getByRole('button', { name: '知道了', exact: true }).click()
    await page.getByLabel('手机号', { exact: true }).fill(fixture.phone)
    const [login] = await Promise.all([
      page.waitForResponse(response => new URL(response.url()).pathname === '/api/auth/login'),
      page.getByRole('button', { name: '登录', exact: true }).click(),
    ])
    assert.equal(login.status(), 200, 'ordinary author login')
    console.log('AUTHOR-01A browser: ordinary login returned 200')
    await page.waitForURL(origin + '/projects')
    const panelPath = '/api' + fixture.path + '/protected-author-manuscript-v1'
    const [scope] = await Promise.all([
      page.waitForResponse(response => new URL(response.url()).pathname === panelPath),
      page.goto(origin + fixture.path),
    ])
    assert.equal(scope.status(), 200, 'authorized author panel lookup')
    console.log('AUTHOR-01A browser: author panel lookup returned 200')
    return { context, page, panel: page.getByRole('region', { name: '作者协作稿' }) }
  }
  const first = await signIn()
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

  const reopened = await signIn()
  await reopened.panel.getByText('第 2 版', { exact: true }).waitFor()
  assert.equal(await reopened.panel.getByLabel('协作稿正文').inputValue(), fixture.revisionText)
  assert.equal(await reopened.panel.getByLabel('创作来源').inputValue(), 'agent-assisted')
  await reopened.context.close()
  console.log('AUTHOR-01A browser: two real logins, initial save, author-confirmed revision, refresh and exact reread')
}
verify().catch(error => { console.error(error); proxy.close(); proxy.closeAllConnections(); process.exitCode = 1 })
