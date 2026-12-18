// Run only against the disposable Linux sandbox created by cloud-sandbox.sh.
const { chromium } = require('playwright-core')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const { project, chapter, runs } = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'))
const [rejected, b, a] = runs
const base = 'http://127.0.0.1:5173'
const path = '/projects/' + project + '/chapters/' + chapter
const api = base + '/api' + path + '/generate-draft/runs'
const app = base + path
async function verify() {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_BIN || '/usr/bin/google-chrome' })
  try {
    const page = await browser.newPage({ viewport: { width: 1280, height: 850 } })
    const errors = []
    page.on('pageerror', e => errors.push(e.message))
    page.setDefaultTimeout(12000)
    const panel = page.locator('.draft-trace')
    const select = panel.locator('#draft-trace-run')
    const open = async () => {
      await panel.locator(':scope > summary').click()
      await panel.getByText('当前草稿来源 · ' + b, { exact: true }).waitFor()
      await panel.locator('blockquote').filter({ hasText: '乙稿独有的石桥' }).waitFor()
      await select.locator('option').nth(14).waitFor({ state: 'attached' })
      assert.equal(await select.inputValue(), b)
      assert.equal(await select.locator('option').count(), 15)
      assert(!(await panel.innerText()).includes('未采用的丙稿'))
    }
    await page.goto(app)
    await page.getByRole('dialog').getByRole('button', { name: '知道了' }).click()
    await open()
    await panel.getByText('修复改动范围', { exact: true }).click()
    await panel.getByText('旧引文有变化的要点 1', { exact: false }).waitFor()
    await panel.getByText('综合分 0.934', { exact: false }).waitFor()
    await select.selectOption(a)
    await panel.locator('blockquote').filter({ hasText: '甲稿独有的纸灯' }).waitFor()
    let release
    const gate = new Promise(resolve => { release = resolve })
    let started
    const arrived = new Promise(resolve => { started = resolve })
    let done
    const sent = new Promise(resolve => { done = resolve })
    await page.route(api + '/' + b, async route => {
      const response = await route.fetch()
      started()
      await gate
      await route.fulfill({ response })
      done()
    }, { times: 1 })
    await select.selectOption(b)
    await arrived
    await panel.getByText('正在读取任务', { exact: false }).waitFor()
    assert(!(await panel.innerText()).includes('甲稿独有的纸灯'))
    await select.selectOption(a)
    await panel.locator('blockquote').filter({ hasText: '甲稿独有的纸灯' }).waitFor()
    release()
    await sent
    await page.waitForLoadState('networkidle')
    assert.equal(await select.inputValue(), a)
    assert(!(await panel.innerText()).includes('乙稿独有的石桥'))
    await page.reload()
    await open()
    await select.selectOption(runs[3])
    await panel.getByText('评审未完成，但已有要点被判为未落实或矛盾', { exact: false }).waitFor()
    const merged = panel.locator('section').filter({ hasText: '同稿复核合并结果' })
    await merged.getByText('沿用首轮', { exact: false }).waitFor()
    await merged.getByText('本次复核', { exact: false }).waitFor()
    await merged.getByText('模型原判 · 已落实 · 已抓牢', { exact: false }).waitFor()
    assert.match(await merged.innerText(), /动作前有否定/)
    assert.match(await merged.innerText(), /开门者不同/)
    await page.route(api + '/' + rejected, route => route.fulfill({
      status: 503, json: { success: false, errorMessage: '详情测试失败' },
    }), { times: 1 })
    await select.selectOption(rejected)
    await panel.getByRole('alert').filter({ hasText: '503' }).waitFor()
    await panel.getByRole('button', { name: '重试' }).click()
    await panel.getByText('未采用的丙稿', { exact: true }).waitFor()
    await panel.getByText('历史快照格式异常', { exact: false }).waitFor()
    await panel.getByLabel('按任务状态筛选').selectOption('Failed')
    await panel.getByText('历史任务 · ' + rejected, { exact: true }).waitFor()
    await panel.getByRole('button', { name: '更早记录' }).click()
    await panel.getByText('历史任务 · ' + runs[17], { exact: true }).waitFor()
    assert.equal(await select.locator('option').count(), 1)
    await panel.getByText('此任务未留存正文。').waitFor()
    await panel.getByRole('button', { name: '较新记录' }).click()
    await panel.getByText('历史任务 · ' + rejected, { exact: true }).waitFor()
    await page.goto(app + '?draftTask=' + a)
    await panel.locator('blockquote').filter({ hasText: '甲稿独有的纸灯' }).waitFor()
    const plan = page.locator('#chapter-plan')
    const edit = plan.getByRole('button', { name: '编辑' })
    const save = plan.getByRole('button', { name: '保存' })
    const point = plan.getByPlaceholder('输入一条要点后回车添加')
    const mode = plan.getByLabel('要点核验方式')
    const chapterUpdates = []
    page.on('request', req => {
      if (req.method() === 'PUT' && req.url() === base + '/api' + path) chapterUpdates.push(req.postDataJSON())
    })
    await edit.click()
    assert(await page.getByRole('button', { name: '生成本章草稿' }).isDisabled())
    await mode.selectOption({ label: '章末逐字' })
    await point.fill('最后一盏灯熄灭了。')
    await save.click()
    // The unsent point enters the edit list synchronously. Wait for the PUT to finish.
    await edit.waitFor()
    await plan.getByText('【章末逐字】最后一盏灯熄灭了。', { exact: true }).waitFor()
    await page.reload()
    await plan.getByText('【章末逐字】最后一盏灯熄灭了。', { exact: true }).waitFor()
    await edit.click()
    await mode.selectOption({ label: '章末逐字' })
    await point.fill('另一句。')
    await save.click()
    await page.getByText('请先移除已有的章末逐字要求。').waitFor()
    assert.equal(await point.inputValue(), '另一句。')
    assert.equal(chapterUpdates.length, 1)
    await plan.getByRole('button', { name: '取消' }).click()
    await edit.waitFor()
    const sharedEndingNotice = '章末动作或章末逐字只可添加一条，请先移除已有要求。'
    const rejectEnding = async (label, text, expectedUpdates) => {
      await mode.selectOption({ label })
      await point.fill(text)
      await save.click()
      await page.getByText(sharedEndingNotice, { exact: true }).waitFor()
      assert.equal(await point.inputValue(), text)
      assert.equal(chapterUpdates.length, expectedUpdates)
      await plan.getByRole('button', { name: '取消' }).click()
      await edit.waitFor()
    }
    // A saved legacy ending blocks the semantic mode without sending a PUT.
    await edit.click()
    await rejectEnding('章末动作', '把时间写上值班板', 1)
    // The semantic mode is valid on its own; it blocks both competitors after save/reload.
    await edit.click()
    await plan.locator('li').filter({ hasText: '【章末逐字】最后一盏灯熄灭了。' }).getByRole('button').click()
    await mode.selectOption({ label: '章末动作' })
    await point.fill('把时间写上值班板')
    await save.click()
    await edit.waitFor()
    await page.reload()
    await plan.getByText('【章末动作】把时间写上值班板', { exact: true }).waitFor()
    assert.equal(chapterUpdates.length, 2)
    await edit.click()
    await rejectEnding('章末逐字', '另一句。', 2)
    await page.reload()
    await edit.click()
    await rejectEnding('章末动作', '重新记录交接时间', 2)
    const scope = page.getByRole('region', { name: '本章信息边界' })
    await scope.getByText('本章信息边界 · 自动隔离', { exact: true }).waitFor()
    await scope.getByRole('button', { name: '添加角色边界' }).click()
    await scope.getByText('本章信息边界 · 按角色限定', { exact: true }).waitFor()
    await scope.getByPlaceholder('角色名').fill('阿岑')
    const fields = scope.locator('textarea')
    for (const [i, value] of ['只认得来人', '不可叫出姓名', '仅看见迟疑'].entries()) {
      await fields.nth(i).fill(value)
    }
    const endpoint = base + '/api' + path + '/generate-draft'
    await page.route(endpoint, route => route.request().method() === 'POST'
      ? route.fulfill({ status: 503, json: { success: false } }) : route.continue())
    const submitted = page.waitForRequest(req => req.method() === 'POST' && req.url() === endpoint)
    await page.getByRole('button', { name: '生成本章草稿' }).click()
    assert.deepEqual((await submitted).postDataJSON().disclosures, [
      { actor: '阿岑', knowledge: '只认得来人', expression: '不可叫出姓名', readerLimit: '仅看见迟疑' },
    ])
    await page.reload()
    await scope.getByRole('button', { name: '添加角色边界' }).waitFor()
    assert.equal(await scope.locator('textarea').count(), 0)
    await scope.getByText('本章信息边界 · 自动隔离', { exact: true }).waitFor()
    assert.deepEqual(errors, [])
    console.log('Chapter UI passed: 18 runs, late A-B-A, refresh, 503 retry, status pages, legacy and deep link.')
  } finally {
    await browser.close()
  }
}
const deadline = setTimeout(() => { console.error('Chapter history exceeded 90 seconds'); process.exit(1) }, 90000)
verify().catch(error => { console.error(error); process.exitCode = 1 }).finally(() => clearTimeout(deadline))
