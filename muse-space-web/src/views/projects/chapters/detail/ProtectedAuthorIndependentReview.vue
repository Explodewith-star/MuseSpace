<script setup lang="ts">
import { isAxiosError } from 'axios'
import { ref, watch } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCard from '@/components/base/AppCard.vue'
import {
  bindAuthorVersion, readIndependentReview, reviewCriteria, submitIndependentReview,
  type AuthorManuscript, type ReviewDecision, type ReviewNotes, type SubmitAuthorReview,
} from '@/api/protected-author-manuscript'

const props = defineProps<{ projectId: string; chapterId: string }>()
const manuscript = ref<AuthorManuscript | null>(null)
const notes = ref<ReviewNotes>(blankNotes())
const decision = ref<ReviewDecision>('needs-revision')
const pending = ref<SubmitAuthorReview>()
const busy = ref(false)
const message = ref('')
let lifetime: AbortController | undefined

function blankNotes(): ReviewNotes {
  return { characters: '', causality: '', priorContext: '', suspense: '', language: '', readingInterest: '', revisionBasis: '' }
}

watch(() => [props.projectId, props.chapterId], async (_, __, cleanup) => {
  const current = new AbortController()
  lifetime = current
  cleanup(() => current.abort())
  manuscript.value = null
  pending.value = undefined
  notes.value = blankNotes()
  decision.value = 'needs-revision'
  busy.value = true
  message.value = ''
  try {
    const value = await readIndependentReview(props.projectId, props.chapterId, current.signal)
    if (!current.signal.aborted) manuscript.value = value
  } catch {
    if (!current.signal.aborted) message.value = '当前账号无法读取此协作稿的独立审读。'
  } finally {
    if (!current.signal.aborted) busy.value = false
  }
}, { immediate: true })

async function submit() {
  const current = lifetime
  const version = manuscript.value?.version
  if (!current || !version || busy.value || manuscript.value?.review ||
    Object.values(notes.value).some(note => !note.trim())) return
  const body = pending.value ?? {
    ...bindAuthorVersion(version), requestId: crypto.randomUUID(), decision: decision.value, notes: { ...notes.value },
  }
  pending.value = body
  busy.value = true
  message.value = ''
  try {
    const value = await submitIndependentReview(props.projectId, props.chapterId, body, current.signal)
    if (current.signal.aborted) return
    if (value.review?.requestId !== body.requestId || value.review.versionId !== body.versionId ||
      value.review.contentSha256 !== body.contentSha256 || value.review.basisSha256 !== body.basisSha256)
      throw Error('Independent review acknowledgement mismatch')
    manuscript.value = value
    pending.value = undefined
    message.value = '审读已提交'
  } catch (error) {
    if (current.signal.aborted) return
    const status = isAxiosError(error) ? error.response?.status : undefined
    if (status && [400, 401, 403, 404, 409].includes(status)) {
      pending.value = undefined
      if (status !== 400) manuscript.value = null
      message.value = '提交被拒绝，请刷新核对授权与当前版本。'
    } else {
      message.value = '提交尚未确认，可重试同一次审读。'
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
            <textarea v-model="notes[field]" required maxlength="1000" rows="2" :disabled="busy || !!pending"></textarea>
          </label>
          <label for="independent-review-decision">审读结论</label>
          <select id="independent-review-decision" v-model="decision" :disabled="busy || !!pending">
            <option value="needs-revision">建议修订</option>
            <option value="passed">通过</option>
          </select>
          <AppButton type="submit" :loading="busy">{{ pending ? '重试审读' : '提交独立审读' }}</AppButton>
        </form>
      </template>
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
