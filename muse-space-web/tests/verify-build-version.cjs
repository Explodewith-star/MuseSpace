// Browser verification of three production-mode builds, with a disposable version endpoint.
// Use playwright-core from a separate tooling directory via NODE_PATH.
const assert = require('node:assert/strict')
const fs = require('node:fs')
const http = require('node:http')
const path = require('node:path')
const { chromium } = require('playwright-core')

const a = 'a'.repeat(40)
const b = 'b'.repeat(40)
const zero = '0'.repeat(40)
async function verify() {
  let dist = path.resolve(process.argv[2])
  const second = path.resolve(process.argv[3])
  const zeroDist = path.resolve(process.argv[4])
  let api = a.toUpperCase()
  let status = 200
  let calls = 0
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, 'http://127.0.0.1')
    if (url.pathname === '/api/version') {
      calls++
      res.writeHead(status, { 'content-type': 'application/json', 'cache-control': 'no-store' })
      res.end(JSON.stringify({ revision: api }))
      return
    }
    const file = path.resolve(dist, '.' + url.pathname)
    if (!file.startsWith(dist + path.sep) || !fs.existsSync(file) || !fs.statSync(file).isFile()) {
      if (['/about', '/projects'].includes(url.pathname)) {
        res.writeHead(200, { 'content-type': 'text/html', 'cache-control': 'no-cache' })
        return res.end(fs.readFileSync(path.join(dist, 'index.html')))
      }
      return res.writeHead(404).end()
    }
    const types = { '.js': 'text/javascript', '.css': 'text/css' }
    res.setHeader('content-type', types[path.extname(file)] || 'application/octet-stream')
    res.end(fs.readFileSync(file))
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  let browser
  try {
    browser = await chromium.launch({ executablePath: process.env.CHROME_BIN })
    const page = await browser.newPage()
    page.setDefaultTimeout(8000)
    const base = 'http://127.0.0.1:' + server.address().port
    const observed = text => page.getByRole('status').filter({ hasText: text }).waitFor()
    const refresh = () => page.getByRole('button', { name: '重新查询 API 版本' }).click()
    await page.goto(base + '/about')
    await page.getByRole('button', { name: '知道了' }).click()
    await observed(/^Web 与 API 版本一致$/)
    assert.equal(await page.getByTestId('web-revision').innerText(), a)
    assert.equal(await page.getByTestId('api-revision').innerText(), a)
    api = b
    await refresh()
    await observed(/^Web 与 API 版本不一致$/)
    assert.equal(await page.getByTestId('api-revision').innerText(), b)
    api = 'not-a-commit'
    await refresh()
    await observed('版本未知，无法判断是否一致')
    assert.equal(await page.getByTestId('api-revision').innerText(), '未知')
    status = 503
    await refresh()
    await observed('无法获取 API 版本')
    await page.getByRole('link', { name: '返回项目' }).click()
    await page.waitForURL(base + '/projects')
    status = 200
    api = b
    dist = second
    await page.goto(base + '/about')
    await observed(/^Web 与 API 版本一致$/)
    assert.equal(await page.getByTestId('web-revision').innerText(), b)
    const unknown = () => observed('版本未知，无法判断是否一致')
    api = zero
    await refresh()
    await unknown()
    assert.equal(await page.getByTestId('web-revision').innerText(), b)
    assert.equal(await page.getByTestId('api-revision').innerText(), '未知')
    dist = zeroDist
    api = b
    await page.goto(base + '/about')
    await unknown()
    assert.equal(await page.getByTestId('web-revision').innerText(), '未知')
    assert.equal(await page.getByTestId('api-revision').innerText(), b)
    api = zero
    await refresh()
    await unknown()
    assert.equal(await page.getByTestId('api-revision').innerText(), '未知')
    assert.equal(calls, 8)
    console.log('Version UI passed: matching, mismatch, invalid, unavailable, navigation, fresh build, all-zero sentinel on either or both sides.')
  } finally {
    await browser?.close()
    server.close()
  }
}
verify().catch(error => { console.error(error); process.exitCode = 1 })
