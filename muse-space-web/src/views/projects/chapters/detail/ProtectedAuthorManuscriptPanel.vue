<script setup lang="ts">
import { isAxiosError } from 'axios'
import { computed, onMounted, onUnmounted, ref } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCard from '@/components/base/AppCard.vue'
import AppConfirm from '@/components/base/AppConfirm.vue'
import {
  adoptAuthorManuscript, bindAuthorVersion, readAuthorManuscript, reviewCriteria, saveAuthorManuscript,
  type AdoptAuthorManuscript, type AuthorManuscript, type ManuscriptOrigin, type SaveAuthorManuscript,
} from '@/api/protected-author-manuscript'

const props = defineProps<{ projectId: string; chapterId: string }>()
const scope = { projectId: props.projectId, chapterId: props.chapterId }
const lifetime = new AbortController()
const manuscript = ref<AuthorManuscript | null>(null)
const content = ref('')
const origin = ref<ManuscriptOrigin>('author')
const busy = ref(false)
const message = ref('')
const pending = ref<SaveAuthorManuscript>()
const pendingAdoption = ref<AdoptAuthorManuscript>()
const confirmingAdoption = ref(false)
const editing = computed(() => content.value !== (manuscript.value?.version?.content ?? '') ||
  origin.value !== (manuscript.value?.version?.origin ?? 'author'))
const editorLocked = computed(() => busy.value || !!pending.value || !!pendingAdoption.value || !!manuscript.value?.adoption)

function setVersion(value: AuthorManuscript) {
  manuscript.value = value
  content.value = value.version?.content ?? ''
  origin.value = value.version?.origin ?? 'author'
}

onMounted(async () => {
  try {
    const value = await readAuthorManuscript(scope.projectId, scope.chapterId, lifetime.signal)
    if (!lifetime.signal.aborted) setVersion(value)
  } catch { /* The existing chapter page remains usable when this scoped panel is unavailable. */ }
})
onUnmounted(() => lifetime.abort())

async function save() {
  if (busy.value || !manuscript.value || !content.value.trim() ||
    pendingAdoption.value || manuscript.value.adoption) return
  const body = pending.value ?? {
    grantId: manuscript.value.grantId,
    requestId: crypto.randomUUID(),
    parentId: manuscript.value.version?.id ?? null,
    origin: origin.value,
    content: content.value,
  }
  pending.value = body
  busy.value = true
  message.value = ''
  try {
    const value = await saveAuthorManuscript(scope.projectId, scope.chapterId, body, lifetime.signal)
    if (lifetime.signal.aborted) return
    if (value.grantId !== body.grantId || value.version?.requestId !== body.requestId)
      throw Error('Author manuscript acknowledgement mismatch')
    setVersion(value)
    pending.value = undefined
    message.value = '协作稿已保存'
  } catch (error) {
    if (lifetime.signal.aborted) return
    const status = isAxiosError(error) ? error.response?.status : undefined
    if (status && status >= 400 && status < 500) {
      pending.value = undefined
      message.value = '保存被拒绝，请刷新核对当前授权或修订版本。'
    } else {
      message.value = '保存尚未确认，可重试同一次提交。'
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
  busy.value = true
  message.value = ''
  try {
    const value = await adoptAuthorManuscript(scope.projectId, scope.chapterId, body, lifetime.signal)
    if (lifetime.signal.aborted) return
    if (value.adoption?.requestId !== body.requestId || value.adoption.versionId !== body.versionId ||
      value.version?.id !== body.versionId || value.adoption.reviewId !== body.reviewId)
      throw Error('Author adoption acknowledgement mismatch')
    setVersion(value)
    pendingAdoption.value = undefined
    confirmingAdoption.value = false
    message.value = '协作稿已采用'
  } catch (error) {
    if (lifetime.signal.aborted) return
    const status = isAxiosError(error) ? error.response?.status : undefined
    confirmingAdoption.value = false
    if (status && [400, 401, 403, 404, 409].includes(status)) {
      pendingAdoption.value = undefined
      message.value = '采用被拒绝，请核对当前版本、审读和授权。'
    } else {
      message.value = '采用尚未确认，可重试同一次提交。'
    }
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
      <AppButton v-if="!manuscript.adoption" :disabled="busy || !!pendingAdoption || !content.trim()" @click="save">
        {{ pending ? '重试保存' : manuscript.version ? '保存修订' : '保存协作稿' }}
      </AppButton>
      <AppButton
        v-if="manuscript.version && !manuscript.adoption"
        variant="secondary"
        :disabled="busy || editing || !!pending || !!pendingAdoption"
        @click="refreshReview"
      >刷新审读</AppButton>
      <RouterLink
        v-if="manuscript.version && !manuscript.adoption"
        :to="{ name: 'ProtectedAuthorIndependentReview', params: scope }"
      >独立审读入口</RouterLink>
    </div>
    <template v-if="manuscript.version">
      <p v-if="manuscript.adoption">已采用第 {{ manuscript.version.revision }} 版</p>
      <p v-if="!manuscript.review">等待独立审读</p>
      <template v-else>
        <p>{{ manuscript.review.decision === 'passed' ? '独立审读通过' : '独立审读建议修订' }}</p>
        <dl class="author-review">
          <template v-for="(label, field) in reviewCriteria" :key="field">
            <dt>{{ label }}</dt>
            <dd>{{ manuscript.review.notes[field] }}</dd>
          </template>
        </dl>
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
