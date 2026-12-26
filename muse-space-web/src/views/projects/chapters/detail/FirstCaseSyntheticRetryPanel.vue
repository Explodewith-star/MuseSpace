<script setup lang="ts">
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { readFirstCaseSyntheticRetry, submitFirstCaseNativeDraft } from '@/api/first-case-native-draft'
import {
  matchNativeDraft, nativeMarkerKey, readNativeMarker, sameNativePage, submitNativeOnce,
  type NativeDraft, type NativePage,
} from '@/api/first-case-native-draft-contract'

const props = defineProps<{ page: NativePage; identityConfirmed: boolean }>()
const status = shallowRef<NativeDraft>()
const rememberedRequest = ref<string>()
const busy = ref(false)
const blocked = ref(true)
const storageKey = (page: NativePage) => nativeMarkerKey(page) + '.synthetic-retry'
let read: AbortController | undefined
let timer: ReturnType<typeof setTimeout> | undefined
let epoch = 0
const current = (page: NativePage, version: number) => version === epoch && sameNativePage(page, props.page)
const ready = computed(() => props.identityConfirmed && !busy.value && !blocked.value && status.value?.state === 'ready')

function cancelReads() {
  read?.abort()
  if (timer) clearTimeout(timer)
}
async function refresh() {
  const page = props.page
  const version = ++epoch
  cancelReads()
  read = new AbortController()
  busy.value = true
  try {
    const marker = readNativeMarker(localStorage, storageKey(page))
    rememberedRequest.value = marker.pin?.requestId
    blocked.value = marker.blocked || !navigator.locks
    if (marker.blocked && !marker.pin) { status.value = undefined; return }
    const response = await readFirstCaseSyntheticRetry(page, marker.pin?.requestId, read.signal)
    if (!current(page, version)) return
    status.value = matchNativeDraft(response, page, marker.pin)
    if (status.value?.state === 'pending' || status.value?.state === 'running')
      timer = setTimeout(() => void refresh(), 2500)
  } catch {
    if (current(page, version)) status.value = undefined
  } finally {
    if (current(page, version)) busy.value = false
  }
}
async function start() {
  const page = props.page
  const pin = status.value?.pin
  if (!ready.value || !pin || !navigator.locks) return
  const version = ++epoch
  cancelReads()
  busy.value = true
  blocked.value = true
  try {
    await submitNativeOnce(page, pin, (key, body) => navigator.locks.request(key, body), localStorage,
      () => current(page, version), body => submitFirstCaseNativeDraft(page, body, true), storageKey(page))
  } catch { /* Read the same request when submission was interrupted. */ }
  if (current(page, version)) await refresh()
}
watch(() => props.page, () => { status.value = undefined; rememberedRequest.value = undefined; void refresh() }, { immediate: true })
onBeforeUnmount(() => { ++epoch; cancelReads() })
const text = computed(() => {
  switch (status.value?.state) {
    case 'ready': return '本次合成尝试已独立批准。'
    case 'pending': return '合成任务已入队。'
    case 'running': return '合成任务正在执行。'
    case 'draftSaved': return '合成草稿已保存，刷新本章可读回正文。'
    default: return '合成尝试待核，请查询同一编号。'
  }
})
</script>

<template>
  <section aria-label="首案合成新尝试">
    <h3>首案合成新尝试</h3>
    <p role="status">{{ text }}</p>
    <p v-if="rememberedRequest || status?.pin">请求编号 {{ rememberedRequest || status?.pin?.requestId }}</p>
    <button type="button" :disabled="!ready" @click="start">提交合成新尝试</button>
    <button type="button" :disabled="busy" @click="refresh">查询合成尝试</button>
  </section>
</template>
