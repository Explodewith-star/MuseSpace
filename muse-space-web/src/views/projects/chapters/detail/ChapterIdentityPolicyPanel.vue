<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCard from '@/components/base/AppCard.vue'
import type { ChapterIdentityPolicy, ChapterResponse } from '@/types/models'
import { enableRoleIdentityPrototype, identityEditable, identityPolicyFromForm, mintIdentityId,
  newIdentityForm, roleIdentityFormError, roleIdentityPrototypeEligible, sameIdentityScope, type IdentityScope } from './chapterIdentityPolicy'

const props = defineProps<{
  chapter: ChapterResponse
  readScope: () => IdentityScope | undefined
  savePolicy: (scope: IdentityScope, policy: ChapterIdentityPolicy) => Promise<boolean>
  busy: boolean
  canEdit: boolean
}>()
const form = ref(newIdentityForm())
const originalScope = ref<IdentityScope>()
const confirmed = ref(false)
const submitting = ref(false)
const message = ref('')
const scope = computed(props.readScope)
const prototypeEligible = computed(() => roleIdentityPrototypeEligible(props.chapter))
const nativeRole = computed(() => props.chapter.firstCaseNativeDraft === true && props.chapter.firstCaseNativeRoleEvidence === true)
const editable = computed(() => props.canEdit && identityEditable(props.chapter) && !!scope.value && !props.busy &&
  ((props.chapter.identityPolicy?.version !== 2 && !nativeRole.value) || prototypeEligible.value))
const stale = computed(() => !!originalScope.value && !sameIdentityScope(originalScope.value, scope.value))
const formError = computed(() => roleIdentityFormError(form.value))
let operation = 0
watch(scope, value => {
  if (!value || !originalScope.value || value.epoch === originalScope.value.epoch) return
  operation++
  originalScope.value = undefined
  confirmed.value = false
  submitting.value = false
  message.value = ''
}, { flush: 'sync' })
watch(form, () => { confirmed.value = false }, { deep: true, flush: 'sync' })
function open() {
  if (!editable.value || !scope.value) return
  form.value = newIdentityForm(props.chapter.identityPolicy)
  originalScope.value = { ...scope.value }
  confirmed.value = false
  message.value = ''
}
function cancel() {
  if (submitting.value) return
  originalScope.value = undefined
  confirmed.value = false
  message.value = ''
}
function addCharacter() {
  form.value.characters.push({ name: '', aliases: '', forbiddenNames: '', required: false,
    ...(form.value.version === 2 ? { id: mintIdentityId('r') } : {}) })
}
function optIn() {
  if (!originalScope.value || !editable.value || stale.value || !prototypeEligible.value) return
  enableRoleIdentityPrototype(form.value)
}
function addRoleAction() {
  if (form.value.version !== 2) return
  form.value.roleActions.push({ id: mintIdentityId('a'), actorId: '', description: '', required: false })
}
function savedRoleName(actorId: string) {
  return props.chapter.identityPolicy?.characters.find(c => c.id === actorId)?.name || '引用待核对'
}
async function submit() {
  if (!originalScope.value || !confirmed.value || !editable.value || stale.value || submitting.value) return
  if (form.value.version === 2 && !prototypeEligible.value) {
    message.value = '此章节没有服务器确认的角色 ID 配置资格；不可提交。'
    return
  }
  if (nativeRole.value && form.value.version !== 2) {
    message.value = '本章首案证据协议要求明确确认角色 ID 清单；不能提交旧版清单。'
    return
  }
  const policy = identityPolicyFromForm(form.value)
  if (!policy) { message.value = formError.value || '请填写每个角色的完整原字姓名，姓名不能跨行。'; return }
  const bound = { ...originalScope.value }
  const mine = ++operation
  submitting.value = true
  message.value = ''
  const ok = await props.savePolicy(bound, policy)
  if (mine !== operation) return
  submitting.value = false
  confirmed.value = false
  if (ok) {
    originalScope.value = undefined
    message.value = '身份清单已保存，且已重新从服务端读取确认。'
  } else {
    message.value = '未能确认保存结果。请查看上方服务端清单与版本，必要时刷新页面后重新编辑；不要直接重复提交旧版本。'
  }
}
</script>

<template>
  <AppCard v-if="scope" class="section-card identity-policy">
    <h2>本章身份和动作确认清单</h2>
    <p>由作者逐字确认，不自动从自由文本推断。只填写本章允许的角色及称呼；没有要求出场的角色保持可选。</p>
    <div v-if="chapter.identityPolicy" aria-label="服务器已保存身份清单">
      <p v-if="chapter.identityPolicyStale" role="alert">已保存的旧清单需重新确认：本章标题、目标或概要在确认后发生变化。下方旧清单及校验值仅供复核，不能用于生成。</p>
      <p v-else>已配置{{ chapter.identityPolicy.characters.length === 0 && chapter.identityPolicy.requiredActions.length === 0 &&
        chapter.identityPolicy.deferredOrOptionalActions.length === 0 && !chapter.identityPolicy.roleActions?.length ? '（作者确认空清单）' : '' }}。</p>
      <p v-if="chapter.identityPolicy.version === 2">{{ nativeRole
        ? '首案专用角色 ID 与摘要证据协议：本章角色确认不代替原首案材料、版本、预算或写手授权；后章须保留已选前章角色身份，动作按本章另行确认。'
        : chapter.roleContinuationEnabled === true
        ? '角色 ID 结构化续章协议：角色 ID 与原字姓名分离。请重新确认本章动作；继承前章角色不等于要求本章重演其动作。'
        : '角色 ID 结构化协议（原型 v2，非正式 M4 验收）。姓名按作者确认原字渲染；动作主体仍须独立审核。' }} 此配置不自动启动生成。</p>
      <ul>
        <li v-for="(c, i) in chapter.identityPolicy.characters" :key="c.id || i">
          <strong>{{ c.name }}</strong>（{{ c.required ? '本章必出' : '可选' }}）；
          允许别名：{{ c.aliases.join('、') || '无' }}；禁用姓名：{{ c.forbiddenNames.join('、') || '无' }}
          <span v-if="chapter.identityPolicy.version === 2 && c.id" class="role-id">角色 ID：{{ c.id }}</span>
        </li>
      </ul>
      <p>本章必需动作：{{ chapter.identityPolicy.requiredActions.join('；') || '无' }}</p>
      <p>延期或可选动作（非本章必写）：{{ chapter.identityPolicy.deferredOrOptionalActions.join('；') || '无' }}</p>
      <template v-if="chapter.identityPolicy.version === 2">
        <p>角色绑定动作（{{ chapter.identityPolicy.roleActions.length }} 项）：</p>
        <ul>
          <li v-for="action in chapter.identityPolicy.roleActions" :key="action.id">
            {{ savedRoleName(action.actorId) }}（{{ action.required ? '必需' : '延期或可选' }}）：{{ action.description }}
            <span class="role-id">动作 ID：{{ action.id }}</span>
          </li>
        </ul>
      </template>
      <p class="digest">校验 SHA-256：{{ chapter.identityPolicySha256 || '未返回，需刷新核对' }}</p>
    </div>
    <p v-else>尚未配置。空清单也必须由作者明确确认；未配置不等于已确认空清单。</p>
    <p>当前章节版本：{{ chapter.adoptionVersion }}</p>
    <AppButton v-if="!originalScope && editable" size="sm" @click="open">{{ chapter.identityPolicyStale ? '复核并重新确认本章清单' : '编辑并确认本章清单' }}</AppButton>
    <p v-else-if="!originalScope && !editable">{{ chapter.identityPolicy?.version === 2 ? '角色 ID 原型清单当前仅供读取，须有服务端配置资格且未提交原任务才可编辑。' : '仅可在本章尚无正文、尚未提交原任务时确认；已有任务不可通过修改清单绕过。' }}</p>
    <form v-if="originalScope" @submit.prevent="submit">
      <fieldset :disabled="submitting || busy || stale">
        <template v-if="form.version === 1 && prototypeEligible">
          <p>{{ nativeRole ? '当前首案仅允许独立配置许可下明确启用角色 ID；原首案既有章、旧稿及授权不会自动升级。'
            : '可显式启用仅用于原创项目中唯一、普通空首章的角色 ID 原型（实际资格由服务端核验）。旧身份清单不会自动升级，也不会据此宣布正式首稿通过。' }}取消编辑可放弃尚未保存的升级。</p>
          <button type="button" @click="optIn">启用本章角色 ID 原型（v2）</button>
        </template>
        <p v-if="form.version === 2">{{ nativeRole ? '首案角色 ID 已选中。' : '角色 ID 原型已选中。' }}角色 ID 与原字姓名分离，明确角色绑定动作；保存后按本章材料版本确认，不自动退回旧协议。</p>
        <div v-for="(c, i) in form.characters" :key="c.id || i" class="char-row">
          <span v-if="form.version === 2" class="role-id">角色 ID：{{ c.id }}</span>
          <label>角色原字姓名 <input v-model="c.name" type="text" maxlength="80" required /></label>
          <label><input v-model="c.required" type="checkbox" /> 当前章必须出现（不勾选为可选）</label>
          <label>明确允许的别名（每行一个） <textarea v-model="c.aliases" rows="2" /></label>
          <label>明确易错或禁止的姓名形式（每行一个） <textarea v-model="c.forbiddenNames" rows="2" /></label>
          <button type="button" @click="form.characters.splice(i,1)">移除角色</button>
        </div>
        <button type="button" @click="addCharacter">添加角色</button>
        <label>{{ form.version === 2 ? '通用必需动作（每行一项，不与角色绑定动作重复）' : '本章必需动作（每行一项）' }} <textarea v-model="form.requiredActions" rows="3" /></label>
        <label>{{ form.version === 2 ? '通用延期或可选动作（每行一项，不与角色绑定动作重复）' : '延期或可选动作，不要求本章必须写出（每行一项）' }} <textarea v-model="form.deferredOrOptionalActions" rows="3" /></label>
        <template v-if="form.version === 2">
          <p>角色绑定动作：明确谁执行哪项动作。移除角色后，请重新确认相关执行者或移除对应动作；系统不会猜测替换。</p>
          <div v-for="(action, i) in form.roleActions" :key="action.id" class="char-row">
            <span class="role-id">动作 ID：{{ action.id }}</span>
            <label>动作执行者
              <select v-model="action.actorId" required>
                <option disabled value="">请选择角色</option>
                <option v-if="action.actorId && !form.characters.some(c => c.id === action.actorId)" disabled :value="action.actorId">原角色已移除，请重新明确选择</option>
                <option v-for="c in form.characters" :key="c.id" :value="c.id">{{ c.name || '未命名角色' }}（{{ c.id }}）</option>
              </select>
            </label>
            <label>角色动作描述 <textarea v-model="action.description" rows="2" maxlength="500" required /></label>
            <label><input v-model="action.required" type="checkbox" /> 本章必须由该角色完成（不勾选为延期或可选）</label>
            <button type="button" @click="form.roleActions.splice(i,1)">移除动作</button>
          </div>
          <button type="button" @click="addRoleAction">添加角色绑定动作</button>
        </template>
        <label><input v-model="confirmed" type="checkbox" /> 我确认以上姓名、别名、出场要求与动作分类均准确（全部留空表示明确确认空清单）。</label>
      </fieldset>
      <p v-if="stale" role="alert">章节或版本已变化，请取消并重新编辑，不可保存旧版。</p>
      <p v-if="formError" role="alert">{{ formError }}</p>
      <AppButton size="sm" type="submit" :disabled="!confirmed || !editable || stale || submitting || !!formError || (form.version === 2 && !prototypeEligible)" :loading="submitting">保存作者确认清单</AppButton>
      <button type="button" :disabled="submitting" @click="cancel">取消</button>
    </form>
    <p v-if="message" role="status">{{ message }}</p>
  </AppCard>
</template>

<style scoped>
.identity-policy label { display: block; margin: 0.5rem 0; }
.identity-policy input[type=text], .identity-policy textarea, .identity-policy select { display: block; width: 100%; border: 1px solid currentColor; padding: 0.25rem; border-radius: 4px; }
.identity-policy fieldset { border: 0; padding: 0; margin: 0.8rem 0; min-width: 0; }
.char-row { border-block-end: 1px solid currentColor; margin-bottom: 0.8rem; padding-bottom: 0.8rem; }
.digest { overflow-wrap: anywhere; }
.role-id { display: block; font-size: 0.85em; overflow-wrap: anywhere; }
</style>
