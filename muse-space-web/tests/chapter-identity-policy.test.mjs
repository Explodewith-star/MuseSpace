import assert from 'node:assert/strict'
import { test } from 'node:test'
import { readFileSync } from 'node:fs'
import { enableRoleIdentityPrototype, identityEditable, identityPolicyFromForm, newIdentityForm,
  identityUpdate, isIdentityReceipt, mintIdentityId, roleIdentityFormError, roleIdentityPrototypeEligible,
  sameIdentityPolicy, sameIdentityScope } from '../src/views/projects/chapters/detail/chapterIdentityPolicy.ts'

const scope = { ownerId:'author', projectId:'project', chapterId:'chapter', chapterVersion:123, epoch:1 }

test('literal Chinese names, explicitly approved aliases and optional role are preserved with no inference', () => {
  const form = newIdentityForm()
  form.characters.push({name:'林澄',aliases:'阿澄\n小林',forbiddenNames:'林成',required:false})
  form.requiredActions = '获得线索'
  form.deferredOrOptionalActions = '明日再核实\n可回头看一眼'
  const policy = identityPolicyFromForm(form)
  assert.deepEqual(policy, {version:1,characters:[{name:'林澄',aliases:['阿澄','小林'],forbiddenNames:['林成'],required:false}],
    requiredActions:['获得线索'],deferredOrOptionalActions:['明日再核实','可回头看一眼']})
  assert.deepEqual(newIdentityForm(policy),form)
  assert.equal(identityPolicyFromForm({...form, characters:[{...form.characters[0],name:''}]}),undefined)
})

test('author-confirmed empty policy payload is distinct from null and from omission', () => {
  const policy = identityPolicyFromForm(newIdentityForm(null))
  assert.deepEqual(policy,{version:1,characters:[],requiredActions:[],deferredOrOptionalActions:[]})
  assert.deepEqual(identityUpdate(scope,scope,policy),{identityPolicy:policy,identityPolicyExpectedChapterVersion:123})
  assert.notDeepEqual(policy,null)
  assert.notDeepEqual(identityUpdate(scope,scope,policy),{})
})

test('old version, switched project/chapter/owner and away-back epoch all reject save', () => {
  const policy = identityPolicyFromForm(newIdentityForm())
  for (const patch of [{chapterVersion:124},{chapterId:'B'},{projectId:'B'},{ownerId:'B'},{epoch:3}]) {
    assert.equal(identityUpdate(scope,{...scope,...patch},policy),undefined)
    assert.equal(sameIdentityScope(scope,{...scope,...patch}),false)
  }
})

test('readback receipt must have matching chapter/project, changed version and actual SHA', () => {
  const record = { id:'chapter',storyProjectId:'project',adoptionVersion:124, identityPolicy:identityPolicyFromForm(newIdentityForm()),identityPolicySha256:'a'.repeat(64),identityPolicyStale:false}
  assert.equal(isIdentityReceipt(record,scope,record.identityPolicy),true)
  assert.equal(isIdentityReceipt(record,scope,{...record.identityPolicy,requiredActions:['other']}),false)
  for (const patch of [{id:'other'},{storyProjectId:'other'},{adoptionVersion:123},{identityPolicySha256:null},{identityPolicy:null},{identityPolicyStale:true}])
    assert.equal(isIdentityReceipt({...record,...patch},scope),false)
})

test('only planned empty chapters without known original task can edit; UI and hook enforce explicit confirmation and bound readback', () => {
  assert.equal(identityEditable({status:0}),true)
  for (const patch of [{status:1},{draftText:'draft'},{finalText:'final'},{lastDraftTaskId:'known'},{privateRecoveryParentTaskId:'known'}])
    assert.equal(identityEditable({status:0,...patch}),false)
  const hook = readFileSync(new URL('../src/views/projects/chapters/detail/hooks.ts',import.meta.url),'utf8')
  assert.match(hook,/identityUpdate\(expected, readIdentityScope\(\), policy\)/)
  assert.match(hook,/updateChapter\(expected.projectId, expected.chapterId, payload\)/)
  assert.match(hook,/if \(!current\(\)\) return false/)
  assert.match(hook,/chapter.value.identityPolicySha256 !== updated.identityPolicySha256/)
  const panel = readFileSync(new URL('../src/views/projects/chapters/detail/ChapterIdentityPolicyPanel.vue',import.meta.url),'utf8')
  assert.match(panel,/!confirmed.value/)
  assert.match(panel,/required: false/)
  assert.match(panel,/全部留空表示明确确认空清单/)
})

const a = 'r_'+'a'.repeat(32), b = 'r_'+'b'.repeat(32), act = 'a_'+'1'.repeat(32)
const legacy = {version:1,characters:[{name:'邢溦',aliases:['小邢'],forbiddenNames:['邢渊'],required:true},
  {name:'祁芷',aliases:[],forbiddenNames:[],required:false}],requiredActions:['查看位置'],deferredOrOptionalActions:['明日归还']}
const rolePolicy = { ...legacy, version:2, characters:[{...legacy.characters[0],id:a},{...legacy.characters[1],id:b}],
  roleActions:[{id:act,actorId:a,description:'核对尺寸',required:true}] }

test('legacy read/save remains exact wire, explicit opt-in generates once, v2 reload preserves IDs and rename does not mint', () => {
  const form = newIdentityForm(legacy)
  assert.deepEqual(identityPolicyFromForm(form),legacy)
  assert.equal(form.version,1)
  const ids = [a,b]; let count = 0
  enableRoleIdentityPrototype(form, prefix => { assert.equal(prefix,'r'); return ids[count++] })
  enableRoleIdentityPrototype(form, () => { throw new Error('must not regenerate IDs') })
  assert.equal(count,2)
  form.roleActions = rolePolicy.roleActions.map(x=>({...x}))
  assert.deepEqual(identityPolicyFromForm(form),rolePolicy)
  const reopened = newIdentityForm(rolePolicy)
  reopened.characters[0].name = '邢潞'
  assert.equal(identityPolicyFromForm(reopened).characters[0].id,a)
  assert.equal(identityPolicyFromForm(reopened).roleActions[0].actorId,a)
  assert.notEqual(mintIdentityId('r'),mintIdentityId('r'))
  assert.match(mintIdentityId('r'),/^r_[0-9a-f]{32}$/)
  assert.match(mintIdentityId('a'),/^a_[0-9a-f]{32}$/)
})

test('role prototype allowed only first ordinary empty planned chapter and never the frozen native preparation', () => {
  assert.equal(roleIdentityPrototypeEligible({number:1,status:0}),false)
  assert.equal(roleIdentityPrototypeEligible({number:1,status:0,rolePrototypeConfigurable:true}),true)
  for (const patch of [{rolePrototypeConfigurable:false},{number:2},{firstCaseNativeDraft:true},{status:1},{draftText:'原稿'},{finalText:'终稿'},{lastDraftTaskId:'task'},{privateRecoveryParentTaskId:'old'}]) {
    assert.equal(roleIdentityPrototypeEligible({number:1,status:0,rolePrototypeConfigurable:true,...patch}),false)
  }
  const panel = readFileSync(new URL('../src/views/projects/chapters/detail/ChapterIdentityPolicyPanel.vue',import.meta.url),'utf8')
  assert.match(panel,/启用本章角色 ID 原型（v2）/)
  assert.match(panel,/非正式 M4 验收/)
  const hook = readFileSync(new URL('../src/views/projects/chapters/detail/hooks.ts',import.meta.url),'utf8')
  assert.match(hook,/policy.version === 2 && \(!roleIdentityPrototypeEligible/)
  assert.match(hook,/identityPolicy\?\.version === 2 && policy.version !== 2/)
  assert.match(hook,/singleAttemptRequired = computed\(\(\) => !!chapter.value\?\.privateSingleSubmit \|\| rolePrototype.value\)/)
  assert.match(hook,/rolePrototype.value && \(rolePrototypeGenerationBlocked.value/)
  assert.match(hook,/rolePrototypeLocked.value \|\| chapter.value\?\.privateSingleSubmit !== true/)
  assert.match(hook,/rolePrototype.value \? \[\] : disclosures.value/)
  assert.match(hook,/rolePrototype.value \? '' : referenceForm.text.trim\(\)/)
  const detail = readFileSync(new URL('../src/views/projects/chapters/detail/index.vue',import.meta.url),'utf8')
  assert.match(detail,/角色 ID 原型仅供隔离验证：页面只读展示渲染正文/)
  assert.match(detail,/!rolePrototype && editingSection !== 'draft' && chapter.draftText/)
  assert.match(detail,/!rolePrototype && editingSection !== 'final'/)
  assert.match(detail,/\{\{ chapter.draftText \}\}/)
})

test('v2 rejects absent, malformed/duplicate ID, cross-role name ambiguity, forbidden marker, dangling actor, and inconsistent required actions', () => {
  const invalid = [
    f=>{f.characters=[]},
    f=>{delete f.characters[0].id},
    f=>{f.characters[1].id=a},
    f=>{f.characters[1].aliases='邢'},
    f=>{f.characters[1].name='邢渊'},
    f=>{f.characters[1].name='{{ROLE'},
    f=>{f.characters[1].aliases='x'+a},
    f=>{f.characters.splice(0,1)},
    f=>{f.roleActions[0].id='broken'},
    f=>{f.roleActions.push({...f.roleActions[0]})},
    f=>{f.roleActions[0].actorId=b},
    f=>{f.roleActions[0].description='查看位置'},
    f=>{f.deferredOrOptionalActions='核对尺寸'},
  ]
  for (const mutate of invalid) {
    const form = newIdentityForm(rolePolicy)
    mutate(form)
    assert.ok(roleIdentityFormError(form))
    assert.equal(identityPolicyFromForm(form),undefined)
  }
  const optional = newIdentityForm(rolePolicy)
  optional.roleActions[0].actorId=b
  optional.roleActions[0].required=false
  assert.equal(roleIdentityFormError(optional),undefined)
  assert.equal(identityPolicyFromForm(optional).roleActions[0].required,false)
})

test('v2 readback must match exact character and action IDs, actor and flags, new chapter version and SHA', () => {
  const record = { id:'chapter', storyProjectId:'project', adoptionVersion:124, identityPolicy:rolePolicy,
    identityPolicySha256:'a'.repeat(64), identityPolicyStale:false, rolePrototypeConfigurable:true }
  assert.equal(isIdentityReceipt(record,scope,rolePolicy),true)
  assert.equal(sameIdentityPolicy(legacy,rolePolicy),false)
  for (const mutate of [p=>{p.characters[0].id=b},p=>{p.roleActions[0].id='a_'+'2'.repeat(32)},
    p=>{p.roleActions[0].actorId=b},p=>{p.roleActions[0].description='换动作'},p=>{p.roleActions[0].required=false},p=>{p.roleActions=[]}]) {
    const other = structuredClone(rolePolicy);mutate(other)
    assert.equal(isIdentityReceipt({...record,identityPolicy:other},scope,rolePolicy),false)
  }
  assert.equal(isIdentityReceipt({...record,identityPolicyStale:true},scope,rolePolicy),false)
  assert.equal(isIdentityReceipt({...record,adoptionVersion:123},scope,rolePolicy),false)
  assert.equal(isIdentityReceipt({...record,rolePrototypeConfigurable:false},scope,rolePolicy),false)
})
