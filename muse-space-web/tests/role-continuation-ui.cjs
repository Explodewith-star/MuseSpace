// Built UI mock, no real service or writer; tests primarily route, capability and lost ACK behavior.
const assert=require('node:assert/strict')
const fs=require('node:fs'), path=require('node:path')
const {chromium}=require(process.env.MUSE_TEST_PLAYWRIGHT||'playwright')
const root=path.resolve(__dirname,'../dist'), host='https://musespace-role-fixture.invalid'
const id=n=>`20000000-0000-4000-8000-${n.toString().padStart(12,'0')}`
const owner=id(1),project=id(2),outline=id(3),branch=id(4),chapter=id(5),task=id(6),request=id(7),selection=id(8),next=id(9)
const date='2026-12-24T00:00:00Z', text='虚构正文，核对时间。'
const user={id:owner,phoneNumber:'00000000000',role:'User',createdAt:date}
const jwt='fixture.'+Buffer.from(JSON.stringify({exp:Math.floor(Date.now()/1000)+1200})).toString('base64')+'.fixture'
const p={id:project,userId:owner,name:'角色续章虚构前端',outlineType:'原创主线',createdAt:date}
const o={id:outline,storyProjectId:project,name:'虚构原作',mode:'Original',chainId:branch,chainIndex:1,previousOutlineId:null,sourceNovelId:null,divergencePolicy:'Strict',isDefault:true,createdAt:date,updatedAt:date,chapterCount:1}
const roleId='r_'+'a'.repeat(32), hash='b'.repeat(64), policy={version:2,characters:[{id:roleId,name:'甲乙',aliases:['小甲'],forbiddenNames:[],required:true}],requiredActions:[],deferredOrOptionalActions:[],roleActions:[{id:'a_'+'c'.repeat(32),actorId:roleId,description:'核对时间',required:true}]}
const home=`/projects/${project}/chapters/${chapter}`, nextPage=`/projects/${project}/chapters/${next}`
const fixture={id:chapter,storyProjectId:project,storyOutlineId:outline,number:1,title:'虚构首章',goal:'核对时间',summary:'未结束',status:1,
 keyCharacterIds:[],mustIncludePoints:[],adoptionVersion:42,identityPolicy:policy,identityPolicyStale:false,
 identityPolicySha256:'a'.repeat(64),rolePrototypeConfigurable:false,roleContinuationEnabled:true,privateSingleSubmit:true,
 managedPublication:true,managedPublicationCanAdopt:true,managedPublicationState:'ready',lastDraftTaskId:task,draftTextHash:hash,draftText:text}
const complete={id:task,requestId:request,chapterId:chapter,status:'Completed',postProcessingPending:false,createdAt:date,candidateLength:text.length,validation:[]}
const material={title:'虚构次章',goal:'核对新地点',summary:'仍未揭晓原因'}
const expected={expectedTaskId:task,expectedChapterVersion:42,expectedDraftHash:hash}
const expectedNext={...expected,expectedChapterVersion:43,expectedSelectionId:selection,...material}
const nativePin={runId:id(10),requestId:request,taskId:task,approvedChapterVersion:42,approvalSha256:'d'.repeat(64)}
async function makePage(browser,mode) {
  const ctx=await browser.newContext()
  await ctx.addInitScript(({user,jwt})=>{localStorage.setItem('musespace_token',jwt);localStorage.setItem('musespace_user',JSON.stringify(user))},{user,jwt})
  let parent={...fixture}, child=null
  let currentTask={...complete}
  const native=mode.startsWith('native-')
  let nativeState='candidateReady'
  if(native) {
    parent.firstCaseNativeDraft=true
    parent.firstCaseNativeRoleEvidence=mode!=='native-disabled'
    parent.roleContinuationEnabled=false
    if(mode==='native-ready') {
      parent={...parent,status:0,lastDraftTaskId:null,draftText:null,draftTextHash:null,managedPublicationCanAdopt:false,managedPublicationState:'pending'}
      currentTask=null
      nativeState='ready'
    }
  }
  if(mode==='old') parent.roleContinuationEnabled=undefined
  if(mode==='held') { parent.managedPublicationState='held';parent.managedPublicationCanAdopt=false;currentTask.status='Failed' }
  if(mode==='pending') currentTask.postProcessingPending=true
  const stats={posts:[],otherWrites:[],gets:[]}
  await ctx.route('**/*',async route=>{
    const req=route.request(),url=new URL(req.url()),pathname=url.pathname,method=req.method()
    if(url.origin!==host)return route.abort('blockedbyclient')
    const reply=(data,status=200)=>route.fulfill({status,contentType:'application/json',body:JSON.stringify({success:true,data})})
    if(pathname==='/api'+home+'/first-case-native-draft-v1'&&native){
      if(method==='POST'){
        stats.posts.push({path:pathname,payload:req.postDataJSON()})
        assert.deepEqual(req.postDataJSON(),nativePin)
        nativeState='held'
        return route.abort('failed')
      }
      return reply({contractVersion:1,state:nativeState,ownerId:owner,projectId:project,branchId:branch,
        outlineId:outline,chapterId:chapter,chapterNumber:1,currentChapterVersion:parent.adoptionVersion,...nativePin})
    }
    if(pathname==='/api'+home+'/adopt-draft'&&method==='POST'){
      stats.posts.push({path:pathname,payload:req.postDataJSON()})
      assert.deepEqual(req.postDataJSON(),{overrideExisting:false,...expected})
      if(mode==='lost-adopt')return route.abort('failed')
      parent={...parent,status:3,adoptionVersion:43,managedPublicationCanAdopt:false,managedPublicationState:'published',roleSelectionId:selection,roleContinuationCanPlaceNext:true,roleContinuationEnabled:true,finalText:text}
      if(native) nativeState='published'
      return reply({adopted:true,status:3,finalLength:text.length,previousFinalLength:0,draftLength:text.length})
    }
    if(pathname==='/api'+home+'/place-next-role-chapter'&&method==='POST'){
      stats.posts.push({path:pathname,payload:req.postDataJSON()})
      assert.deepEqual(req.postDataJSON(),expectedNext)
      child={id:next,storyProjectId:project,storyOutlineId:outline,number:2,...material,status:0,keyCharacterIds:[],mustIncludePoints:[],adoptionVersion:51,
        identityPolicy:{...policy,characters:policy.characters.map(c=>({...c,required:false})),roleActions:[]},identityPolicyStale:true,
        identityPolicySha256:'c'.repeat(64),roleContinuationEnabled:true,privateSingleSubmit:true,rolePrototypeConfigurable:true,
        ...(native?{firstCaseNativeDraft:true,firstCaseNativeRoleEvidence:true}:{})}
      parent={...parent,roleContinuationCanPlaceNext:false,roleContinuationNextChapterId:next}
      return mode==='lost-place'?route.abort('failed'):reply(child,201)
    }
    if(pathname.startsWith('/api/')){
      if(method!=='GET'){stats.otherWrites.push(pathname);return reply(null,403)}
      stats.gets.push(pathname)
      if(pathname==='/api/projects/'+project)return reply({...p,...(native?{firstCaseNativeDraft:true}:{})})
      if(pathname==='/api/projects/'+project+'/outlines/'+outline)return reply(o)
      if(pathname==='/api/auth/me')return reply(user)
      if(pathname==='/api'+home)return reply(parent)
      if(pathname==='/api'+nextPage)return reply(child)
      if(pathname==='/api'+home+'/generate-draft')return reply(currentTask)
      if(pathname.endsWith('/generate-draft'))return reply(null)
      return reply([])
    }
    if(pathname.startsWith('/hubs/'))return route.fulfill({status:404,body:''})
    let abs=path.resolve(root,'.'+pathname)
    if(!abs.startsWith(root+path.sep)||!fs.existsSync(abs)||!fs.statSync(abs).isFile())abs=path.join(root,'index.html')
    return route.fulfill({path:abs})
  })
  const page=await ctx.newPage()
  page.setDefaultTimeout(10000)
  await page.goto(host+home)
  const changelog=page.getByRole('button',{name:'知道了',exact:true})
  if(await changelog.isVisible()){await changelog.click();await changelog.waitFor({state:'hidden'})}
  return {page,ctx,stats}
}
;(async()=>{
 const browser=await chromium.launch({executablePath:process.env.MUSE_TEST_CHROMIUM,chromiumSandbox:true,headless:true,args:['--disable-background-networking','--disable-dev-shm-usage']})
 try{
   for(const mode of ['old','held','pending','native-disabled']){
     const {page,ctx,stats}=await makePage(browser,mode)
     await page.getByRole('heading',{name:'本章身份和动作确认清单'}).waitFor()
     assert.equal(await page.getByRole('button',{name:'采用为定稿',exact:true}).count(),0,mode)
     assert.equal(await page.getByRole('button',{name:'放置下一章',exact:true}).count(),0,mode)
     assert.equal(stats.posts.length,0)
     await ctx.close()
   }
   for(const mode of ['ok','lost-place','native-ok']){
     const {page,ctx,stats}=await makePage(browser,mode)
     const adopt=page.getByRole('button',{name:'采用为定稿',exact:true})
     await adopt.waitFor();assert.equal(await adopt.isEnabled(),true)
     assert.equal(await page.getByRole('button',{name:'放置下一章',exact:true}).count(),0)
     await adopt.click()
     const place=page.getByRole('button',{name:'放置下一章',exact:true})
     await place.waitFor()
     assert.equal(await page.locator('.final-text').textContent(),text)
     // Cold UI read can show the selected predecessor without a second write.
     await page.reload();await place.waitFor()
     assert.equal(stats.posts.length,1)
     await place.click()
     await page.getByLabel('下一章标题',{exact:true}).fill(material.title)
     await page.getByLabel('下一章目标',{exact:true}).fill(material.goal)
     await page.getByLabel('下一章概要',{exact:true}).fill(material.summary)
     await page.getByRole('button',{name:'确认放置下一章',exact:true}).click()
     if(mode==='lost-place'){
       const open=page.getByRole('button',{name:'打开已放置下一章',exact:true})
       await open.waitFor()
       assert.equal(await page.getByRole('button',{name:'放置下一章',exact:true}).count(),0)
       await open.click()
     }
     await page.waitForURL(host+nextPage)
     await page.getByRole('heading',{name:'本章身份和动作确认清单'}).waitFor()
     await page.getByText('角色 ID：'+roleId,{exact:true}).waitFor()
     if(mode==='native-ok'){
       assert.equal(await page.getByRole('button',{name:'生成本章草稿',exact:true}).count(),0)
       await page.getByRole('button',{name:'生成首案本章（Dot）',exact:true}).waitFor()
       assert.equal(await page.getByRole('button',{name:'生成首案本章（Dot）',exact:true}).isDisabled(),true)
     } else assert.equal(await page.getByRole('button',{name:'生成本章草稿',exact:true}).isDisabled(),true)
     assert.equal(stats.posts.length,2)
     assert.deepEqual(stats.otherWrites,[])
     await ctx.close()
   }
   {
     const {page,ctx,stats}=await makePage(browser,'native-ready')
     const btn=page.getByRole('button',{name:'生成首案本章（Dot）',exact:true})
     await btn.waitFor();await page.getByText('本章批准版本已就绪，可生成一次。',{exact:true}).waitFor()
     assert.equal(await btn.isEnabled(),true)
     assert.equal(await page.getByRole('button',{name:'生成本章草稿',exact:true}).count(),0)
     await btn.click();await page.getByText('原任务待核，不要再次提交。',{exact:true}).waitFor()
     await page.reload();await page.getByText('原任务待核，不要再次提交。',{exact:true}).waitFor()
     assert.equal(await btn.isDisabled(),true);assert.equal(stats.posts.length,1)
     assert.ok(stats.posts[0].path.endsWith('/first-case-native-draft-v1'))
     assert.deepEqual(stats.otherWrites,[])
     await ctx.close()
   }
   const {page,ctx,stats}=await makePage(browser,'lost-adopt')
   const a=page.getByRole('button',{name:'采用为定稿',exact:true})
   await a.waitFor();await a.click()
   await page.getByText('采用未确认，请查看原任务和本章定稿；不会重复提交',{exact:true}).waitFor()
   await page.reload();await a.waitFor();await a.click()
   await page.getByText('采用未确认，请查看原任务和本章定稿；不会重复提交',{exact:true}).waitFor()
   assert.equal(stats.posts.length,1)
   assert.equal(await page.getByRole('button',{name:'放置下一章',exact:true}).count(),0)
   await ctx.close()
   console.log(JSON.stringify({passed:true,scope:'fictional built UI mock only',oldHeldPendingNoAdopt:true,managedAdoptionAndPlacementExactPins:true,coldSelectedNoReissue:true,roleIdRetainedStaleGenerationBlocked:true,lostAdoptNoReissue:true,lostPlacementReadbackOnly:true,nativeRoleDisabledNoAdopt:true,nativeRoleOriginalPathOnly:true,nativeRoleAdoptWithFrameAndPlacement:true}))
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1})
