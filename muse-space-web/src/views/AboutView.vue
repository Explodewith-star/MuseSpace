<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'

function validRevision(value: unknown): string | null {
  return typeof value === 'string' && value.length === 40 && /^[a-f0-9]+$/i.test(value) && value !== '0'.repeat(40)
    ? value.toLowerCase()
    : null
}

const webRevision = validRevision(import.meta.env.VITE_BUILD_REVISION)
const apiRevision = ref<string | null>(null)
const pending = ref(false)
const failed = ref(false)
const status = computed(() => {
  if (pending.value) return '正在查询 API 版本'
  if (failed.value) return '无法获取 API 版本'
  if (!webRevision || !apiRevision.value) return '版本未知，无法判断是否一致'
  return webRevision === apiRevision.value ? 'Web 与 API 版本一致' : 'Web 与 API 版本不一致'
})

async function readApiVersion() {
  pending.value = true
  failed.value = false
  apiRevision.value = null
  try {
    const base = (import.meta.env.VITE_APP_BASE_API || '/api').replace(/\/$/, '')
    const response = await fetch(`${base}/version`, {
      cache: 'no-store',
      credentials: 'omit',
      signal: AbortSignal.timeout(5000),
    })
    if (!response.ok) throw new Error('Version unavailable')
    apiRevision.value = validRevision((await response.json())?.revision)
  } catch {
    failed.value = true
  } finally {
    pending.value = false
  }
}

onMounted(readApiVersion)
</script>

<template>
  <main class="mx-auto max-w-2xl p-6">
    <router-link to="/projects">返回项目</router-link>
    <h1 class="mt-6 text-2xl">关于 MuseSpace</h1>
    <dl class="my-4">
      <dt>Web 构建版本</dt>
      <dd><code class="break-all" data-testid="web-revision">{{ webRevision ?? '未知' }}</code></dd>
      <dt class="mt-2">API 构建版本</dt>
      <dd><code class="break-all" data-testid="api-revision">{{ apiRevision ?? '未知' }}</code></dd>
    </dl>
    <p role="status">{{ status }}</p>
    <button type="button" class="mt-4 rounded border px-3 py-1" :disabled="pending" @click="readApiVersion">
      重新查询 API 版本
    </button>
  </main>
</template>
