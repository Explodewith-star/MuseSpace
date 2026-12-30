import assert from 'node:assert/strict'
import { test } from 'node:test'
import { readFileSync } from 'node:fs'
import { roleContinuationEnabled, roleAdoptionPin, rolePlacementPin, rolePlacementMaterial, sameRolePin } from '../src/views/projects/chapters/detail/roleContinuation.ts'
import { roleIdentityPrototypeEligible, newIdentityForm, identityPolicyFromForm, isIdentityReceipt } from '../src/views/projects/chapters/detail/chapterIdentityPolicy.ts'
import { submitManagedAdoptionOnce } from '../src/views/projects/chapters/detail/managedAdoptionLatch.ts'
const chapterId = '11111111-1111-4111-8111-111111111111'
const taskId = '22222222-2222-4222-8222-222222222222'
const selectionId = '33333333-3333-4333-8333-333333333333'
const nextId = '44444444-4444-4444-8444-444444444444'
const roleId = 'r_'+'a'.repeat(32)
const hash = 'a'.repeat(64)
const policy = { version:2, characters:[{ id:roleId, name:'甲乙', aliases:['小甲'], forbiddenNames:[], required:true }], roleActions:[{ id:'a_'+'b'.repeat(32), actorId:roleId, description:'核对时间', required:true }], requiredActions:[], deferredOrOptionalActions:[] }
const ready = { id:chapterId, storyProjectId:'project', storyOutlineId:'outline', number:1, identityPolicy:policy, identityPolicyStale:false,
  roleContinuationEnabled:true, managedPublication:true, managedPublicationCanAdopt:true, managedPublicationState:'ready',
  lastDraftTaskId:taskId, draftTextHash:hash, adoptionVersion:42, draftText:'原稿', finalText:null }
const task = { id:taskId, chapterId, status:'Completed', postProcessingPending:false }
const candidate = { expectedTaskId:taskId, expectedDraftHash:hash, expectedChapterVersion:42 }
const selected = { ...ready, roleSelectionId:selectionId, roleContinuationCanPlaceNext:true,
 managedPublicationCanAdopt:false, managedPublicationState:'published', adoptionVersion:43, finalText:'原稿' }

test('explicit scoped role extension permits only real ready candidate + completed same task; old/default-off never adopt', () => {
  assert.equal(roleContinuationEnabled(ready),true)
  assert.deepEqual(roleAdoptionPin(ready,task),candidate)
  for (const patch of [
    {roleContinuationEnabled:false},{roleContinuationEnabled:undefined},{firstCaseNativeDraft:true},
    {identityPolicy:{version:1}}, {identityPolicyStale:true},{identityPolicyStale:undefined},
    {managedPublication:false},{managedPublicationCanAdopt:false},{managedPublicationState:'held'},
    {managedPublicationState:'pending'},{managedPublicationState:'published'},{finalText:'已有定稿'},
    {lastDraftTaskId:nextId},{draftTextHash:'bad'},{adoptionVersion:0},{adoptionVersion:42.5},{draftText:'  '},
  ]) assert.equal(roleAdoptionPin({...ready,...patch},task),undefined,JSON.stringify(patch))
  for (const patch of [{status:'Failed'}, {status:'Running'},{postProcessingPending:true},{postProcessingPending:undefined},
    {chapterId:nextId},{id:nextId},{traceWarning:'有误'},{postProcessingWarning:'未完成'}])
    assert.equal(roleAdoptionPin(ready,{...task,...patch}),undefined,JSON.stringify(patch))
  assert.equal(roleAdoptionPin(ready,null),undefined)
})

test('only exact published final+selection+task/hash/version can place consecutive role successor', () => {
  const pin = rolePlacementPin(selected)
  assert.deepEqual(pin,{...candidate,expectedChapterVersion:43,expectedSelectionId:selectionId})
  assert.equal(rolePlacementPin(ready),undefined)
  for (const patch of [
    {roleContinuationEnabled:false},{roleContinuationCanPlaceNext:false},{roleContinuationCanPlaceNext:undefined},
    {roleSelectionId:null},{roleSelectionId:'bad'},{roleSelectionId:'00000000-0000-0000-0000-000000000000'},
    {number:8},{managedPublicationState:'ready'},{managedPublicationState:'pending'},
    {managedPublicationState:'held'},{finalText:'不同正文'},{finalText:null},{draftText:null},
    {identityPolicyStale:true},{roleContinuationNextChapterId:nextId},
  ]) assert.equal(rolePlacementPin({...selected,...patch}),undefined,JSON.stringify(patch))
  assert.equal(sameRolePin(pin,{...pin,expectedChapterVersion:44}),false)
  assert.equal(sameRolePin(pin,{...pin,expectedSelectionId:nextId}),false)
  assert.equal(sameRolePin(pin,{...pin}),true)
})

test('next chapter material preserves explicitly supplied exact text and is non-empty; inherited role id remains unchanged on author confirmation', () => {
  assert.deepEqual(rolePlacementMaterial({title:'第二章',goal:'确认位置',summary:'进屋核对'}),{title:'第二章',goal:'确认位置',summary:'进屋核对'})
  assert.equal(rolePlacementMaterial({title:'第二章',goal:' ',summary:'概述'}),undefined)
  assert.deepEqual(rolePlacementMaterial({title:' 第二章',goal:'目标',summary:'概要'}),{title:' 第二章',goal:'目标',summary:'概要'})
  assert.equal(rolePlacementMaterial({title:'第\u0000二章',goal:'目标',summary:'概要'}),undefined)
  assert.equal(rolePlacementMaterial({title:'第二章',goal:'甲'.repeat(8001),summary:'概要'}),undefined)
  const inherited = {...policy,characters:policy.characters.map(c=>({...c,required:false})),roleActions:[]}
  const next = {...ready,id:nextId,number:2,status:0,identityPolicy:inherited,identityPolicyStale:true,
    rolePrototypeConfigurable:true,lastDraftTaskId:undefined,draftText:undefined,finalText:undefined,adoptionVersion:44}
  assert.equal(roleIdentityPrototypeEligible(next),true)
  for (const patch of [{roleContinuationEnabled:false},{rolePrototypeConfigurable:false},{identityPolicy:{version:1}},
    {number:9},{lastDraftTaskId:taskId},{firstCaseNativeDraft:true}])
    assert.equal(roleIdentityPrototypeEligible({...next,...patch}),false)
  const form = newIdentityForm(inherited)
  form.characters[0].required = true
  form.roleActions.push({id:'a_'+'c'.repeat(32),actorId:roleId,description:'核对门口',required:true})
  const confirmed = identityPolicyFromForm(form)
  assert.equal(confirmed.characters[0].id,roleId)
  assert.equal(confirmed.roleActions[0].id,'a_'+'c'.repeat(32))
  assert.equal(isIdentityReceipt({...next,identityPolicy:confirmed,identityPolicyStale:false,adoptionVersion:45,identityPolicySha256:hash},
    {ownerId:'author',projectId:'project',chapterId:nextId,chapterVersion:44,epoch:1},confirmed),true)
})

test('explicit single-attempt latches refuse lost acknowledgement replay, stale scope and changed storage', async () => {
  const m = new Map()
  const storage={getItem:k=>m.get(k)??null,setItem:(k,v)=>m.set(k,v)}
  const lock=async(_k,body)=>body()
  let count=0
  const lost=()=>{count++;throw Error('lost ACK')}
  await assert.rejects(submitManagedAdoptionOnce('role/selection',lock,storage,()=>true,lost))
  await assert.rejects(submitManagedAdoptionOnce('role/selection',lock,storage,()=>true,lost))
  await assert.rejects(submitManagedAdoptionOnce('stale',lock,storage,()=>false,lost))
  assert.equal(count,1)
})

test('ordinary UI retains managed adopt one-shot and pinned next endpoint; no fallback to generic chapter create', () => {
  const hook=readFileSync(new URL('../src/views/projects/chapters/detail/hooks.ts',import.meta.url),'utf8')
  const detail=readFileSync(new URL('../src/views/projects/chapters/detail/index.vue',import.meta.url),'utf8')
  const api=readFileSync(new URL('../src/api/chapters.ts',import.meta.url),'utf8')
  const list=readFileSync(new URL('../src/views/projects/chapters/hooks.ts',import.meta.url),'utf8')
  assert.match(hook,/scopedRole && \(!roleCanAdopt.value \|\| overrideExisting \|\| nativeCandidate\)/)
  assert.match(hook,/scopedRole \|\| scope.firstCaseNativeDraft \|\| !stillInScope\(\)/)
  assert.match(hook,/submitManagedAdoptionOnce\(key,[\s\S]*?placeNextRoleChapter\(scope.projectId, scope.chapterId, token, \{ \.\.\.pin, \.\.\.material \}\)/)
  assert.match(hook,/roleNextChapterId.value !== readback.id/)
  assert.match(api,/fetch\(`\/api\/projects\/\$\{projectId\}\/chapters\/\$\{chapterId\}\/place-next-role-chapter`/)
  assert.match(detail,/roleContinuation && roleCanAdopt/)
  assert.match(detail,/v-if="roleCanPlaceNext"/)
  assert.match(list,/!roleOrdinaryMutationBlocked.value/)
})
