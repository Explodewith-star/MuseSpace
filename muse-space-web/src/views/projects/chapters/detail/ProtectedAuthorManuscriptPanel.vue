<script setup lang="ts">
import { isAxiosError } from 'axios'
import { computed, onMounted, onUnmounted, ref } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCard from '@/components/base/AppCard.vue'
import AppConfirm from '@/components/base/AppConfirm.vue'
import {
  adoptAuthorManuscript, bindAuthorVersion, readAuthorAdoptionRequest, readAuthorManuscript,
  readAuthorSaveRequest, reviewCriteria, saveAuthorManuscript,
  type AdoptAuthorManuscript, type AuthorManuscript, type ManuscriptOrigin, type SaveAuthorManuscript,
} from '@/api/protected-author-manuscript'

const props = defineProps<{ ownerId: string; projectId: string; chapterId: string }>()
const scope = { projectId: props.projectId, chapterId: props.chapterId }
const storageKey = `author-save/${props.ownerId}/${props.projectId}/${props.chapterId}`
const adoptionKey = `author-adoption/${props.ownerId}/${props.projectId}/${props.chapterId}`
type RequestMarker = Pick<SaveAuthorManuscript, 'grantId' | 'requestId'>
type AdoptionMarker = Pick<AdoptAuthorManuscript, 'grantId' | 'requestId' | 'versionId' | 'reviewId'>
const lookup = ref<RequestMarker>()
const adoptionLookup = ref<AdoptionMarker>()
const lifetime = new AbortController()
const manuscript = ref<AuthorManuscript | null>(null)
const content = ref('')
const origin = ref<ManuscriptOrigin>('author')
const busy = ref(false)
const message = ref('')
const pending = ref<SaveAuthorManuscript>()
const pendingAdoption = ref<AdoptAuthorManuscript>()
const confirmingAdoption = ref(false)
const before = ref('')
const original = ref('')
const after = ref('')
const replacement = ref('')
const editing = computed(() => content.value !== (manuscript.value?.version?.content ?? '') ||
  origin.value !== (manuscript.value?.version?.origin ?? 'author'))
const editorLocked = computed(() => busy.value || !!pending.value || !!pendingAdoption.value || !!manuscript.value?.adoption)
const revisionPreview = computed(() => {
  const version = manuscript.value?.version
  const review = manuscript.value?.review
  if (!version || !review || review.versionId !== version.id || review.contentSha256 !== version.contentSha256 ||
    review.basisSha256 !== version.basisSha256 || editorLocked.value || editing.value ||
    !original.value || replacement.value === original.value) return
  const quote = before.value + original.value + after.value
  const start = version.content.indexOf(quote)
  if (start < 0 || version.content.indexOf(quote, start + 1) !== -1) return
  const offset = start + before.value.length
  return {
    content: version.content.slice(0, offset) + replacement.value + version.content.slice(offset + original.value.length),
    line: version.content.slice(0, offset).split('\n').length,
    revision: { reviewId: review.id, contentSha256: version.contentSha256, basisSha256: version.basisSha256,
      before: before.value, original: original.value, after: after.value, replacement: replacement.value },
  }
})

function setVersion(value: AuthorManuscript) {
  manuscript.value = value
  content.value = value.version?.content ?? ''
  origin.value = value.version?.origin ?? 'author'
  before.value = original.value = after.value = replacement.value = ''
}

function remember(marker?: RequestMarker) {
  lookup.value = marker
  storeMarker(storageKey, marker)
}

function rememberAdoption(marker?: AdoptionMarker) {
  adoptionLookup.value = marker
  storeMarker(adoptionKey, marker)
}

function storeMarker(key: string, marker?: RequestMarker) {
  try {
    if (marker) sessionStorage.setItem(key, JSON.stringify(marker))
    else sessionStorage.removeItem(key)
  } catch { /* The current page still retains the request ID. */ }
}

onMounted(async () => {
  try {
    const value = await readAuthorManuscript(scope.projectId, scope.chapterId, lifetime.signal)
    if (lifetime.signal.aborted) return
    setVersion(value)
    const stored = JSON.parse(sessionStorage.getItem(storageKey) ?? 'null') as RequestMarker | null
    if (stored?.grantId === value.grantId && typeof stored.requestId === 'string') {
      lookup.value = stored
      await recoverSave()
    }
    if (lifetime.signal.aborted) return
    const storedAdoption = JSON.parse(sessionStorage.getItem(adoptionKey) ?? 'null') as AdoptionMarker | null
    if (storedAdoption?.grantId === value.grantId && typeof storedAdoption.requestId === 'string' &&
        typeof storedAdoption.versionId === 'string' && typeof storedAdoption.reviewId === 'string') {
      adoptionLookup.value = storedAdoption
      await recoverAdoption()
    }
  } catch { /* The existing chapter page remains usable when this scoped panel is unavailable. */ }
})
onUnmounted(() => lifetime.abort())

async function recoverSave() {
  const marker = lookup.value
  if (!marker || busy.value || marker.grantId !== manuscript.value?.grantId) return
  busy.value = true
  try {
    const found = await readAuthorSaveRequest(scope.projectId, scope.chapterId, marker.requestId, lifetime.signal)
    if (lifetime.signal.aborted) return
    if (found.grantId !== marker.grantId || found.version?.requestId !== marker.requestId)
      throw Error('Author request lookup mismatch')
    if (pending.value || !editing.value) {
      if (found.version.revision >= (manuscript.value?.version?.revision ?? 0)) setVersion(found)
    }
    pending.value = undefined
    remember()
    message.value = `按原请求找回第 ${found.version.revision} 版。`
  } catch {
    if (!lifetime.signal.aborted) message.value = '尚未读回原保存请求。'
  } finally {
    busy.value = false
  }
}

async function save(preview?: NonNullable<typeof revisionPreview.value>) {
  if (busy.value || !manuscript.value || !content.value.trim() ||
    pendingAdoption.value || manuscript.value.adoption) return
  const body = pending.value ?? {
    grantId: manuscript.value.grantId,
    requestId: crypto.randomUUID(),
    parentId: manuscript.value.version?.id ?? null,
    origin: origin.value,
    content: preview?.content ?? content.value,
    ...(preview ? { revision: preview.revision } : {}),
  }
  pending.value = body
  remember({ grantId: body.grantId, requestId: body.requestId })
  busy.value = true
  message.value = ''
  try {
    const value = await saveAuthorManuscript(scope.projectId, scope.chapterId, body, lifetime.signal)
    if (lifetime.signal.aborted) return
    if (value.grantId !== body.grantId || value.version?.requestId !== body.requestId)
      throw Error('Author manuscript acknowledgement mismatch')
    setVersion(value)
    pending.value = undefined
    remember()
    message.value = '协作稿已保存'
  } catch (error) {
    if (lifetime.signal.aborted) return
    const status = isAxiosError(error) ? error.response?.status : undefined
    if (status && [400, 401, 403, 404, 409, 413].includes(status)) {
      pending.value = undefined
      remember()
      message.value = '保存被拒绝，请刷新核对当前授权或修订版本。'
    } else {
      message.value = '保存尚未确认，可按原请求查询或重试同一次提交。'
    }
  } finally {
    busy.value = false
  }
}

async function refreshReview() {
  if (busy.value || editing.value || pending.value || pendingAdoption.value) return
  busy.value = true
  message.value = ''
  try {
    const value = await readAuthorManuscript(scope.projectId, scope.chapterId, lifetime.signal)
    if (!lifetime.signal.aborted) setVersion(value)
  } catch {
    if (!lifetime.signal.aborted) {
      manuscript.value = null
      message.value = '当前协作授权已失效，请刷新章节核对。'
    }
  } finally {
    busy.value = false
  }
}

async function adopt() {
  const version = manuscript.value?.version
  const review = manuscript.value?.review
  if (busy.value || editing.value || !version || !review || !manuscript.value?.canAdopt) return
  const body = pendingAdoption.value ?? {
    ...bindAuthorVersion(version), reviewId: review.id, requestId: crypto.randomUUID(),
  }
  pendingAdoption.value = body
  rememberAdoption({ grantId: body.grantId, requestId: body.requestId, versionId: body.versionId, reviewId: body.reviewId })
  busy.value = true
  message.value = ''
  try {
    const value = await adoptAuthorManuscript(scope.projectId, scope.chapterId, body, lifetime.signal)
    if (lifetime.signal.aborted) return
    if (!matchesAdoption(value, body))
      throw Error('Author adoption acknowledgement mismatch')
    setVersion(value)
    pendingAdoption.value = undefined
    rememberAdoption()
    confirmingAdoption.value = false
    message.value = '协作稿已采用'
  } catch (error) {
    if (lifetime.signal.aborted) return
    const status = isAxiosError(error) ? error.response?.status : undefined
    confirmingAdoption.value = false
    if (status && [400, 401, 403, 404, 409].includes(status)) {
      pendingAdoption.value = undefined
      rememberAdoption()
      message.value = '采用被拒绝，请核对当前版本、审读和授权。'
    } else {
      message.value = '采用尚未确认，可按原请求查询或重试同一次提交。'
    }
  } finally {
    busy.value = false
  }
}

function matchesAdoption(value: AuthorManuscript, marker: AdoptionMarker) {
  return value.grantId === marker.grantId && value.adoption?.requestId === marker.requestId &&
    value.adoption.versionId === marker.versionId && value.version?.id === marker.versionId &&
    value.adoption.reviewId === marker.reviewId && value.review?.id === marker.reviewId
}

async function recoverAdoption() {
  const marker = adoptionLookup.value
  if (!marker || busy.value || marker.grantId !== manuscript.value?.grantId) return
  busy.value = true
  try {
    const value = await readAuthorAdoptionRequest(scope.projectId, scope.chapterId, marker.requestId, lifetime.signal)
    if (lifetime.signal.aborted) return
    if (!matchesAdoption(value, marker)) throw Error('Author adoption request lookup mismatch')
    setVersion(value)
    pendingAdoption.value = undefined
    rememberAdoption()
    message.value = '按原请求找回采用结果。'
  } catch {
    if (!lifetime.signal.aborted) message.value = '尚未读回原采用请求。'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <AppCard v-if="manuscript" role="region" aria-label="作者协作稿" class="author-manuscript">
    <h2>作者协作稿</h2>
    <p v-if="manuscript.version">第 {{ manuscript.version.revision }} 版</p>
    <label>
      创作来源
      <select v-model="origin" :disabled="editorLocked">
        <option value="author">作者撰写</option>
        <option value="agent-assisted">作者确认的 Agent 协作</option>
      </select>
    </label>
    <label>
      协作稿正文
      <textarea v-model="content" rows="9" :disabled="editorLocked"></textarea>
    </label>
    <div class="author-actions">
      <AppButton v-if="!manuscript.adoption" :disabled="busy || !!pendingAdoption || !content.trim()" @click="save()">
        {{ pending ? '重试保存' : manuscript.version ? '保存修订' : '保存协作稿' }}
      </AppButton>
      <AppButton
        v-if="lookup" variant="secondary" :disabled="busy" @click="recoverSave"
      >查找原保存请求</AppButton>
      <AppButton
        v-if="adoptionLookup" variant="secondary" :disabled="busy" @click="recoverAdoption"
      >查找原采用请求</AppButton>
      <AppButton
        v-if="manuscript.version && !manuscript.adoption && !manuscript.saveOnly"
        variant="secondary"
        :disabled="busy || editing || !!pending || !!pendingAdoption"
        @click="refreshReview"
      >刷新审读</AppButton>
      <RouterLink
        v-if="manuscript.version && !manuscript.adoption && manuscript.reviewEnabled !== false"
        :to="{ name: 'ProtectedAuthorIndependentReview', params: scope }"
      >独立审读入口</RouterLink>
    </div>
    <template v-if="manuscript.version && !manuscript.saveOnly">
      <p v-if="manuscript.adoption">已采用第 {{ manuscript.version.revision }} 版</p>
      <p v-if="manuscript.adoption" role="status">
        {{ manuscript.backupVerified ? '独立副本已验证' : '已保存，保护待确认' }}
      </p>
      <p v-if="!manuscript.review">等待独立审读</p>
      <template v-else>
        <p>{{ manuscript.review.decision === 'passed' ? '独立审读通过' : '独立审读建议修订' }}</p>
        <dl class="author-review">
          <template v-for="(label, field) in reviewCriteria" :key="field">
            <dt>{{ label }}</dt>
            <dd>{{ manuscript.review.notes[field] }}</dd>
          </template>
        </dl>
        <details v-if="!manuscript.adoption && !editing && !editorLocked">
          <summary>核对局部修订</summary>
          <label>左侧原文<textarea v-model="before" maxlength="2048" rows="2" /></label>
          <label>目标原句<textarea v-model="original" maxlength="2048" rows="2" /></label>
          <label>右侧原文<textarea v-model="after" maxlength="2048" rows="2" /></label>
          <label>替换为<textarea v-model="replacement" maxlength="2048" rows="2" /></label>
          <template v-if="revisionPreview">
            <p>从第 {{ revisionPreview.line }} 行开始，按正文换行从 1 计数，空行计入。</p>
            <p class="revision-text"><del>{{ original }}</del> → <ins>{{ replacement }}</ins></p>
          </template>
          <p v-else-if="original">请核对原句与上下文，只有唯一匹配才可确认。</p>
          <AppButton :disabled="!revisionPreview" @click="revisionPreview && save(revisionPreview)">确认并保存局修</AppButton>
        </details>
        <p v-if="manuscript.review.decision === 'passed' && !manuscript.canAdopt && !manuscript.adoption">
          当前审读不可用于采用
        </p>
        <AppButton
          v-if="manuscript.canAdopt"
          :disabled="busy || editing || !!pending"
          @click="confirmingAdoption = true"
        >{{ pendingAdoption ? '重试采用' : '采用此版本' }}</AppButton>
      </template>
      <AppConfirm
        v-model="confirmingAdoption"
        title="确认采用协作稿"
        :message="`采用第 ${manuscript.version.revision} 版及对应的独立审读，协作稿将锁定在此版本。`"
        confirm-text="确认采用"
        :loading="busy"
        @confirm="adopt"
      />
    </template>
    <p v-if="message" role="status">{{ message }}</p>
  </AppCard>
  <p v-else-if="message" role="status">{{ message }}</p>
</template>

<style scoped>
.author-manuscript { display: grid; gap: 0.75rem; margin-bottom: 1rem; }
.author-manuscript label { display: grid; gap: 0.375rem; }
.revision-text { white-space: pre-wrap; overflow-wrap: anywhere; }
.author-manuscript textarea, .author-manuscript select {
  box-sizing: border-box;
  width: 100%;
  padding: 0.625rem;
  font: inherit;
  color: inherit;
}
.author-manuscript textarea { resize: vertical; }
.author-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 0.75rem; }
.author-review { display: grid; gap: 0.25rem 0.75rem; grid-template-columns: max-content 1fr; }
.author-review dd { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; }
</style>
