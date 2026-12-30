// Standalone, no network: serve the built Vue route from bytes and use fictional API fixtures.
// Usage: MUSE_TEST_PLAYWRIGHT=/.../playwright MUSE_TEST_CHROMIUM=/.../chromium-headless-shell node tests/first-case-native-draft-ui.cjs
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const { chromium } = require(process.env.MUSE_TEST_PLAYWRIGHT || 'playwright')
const root = path.resolve(__dirname, '../dist')
const host = 'https://musespace-fixture.invalid'
const id = n => `10000000-0000-4000-8000-${n.toString().padStart(12, '0')}`
const owner = id(1), project = id(2), branch = id(3), outline = id(4), chapter = id(5)
const pin = {runId:id(6),requestId:id(7),taskId:id(8),approvedChapterVersion:2112,approvalSha256:'a'.repeat(64)}
const home = `/projects/${project}/chapters/${chapter}`, nativePath = '/api'+home+'/first-case-native-draft-v1'
const date = '2026-12-01T00:00:00Z'
const user = {id:owner,phoneNumber:'00000000000',role:'User',createdAt:date}
const jwt = 'fixture.'+Buffer.from(JSON.stringify({exp: Math.floor(Date.now()/1000)+1200})).toString('base64')+'.fixture'
const p = {id:project,userId:owner,name:'虚构前端验收',outlineType:'原创主线',createdAt:date}
const o = {id:outline,storyProjectId:project,name:'虚构首案',mode:'Original',chainId:branch,chainIndex:1,
  previousOutlineId:null,sourceNovelId:null,divergencePolicy:'Strict',isDefault:true,createdAt:date,updatedAt:date,chapterCount:1}
const ch = {id:chapter,storyProjectId:project,storyOutlineId:outline,number:2,title:'虚构章',goal:'虚构目标',summary:'虚构计划',
  status:0,keyCharacterIds:[],mustIncludePoints:[],firstCaseNativeDraft:true,adoptionVersion:2112,identityPolicy:{version:1,characters:[],requiredActions:[],deferredOrOptionalActions:[]},identityPolicyStale:false,identityPolicySha256:'c'.repeat(64)}
function frame(state, ownerId=owner) { return {contractVersion:1,state,ownerId,projectId:project,branchId:branch,outlineId:outline,chapterId:chapter,
  chapterNumber:2,currentChapterVersion:2112,...pin} }
async function makePage(browser, formal=true, mode='default') {
  const ctx = await browser.newContext()
  await ctx.addInitScript(({user,jwt}) => {
    localStorage.setItem('musespace_token', jwt)
    localStorage.setItem('musespace_user', JSON.stringify(user))
  }, {user,jwt})
  const stats = {posts:0, gets:[], otherPosts:[], badOwner:mode==='default', state:mode==='adopt'?'candidateReady':'ready', serverVersion:2112, approvedVersion:2112, chapterVersion:2112}
  if (mode==='stale') { stats.serverVersion=2113; stats.approvedVersion=2113 }
  stats.policy= mode==='identity-empty' ? null : ch.identityPolicy
  stats.policyStale= mode==='identity-stale'
  stats.policyHash= stats.policy ? ch.identityPolicySha256 : null
  stats.identityPuts=[]
  await ctx.route('**/*', async route => {
    const url = new URL(route.request().url()), pathname = url.pathname, method = route.request().method()
    if (url.origin !== host) return route.abort('blockedbyclient')
    const reply = (data, status=200) => route.fulfill({status,contentType:'application/json',body:JSON.stringify({success:true,data})})
    if (mode === 'history' && pathname.startsWith(nativePath + '/requests/')) {
      assert.equal(method, 'GET')
      const requestId = pathname.split('/').at(-1)
      if (requestId === id(70)) return reply({ requestId, taskId: id(80), outcome: 'notSent',
        feeState: 'noCharge', qualification: 'approvalRequired', receiptState: 'missing' })
      if (requestId === id(71)) return reply({ requestId, taskId: id(81), outcome: 'inFlight',
        feeState: 'unknown', qualification: 'blocked', receiptState: 'unconfirmed' })
      return reply(null, 404)
    }
    if (pathname === nativePath) {
      if (method === 'POST') {
        stats.posts++
        assert.deepEqual(route.request().postDataJSON(), {...pin,approvedChapterVersion:stats.approvedVersion})
        stats.state = 'held'
        return route.abort('failed') // emulate one lost ACK, no real backend
      }
      stats.gets.push(url.searchParams.get('requestId'))
      return reply({...frame(stats.state, stats.badOwner ? id(99) : owner),currentChapterVersion:stats.serverVersion,approvedChapterVersion:stats.approvedVersion,
        ...(stats.state === 'held' ? { receiptState:'received', costState:'unknown' } : {})})
    }
    if (pathname.startsWith('/api/')) {
      if (pathname === '/api'+home && method==='PUT' && mode.startsWith('identity-')) {
        const payload=route.request().postDataJSON()
        stats.identityPuts.push(payload)
        assert.deepEqual(Object.keys(payload).sort(), ['identityPolicy','identityPolicyExpectedChapterVersion'])
        assert.equal(payload.identityPolicyExpectedChapterVersion,stats.chapterVersion)
        stats.policy=payload.identityPolicy
        stats.policyStale=false
        stats.policyHash='d'.repeat(64)
        stats.chapterVersion++
        return reply({...ch,adoptionVersion:stats.chapterVersion,identityPolicy:stats.policy,
          identityPolicyStale:stats.policyStale,identityPolicySha256:stats.policyHash})
      }
      if (method !== 'GET') { stats.otherPosts.push(pathname); return reply(null, 403) }
      if (pathname === '/api/projects/'+project) return reply({...p,firstCaseNativeDraft:formal})
      if (pathname === '/api'+home) return reply({...ch,firstCaseNativeDraft:formal,adoptionVersion:stats.chapterVersion,identityPolicy:stats.policy,
        identityPolicyStale:stats.policyStale,identityPolicySha256:stats.policyHash,
        ...(mode==='adopt'?{draftText:'虚构测试候选文字',draftTextHash:'b'.repeat(64),managedPublication:true,
          managedPublicationCanAdopt:true,managedPublicationState:'ready',lastDraftTaskId:pin.taskId}:{} )})
      if (pathname === '/api/projects/'+project+'/outlines/'+outline) return reply(o)
      if (pathname === '/api/auth/me') return reply(user)
      if (pathname.endsWith('/generate-draft')) return reply(null)
      return reply([])
    }
    if (pathname.startsWith('/hubs/')) return route.fulfill({status:404,body:''})
    let abs = path.resolve(root, '.'+pathname)
    if (!abs.startsWith(root+path.sep) || !fs.existsSync(abs) || !fs.statSync(abs).isFile()) abs=path.join(root,'index.html')
    return route.fulfill({path:abs})
  })
  const page = await ctx.newPage()
  page.setDefaultTimeout(10000)
  await page.goto(host+home)
  const changelog = page.getByRole('button',{name:'知道了',exact:true})
  if (await changelog.isVisible()) { await changelog.click(); await changelog.waitFor({state:'hidden'}) }
  return {ctx,page,stats}
}
;(async()=>{
  const browser=await chromium.launch({executablePath:process.env.MUSE_TEST_CHROMIUM,chromiumSandbox:true,headless:true,
    args:['--disable-background-networking','--disable-dev-shm-usage']})
  try {
    const historical = await makePage(browser, true, 'history')
    const historyInput = historical.page.getByLabel('历史请求编号')
    const lookup = historical.page.getByRole('button', { name: '查询历史请求' })
    const historyResult = historical.page.getByLabel('历史请求结果')
    for (const [requestId, taskId, outcome] of [
      [id(70), id(80), '原任务已确认未派发'],
      [id(71), id(81), '原任务仍在处理'],
    ]) {
      await historyInput.fill(requestId)
      await lookup.click()
      await historyResult.getByText(taskId, { exact: true }).waitFor()
      await historyResult.getByText(outcome, { exact: true }).waitFor()
    }
    await historyInput.fill(id(72))
    await lookup.click()
    await historical.page.getByText('未能核对这个请求编号。').waitFor()
    assert.equal(await historyResult.count(), 0)
    assert.equal(historical.stats.posts, 0)
    assert.deepEqual(historical.stats.otherPosts, [])
    console.log('PASS native read-only page: two request IDs, exact tasks, missing request, zero POST')
    await historical.ctx.close()
    for (const mode of ['identity-empty','identity-stale']) {
      const fixture=await makePage(browser,true,mode)
      const page=fixture.page
      await page.getByRole('heading',{name:'本章身份和动作确认清单'}).waitFor()
      await page.getByText(mode==='identity-empty'?'尚未配置。空清单也必须由作者明确确认；未配置不等于已确认空清单。':'已保存的旧清单需重新确认：本章标题、目标或概要在确认后发生变化。下方旧清单及校验值仅供复核，不能用于生成。',{exact:true}).waitFor()
      assert.equal(await page.getByRole('button',{name:'生成首案本章（Dot）'}).isDisabled(),true)
      await page.getByRole('button',{name:mode==='identity-empty'?'编辑并确认本章清单':'复核并重新确认本章清单'}).click()
      const save=page.getByRole('button',{name:'保存作者确认清单'})
      assert.equal(await save.isDisabled(),true)
      await page.getByText('我确认以上姓名、别名、出场要求与动作分类均准确（全部留空表示明确确认空清单）。',{exact:true}).click()
      await save.click()
      await page.getByText('身份清单已保存，且已重新从服务端读取确认。',{exact:true}).waitFor()
      await page.getByText('已配置（作者确认空清单）。',{exact:true}).waitFor()
      assert.equal(fixture.stats.identityPuts.length,1)
      assert.deepEqual(fixture.stats.identityPuts[0].identityPolicy,{version:1,characters:[],requiredActions:[],deferredOrOptionalActions:[]})
      assert.equal(fixture.stats.posts,0)
      await fixture.ctx.close()
    }
    const {ctx,page,stats}=await makePage(browser)
    const panel=page.getByRole('complementary',{name:'首案本章生成（Dot）'})
    const submit=panel.getByRole('button',{name:'生成首案本章（Dot）',exact:true})
    await panel.waitFor()
    await page.getByText('当前任务或授权无法确认。', {exact:false}).waitFor()
    assert.equal(await submit.isDisabled(),true,'wrong owner cannot submit')
    assert.equal(await page.getByRole('button',{name:'生成本章草稿',exact:true}).count(),0)
    assert.equal(await page.getByRole('button',{name:'只生成首稿',exact:true}).count(),0)
    stats.badOwner=false
    await panel.getByRole('button',{name:'核对本章授权'}).click()
    await panel.getByText('本章批准版本已就绪，可生成一次。').waitFor()
    assert.equal(await submit.isEnabled(),true)
    await submit.click()
    await panel.getByText('原任务待核，不要再次提交。').waitFor()
    assert.equal(stats.posts,1)
    assert.equal(await submit.isDisabled(),true)
    assert.equal(stats.gets.at(-1),pin.requestId)
    const before=stats.gets.length
    await page.reload()
    await panel.getByText('原任务待核，不要再次提交。').waitFor()
    await panel.getByText('原始回执已保存。', {exact:false}).waitFor()
    await panel.getByText('费用仍待核，请以原任务的记录为准。').waitFor()
    assert.equal(stats.gets[before],pin.requestId,'first refreshed native GET is original request')
    await panel.getByRole('button',{name:'重查原任务'}).click()
    await panel.getByText('原任务待核，不要再次提交。').waitFor()
    assert.equal(stats.posts,1)
    assert.ok(stats.gets.slice(before).every(x=>x===pin.requestId))
    assert.deepEqual(stats.otherPosts,[])
    await ctx.close()
    const ordinary=await makePage(browser,false)
    await ordinary.page.getByRole('button',{name:'生成本章草稿',exact:true}).waitFor()
    assert.equal(await ordinary.page.getByRole('button',{name:'生成首案本章（Dot）',exact:true}).count(),0)
    assert.equal(ordinary.stats.gets.length,0)
    await ordinary.ctx.close()
    const stale=await makePage(browser,true,'stale')
    const stalePanel=stale.page.getByRole('complementary',{name:'首案本章生成（Dot）'})
    const staleSubmit=stalePanel.getByRole('button',{name:'生成首案本章（Dot）',exact:true})
    await stalePanel.getByText('本章页面版本与服务端当前版本不同', {exact:false}).waitFor()
    assert.equal(await staleSubmit.isDisabled(),true)
    assert.equal(stale.stats.posts,0)
    stale.stats.chapterVersion=2113
    await stalePanel.getByRole('button',{name:'刷新本章',exact:true}).click()
    await stalePanel.getByText('本章批准版本已就绪，可生成一次。').waitFor()
    assert.equal(await staleSubmit.isEnabled(),true)
    assert.equal(stale.stats.posts,0)
    await stale.ctx.close()
    const adopt=await makePage(browser,true,'adopt')
    const adoptButton=adopt.page.getByRole('button',{name:'采用为定稿',exact:true})
    const lockKey=`musespace-adopt:${project}:${chapter}:${pin.taskId}:2112`
    await adoptButton.waitFor()
    await adopt.page.waitForFunction(()=>Array.from(document.querySelectorAll('button')).some(b=>b.textContent.includes('采用为定稿')&&!b.disabled))
    await adopt.page.evaluate(key=>new Promise(resolve=>{
      void navigator.locks.request(key,()=>new Promise(release=>{window.releaseFixtureLock=release;resolve()}))
    }),lockKey)
    await adoptButton.click()
    await adopt.page.getByRole('button',{name:'返回章节列表'}).click()
    await adopt.page.waitForURL(host+`/projects/${project}/chapters`)
    await adopt.page.evaluate(()=>window.releaseFixtureLock())
    await adopt.page.waitForTimeout(500)
    assert.equal(adopt.stats.otherPosts.filter(p=>p.endsWith('/adopt-draft')).length,0)
    await adopt.ctx.close()
    console.log(JSON.stringify({passed:true,scope:'isolated fictional built-UI mock; no live API/model',nativePosts:stats.posts,
      nativeReadRequests:stats.gets.length,afterReloadExactOnly:true,ordinaryFallbackHidden:true,ordinaryM4ButtonRetained:true,staleReadyBlockedUntilRefresh:true,adoptNavigationWhileLockedNoPost:true}))
  } finally { await browser.close() }
})().catch(e=>{ console.error(e); process.exitCode=1 })
