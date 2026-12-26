<script setup lang="ts">
import { isAxiosError } from 'axios'
import { onMounted, onUnmounted, ref } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCard from '@/components/base/AppCard.vue'
import {
  readAuthorManuscript, saveAuthorManuscript,
  type AuthorManuscript, type ManuscriptOrigin, type SaveAuthorManuscript,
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
  if (busy.value || !manuscript.value || !content.value.trim()) return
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
</script>

<template>
  <AppCard v-if="manuscript" role="region" aria-label="作者协作稿" class="author-manuscript">
    <h2>作者协作稿</h2>
    <p v-if="manuscript.version">第 {{ manuscript.version.revision }} 版</p>
    <label>
      创作来源
      <select v-model="origin" :disabled="busy || !!pending">
        <option value="author">作者撰写</option>
        <option value="agent-assisted">作者确认的 Agent 协作</option>
      </select>
    </label>
    <label>
      协作稿正文
      <textarea v-model="content" rows="9" :disabled="busy || !!pending"></textarea>
    </label>
    <div>
      <AppButton :disabled="busy || !content.trim()" @click="save">
        {{ pending ? '重试保存' : manuscript.version ? '保存修订' : '保存协作稿' }}
      </AppButton>
    </div>
    <p v-if="message" role="status">{{ message }}</p>
  </AppCard>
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
</style>
