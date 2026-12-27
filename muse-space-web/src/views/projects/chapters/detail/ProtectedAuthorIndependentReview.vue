<script setup lang="ts">
import { isAxiosError } from 'axios'
import { computed, ref, watch } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCard from '@/components/base/AppCard.vue'
import { useAuthStore } from '@/store/modules/auth'
import {
  bindAuthorVersion, readIndependentReview, readIndependentReviewRequest, reviewCriteria, submitIndependentReview,
  type AuthorManuscript, type AuthorReviewRequest, type ReviewDecision, type ReviewNotes, type SubmitAuthorReview,
} from '@/api/protected-author-manuscript'

const props = defineProps<{ projectId: string; chapterId: string }>()
const auth = useAuthStore()
const storageKey = computed(() => `author-review/${auth.user?.id}/${props.projectId}/${props.chapterId}`)
const manuscript = ref<AuthorManuscript | null>(null)
const notes = ref<ReviewNotes>(blankNotes())
const decision = ref<ReviewDecision>('needs-revision')
const marker = ref<AuthorReviewRequest>()
const blocked = ref(false)
const busy = ref(false)
const message = ref('')
let lifetime: AbortController | undefined

function blankNotes(): ReviewNotes {
  return { characters: '', causality: '', priorContext: '', suspense: '', language: '', readingInterest: '', revisionBasis: '' }
}

watch(storageKey, async (key, _, cleanup) => {
  const current = new AbortController()
  lifetime = current
  cleanup(() => current.abort())
  manuscript.value = null
  marker.value = undefined
  blocked.value = false
  notes.value = blankNotes()
  decision.value = 'needs-revision'
  busy.value = true
  message.value = ''
  try {
    const saved = JSON.parse(sessionStorage.getItem(key) ?? 'null') as AuthorReviewRequest | null
    if (saved) {
      marker.value = saved
      await recover(current)
      return
    }
    const value = await readIndependentReview(props.projectId, props.chapterId, current.signal)
    if (!current.signal.aborted) manuscript.value = value
  } catch {
    if (!current.signal.aborted) message.value = '当前账号无法读取此协作稿的独立审读。'
  } finally {
    if (!current.signal.aborted) busy.value = false
  }
}, { immediate: true })

function remember(value?: AuthorReviewRequest) {
  if (value) sessionStorage.setItem(storageKey.value, JSON.stringify(value))
  else sessionStorage.removeItem(storageKey.value)
  marker.value = value
}

function matches(value: AuthorManuscript, request: AuthorReviewRequest) {
  return value.grantId === request.grantId && value.version?.id === request.versionId &&
    value.version.contentSha256 === request.contentSha256 && value.version.basisSha256 === request.basisSha256 &&
    (!value.review || (value.review.requestId === request.requestId && value.review.versionId === request.versionId &&
      value.review.contentSha256 === request.contentSha256 && value.review.basisSha256 === request.basisSha256))
}

async function recover(current = lifetime) {
  const request = marker.value
  if (!current || !request) return
  busy.value = true
  try {
    const value = await readIndependentReviewRequest(props.projectId, props.chapterId, request, current.signal)
    if (current.signal.aborted) return
    if (!matches(value, request)) throw Error('Review request mismatch')
    blocked.value = false
    manuscript.value = value
    if (value.review) {
      remember()
      message.value = '已按原请求找回独立审读。'
    } else {
      message.value = request.stage === 'prepared'
        ? '已找回原审读编号，可在同一版本重新填写意见。'
        : '原审读请求待核，请继续查询原编号。'
    }
  } catch {
    if (!current.signal.aborted) {
      blocked.value = true
      message.value = '原审读请求待核，授权或版本可能已变化。'
    }
  } finally {
    if (!current.signal.aborted) busy.value = false
  }
}

function prepare() {
  const version = manuscript.value?.version
  if (!version || marker.value || blocked.value) return
  try {
    remember({ ...bindAuthorVersion(version), requestId: crypto.randomUUID(), stage: 'prepared' })
    message.value = '已保留此版本的审读编号。'
  } catch {
    message.value = '无法保留审读编号，请检查浏览器存储。'
  }
}

async function submit() {
  const current = lifetime
  const version = manuscript.value?.version
  if (!current || !version || busy.value || blocked.value || marker.value?.stage === 'sent' || manuscript.value?.review ||
    Object.values(notes.value).some(note => !note.trim())) return
  const binding = bindAuthorVersion(version)
  if (marker.value && !matches(manuscript.value!, marker.value)) return
  const request = { ...binding, requestId: marker.value?.requestId ?? crypto.randomUUID(), stage: 'sent' } as const
  const body: SubmitAuthorReview = { ...binding, requestId: request.requestId, decision: decision.value, notes: { ...notes.value } }
  try {
    remember(request)
  } catch {
    message.value = '无法保留审读编号，请检查浏览器存储。'
    return
  }
  busy.value = true
  message.value = ''
  try {
    const value = await submitIndependentReview(props.projectId, props.chapterId, body, current.signal)
    if (current.signal.aborted) return
    if (value.review?.requestId !== body.requestId || value.review.versionId !== body.versionId ||
      value.review.contentSha256 !== body.contentSha256 || value.review.basisSha256 !== body.basisSha256)
      throw Error('Independent review acknowledgement mismatch')
    manuscript.value = value
    remember()
    message.value = '审读已提交'
  } catch (error) {
    if (current.signal.aborted) return
    const status = isAxiosError(error) ? error.response?.status : undefined
    if (status && [400, 401, 403, 404, 409].includes(status)) {
      message.value = '提交被拒绝，请按原编号核对授权与当前版本。'
    } else {
      message.value = '提交尚未确认，请按原编号查询。'
    }
  } finally {
    if (!current.signal.aborted) busy.value = false
  }
}
</script>

<template>
  <main class="review-page">
    <AppCard role="region" aria-label="协作稿独立审读" class="review-content">
      <h1>协作稿独立审读</h1>
      <p v-if="busy && !manuscript" role="status">正在读取协作稿</p>
      <p v-if="!busy && manuscript && !manuscript.version">作者尚未保存协作稿。</p>
      <template v-if="manuscript?.version">
        <p>第 {{ manuscript.version.revision }} 版 · {{ manuscript.version.origin === 'author' ? '作者撰写' : '作者确认的 Agent 协作' }}</p>
        <article class="review-text">{{ manuscript.version.content }}</article>
        <template v-if="manuscript.review">
          <p>{{ manuscript.review.decision === 'passed' ? '独立审读通过' : '独立审读建议修订' }}</p>
          <dl>
            <template v-for="(label, field) in reviewCriteria" :key="field">
              <dt>{{ label }}</dt>
              <dd>{{ manuscript.review.notes[field] }}</dd>
            </template>
          </dl>
        </template>
        <form v-else @submit.prevent="submit">
          <label v-for="(label, field) in reviewCriteria" :key="field">
            {{ label }}
            <textarea v-model="notes[field]" required maxlength="1000" rows="2" :disabled="busy || blocked || marker?.stage === 'sent'"></textarea>
          </label>
          <label for="independent-review-decision">审读结论</label>
          <select id="independent-review-decision" v-model="decision" :disabled="busy || blocked || marker?.stage === 'sent'">
            <option value="needs-revision">建议修订</option>
            <option value="passed">通过</option>
          </select>
          <AppButton v-if="!marker" type="button" variant="secondary" :disabled="busy" @click="prepare">保留审读编号</AppButton>
          <AppButton type="submit" :loading="busy" :disabled="blocked || marker?.stage === 'sent'">提交独立审读</AppButton>
        </form>
      </template>
      <AppButton v-if="marker" type="button" :disabled="busy" variant="secondary" @click="recover()">查询原审读请求</AppButton>
      <p v-if="message" role="status">{{ message }}</p>
    </AppCard>
    <RouterLink to="/projects">返回项目列表</RouterLink>
  </main>
</template>

<style scoped>
.review-page { display: grid; gap: 1rem; max-width: 48rem; margin: 2rem auto; padding: 0 1rem; }
.review-content, .review-content form, .review-content label { display: grid; gap: 0.75rem; }
.review-content textarea, .review-content select {
  width: 100%;
  box-sizing: border-box;
  padding: 0.625rem;
  font: inherit;
  color: inherit;
}
.review-content textarea { resize: vertical; }
.review-text, .review-content dd { white-space: pre-wrap; overflow-wrap: anywhere; }
.review-text { background: var(--color-bg-elevated); padding: 1rem; border-radius: 0.5rem; }
.review-content dl { display: grid; grid-template-columns: max-content 1fr; gap: 0.375rem 0.75rem; }
.review-content dd { margin: 0; }
</style>
