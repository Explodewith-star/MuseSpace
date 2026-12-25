import assert from 'node:assert/strict'
import { test } from 'node:test'
import { readFileSync } from 'node:fs'
import { nativeRoleEvidenceEnabled, nativeIdentityConfirmed, roleContinuationEnabled, roleAdoptionPin, rolePlacementPin } from '../src/views/projects/chapters/detail/roleContinuation.ts'
import { roleIdentityPrototypeEligible, isIdentityReceipt, newIdentityForm, enableRoleIdentityPrototype, identityPolicyFromForm } from '../src/views/projects/chapters/detail/chapterIdentityPolicy.ts'
const role='r_'+'a'.repeat(32), action='a_'+'b'.repeat(32), hash='c'.repeat(64)
const chapter='20000000-0000-4000-8000-000000000005', task='20000000-0000-4000-8000-000000000006', selection='20000000-0000-4000-8000-000000000007'
const old={version:1,characters:[],requiredActions:[],deferredOrOptionalActions:[]}
const policy={...old,version:2,characters:[{id:role,name:'甲乙',aliases:['小甲'],forbiddenNames:[],required:true}],roleActions:[{id:action,actorId:role,description:'核清',required:true}]}
const prepared={id:chapter,storyProjectId:'project',number:1,status:0,firstCaseNativeDraft:true,adoptionVersion:42,
 identityPolicy:old,identityPolicyStale:false,identityPolicySha256:hash}
const scoped={...prepared,firstCaseNativeRoleEvidence:true,rolePrototypeConfigurable:true}
test('Native role mode default-off and identity confirms only the explicitly selected wire',()=>{
 assert.equal(nativeRoleEvidenceEnabled(prepared),false)
 assert.equal(nativeIdentityConfirmed(prepared),true)
 assert.equal(nativeIdentityConfirmed({...prepared,identityPolicy:policy}),false)
 assert.equal(nativeIdentityConfirmed(scoped),false)
 assert.equal(nativeIdentityConfirmed({...scoped,identityPolicy:policy}),true)
 for(const patch of [{firstCaseNativeRoleEvidence:false},{firstCaseNativeDraft:false},{identityPolicyStale:true},{identityPolicySha256:'x'}])
   assert.equal(nativeIdentityConfirmed({...scoped,identityPolicy:policy,...patch}),false)
})
test('Native role config has independent exact capability; legacy scope or ordinary flag do not enable it',()=>{
 assert.equal(roleIdentityPrototypeEligible({...prepared,rolePrototypeConfigurable:true,roleContinuationEnabled:true}),false)
 assert.equal(roleIdentityPrototypeEligible(scoped),true)
 assert.equal(roleIdentityPrototypeEligible({...scoped,rolePrototypeConfigurable:false}),false)
 const second={...scoped,number:2,identityPolicy:policy,identityPolicyStale:true}
 assert.equal(roleIdentityPrototypeEligible(second),true)
 for(const patch of [{firstCaseNativeRoleEvidence:false},{rolePrototypeConfigurable:false},{identityPolicy:old},{number:9},{lastDraftTaskId:task}])
   assert.equal(roleIdentityPrototypeEligible({...second,...patch}),false,JSON.stringify(patch))
 const form=newIdentityForm({...old,characters:[{name:'甲乙',aliases:['小甲'],forbiddenNames:[],required:true}]})
 enableRoleIdentityPrototype(form,()=>role)
 form.roleActions=[{id:action,actorId:role,description:'核清',required:true}]
 assert.deepEqual(identityPolicyFromForm(form),policy)
 const scope={ownerId:'owner',projectId:'project',chapterId:chapter,chapterVersion:42,epoch:1}
 const r={...scoped,adoptionVersion:43,identityPolicy:policy}
 assert.equal(isIdentityReceipt(r,scope,policy),true)
 assert.equal(isIdentityReceipt({...r,firstCaseNativeRoleEvidence:false},scope,policy),false)
})
test('Native role adoption cannot be captured by ordinary role candidate even with all ordinary flags',()=>{
 const ready={...scoped,identityPolicy:policy,adoptionVersion:44,roleContinuationEnabled:true,
   managedPublication:true,managedPublicationState:'ready',managedPublicationCanAdopt:true,lastDraftTaskId:task,
   draftTextHash:hash,draftText:'原稿'}
 const receipt={id:task,chapterId:chapter,status:'Completed',postProcessingPending:false}
 assert.equal(roleAdoptionPin(ready,receipt),undefined)
 const ordinary={...ready,firstCaseNativeDraft:false,firstCaseNativeRoleEvidence:false}
 assert.ok(roleAdoptionPin(ordinary,receipt))
 assert.equal(roleContinuationEnabled({...ready,firstCaseNativeRoleEvidence:false}),false)
 const published={...ready,managedPublicationState:'published',roleSelectionId:selection,roleContinuationCanPlaceNext:true,finalText:'原稿'}
 assert.ok(rolePlacementPin(published))
 assert.equal(rolePlacementPin({...published,firstCaseNativeRoleEvidence:false}),undefined)
 assert.equal(rolePlacementPin({...published,roleContinuationCanPlaceNext:false}),undefined)
 assert.equal(rolePlacementPin({...published,roleSelectionId:null}),undefined)
})
test('source wiring preserves one original Native submission and NativeCandidate adoption, without ordinary fallback',()=>{
 const hook=readFileSync(new URL('../src/views/projects/chapters/detail/hooks.ts',import.meta.url),'utf8')
 const detail=readFileSync(new URL('../src/views/projects/chapters/detail/index.vue',import.meta.url),'utf8')
 const panel=readFileSync(new URL('../src/views/projects/chapters/detail/FirstCaseNativeDraftPanel.vue',import.meta.url),'utf8')
 const api=readFileSync(new URL('../src/api/first-case-native-draft.ts',import.meta.url),'utf8')
 assert.match(hook,/const scopedRole = rolePrototype.value && scope.firstCaseNativeDraft !== true/)
 assert.match(hook,/nativeCandidate.taskId !== scope.lastDraftTaskId \|\| nativeCandidate.chapterVersion !== scope.adoptionVersion/)
 assert.match(hook,/if \(scopedRole \|\| scope.firstCaseNativeDraft \|\| !stillInScope\(\)\) return/)
 assert.match(hook,/response.firstCaseNativeDraft === true\) !== \(currentChapter.firstCaseNativeDraft === true\)/)
 assert.match(hook,/readback.firstCaseNativeDraft === true\) !== \(currentChapter.firstCaseNativeDraft === true\)/)
 assert.match(detail,/:identity-confirmed="nativeIdentityReady"/)
 assert.match(detail,/v-if="!firstCaseNative && editingSection !== 'draft'"/)
 assert.match(panel,/submitNativeOnce/)
 assert.match(api,/first-case-native-draft-v1/)
})
