<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { createDraftRecoveryAttempt, getDraftRecoveryAttempt, type ChapterDraftTask } from '@/api/chapters'
import { attemptKey, parseRecoveryMarker, submitRecoveryOnce, validRecoveryId, type AttemptMarker } from './recoveryAttemptLatch'

const props = defineProps<{
  owner: string
  project: string
  chapter: string
  failedTask?: string
  basis?: number
  enabled: boolean
}>()
const emit = defineEmits<{ guarded: [value: boolean]; completed: [] }>()
const key = computed(() => attemptKey(props.owner, props.project, props.chapter))
const eligible = computed(() => !!key.value && validRecoveryId(props.failedTask) &&
  typeof props.basis === 'number' && Number.isInteger(props.basis) && props.basis > 0 && props.basis <= 0xffffffff)
const marker = ref<AttemptMarker>()
const guarded = ref(false)
const task = ref<ChapterDraftTask>()
const instruction = ref('')
const confirmed = ref(false)
const editing = ref(false)
const busy = ref(false)
const checking = ref(false)
const unsupported = ref(false)
const status = ref<'unknown' | 'corrupt' | 'unavailable' | null>(null)
let epoch = 0
let notified = ''
const LIMIT = 900
watch(guarded, x => emit('guarded', x), { flush: 'sync' })

function reread(preserve = true) {
  const current = key.value
  if (!current) { marker.value = undefined; guarded.value = false; return }
  if (!preserve) { marker.value = undefined; guarded.value = false }
  try {
    const raw = localStorage.getItem(current)
    if (raw !== null) { guarded.value = true; marker.value = parseRecoveryMarker(raw) }
  } catch {
    // No trustworthy persistent store; never permit a private submission.
    guarded.value ||= eligible.value
    if (guarded.value) status.value = 'corrupt'
  }
}

function showReply(reply: ChapterDraftTask, m: AttemptMarker, cid: string) {
  if (!reply || !validRecoveryId(reply.id) || reply.chapterId?.toLowerCase() !== cid.toLowerCase() ||
    reply.requestId?.toLowerCase() !== m.requestId.toLowerCase() ||
    reply.id.toLowerCase() === m.failedTaskId.toLowerCase())
    throw new Error('recovery receipt mismatch')
  task.value = reply
  status.value = null
  if (reply.status === 'Completed') {
    const state = `${reply.id}:${reply.postProcessingPending}`
    if (notified !== state) { notified = state; emit('completed') }
  }
}

async function queryOriginalAttempt() {
  const m = marker.value
  if (!m || checking.value) return
  const e = epoch, pid = props.project, cid = props.chapter
  checking.value = true
  try {
    const reply = await getDraftRecoveryAttempt(pid, cid, m.requestId)
    if (e === epoch) showReply(reply, m, cid)
  } catch {
    // 404 and transport errors alike do not prove that the POST failed to reach the server.
    if (e === epoch) status.value = 'unknown'
  } finally { if (e === epoch) checking.value = false }
}

function storageChanged(ev: StorageEvent) {
  if (!key.value || (ev.key !== key.value && ev.key !== null)) return
  reread()
  if (marker.value) { editing.value = false; void queryOriginalAttempt() }
}

watch(key, () => {
  ++epoch
  status.value = null
  task.value = undefined
  notified = ''
  checking.value = busy.value = editing.value = confirmed.value = false
  instruction.value = ''
  reread(false)
  if (marker.value) void queryOriginalAttempt()
}, { immediate: true, flush: 'sync' })

onMounted(() => {
  unsupported.value = !navigator.locks || typeof globalThis.crypto?.randomUUID !== 'function'
  window.addEventListener('storage', storageChanged)
})
onUnmounted(() => { ++epoch; window.removeEventListener('storage', storageChanged) })

async function confirmSubmit() {
  const k = key.value, id = props.failedTask, version = props.basis, locks = navigator.locks
  const correction = instruction.value.trim()
  if (!k || !eligible.value || !props.enabled || busy.value || guarded.value || !confirmed.value ||
    !locks || !id || !version || !correction || correction.length > LIMIT || unsupported.value) return
  const pid = props.project, cid = props.chapter, e = epoch
  const m: AttemptMarker = { requestId: crypto.randomUUID(), failedTaskId: id, version }
  busy.value = true
  try {
    const reply = await submitRecoveryOnce(k, (name, callback) => locks.request(name, callback), localStorage,
      () => e === epoch && k === key.value && eligible.value && props.enabled && props.failedTask === id && props.basis === version,
      m, async () => {
        guarded.value = true
        marker.value = m
        editing.value = false
        instruction.value = ''
        confirmed.value = false
        return createDraftRecoveryAttempt(pid, cid, {
          requestId: m.requestId, expectedFailedTaskId: id, expectedChapterVersion: version, instruction: correction,
        })
      })
    if (e !== epoch) return
    if (reply.existing) { reread(); void queryOriginalAttempt() }
    else showReply(reply.value, m, cid)
  } catch {
    if (e !== epoch) return
    reread()
    if (marker.value) { status.value = 'unknown'; void queryOriginalAttempt() }
    else if (!guarded.value) status.value = 'unavailable'
  } finally { if (e === epoch) busy.value = false }
}
</script>

<template>
  <section v-if="eligible || guarded" class="reference-panel" aria-label="本章恢复任务">
    <p v-if="eligible && !guarded">原失败任务 <code>{{ failedTask }}</code> 将保留。这会从本章更正规划发起一次独立的新任务。</p>
    <button
      v-if="eligible && !guarded && !editing"
      type="button"
      :disabled="!enabled || unsupported || busy"
      @click="editing = true"
    >修订后重新生成</button>
    <p v-if="eligible && unsupported && !guarded" role="status">当前浏览器不能安全地跨标签锁定一次提交。</p>
    <form v-if="eligible && editing && !guarded" @submit.prevent="confirmSubmit">
      <label>本章更正 <textarea v-model="instruction" :maxlength="LIMIT" rows="3" required /></label>
      <label><input v-model="confirmed" type="checkbox" /> 确认保留原失败任务，只提交这一次更正。</label>
      <button type="button" :disabled="busy" @click="editing = false; confirmed = false">取消</button>
      <button type="submit" :disabled="!enabled || busy || !confirmed || !instruction.trim()">确认重新生成一次</button>
    </form>
    <p v-if="status === 'unavailable'" role="status">本地安全标记未能准备，未获得可用回执。</p>
    <p v-if="status === 'corrupt'" role="status">本地请求标记无法核实，不能重新提交。</p>
    <div v-if="marker" aria-live="polite">
      <p>更正请求 <code>{{ marker.requestId }}</code> · 原任务 <code>{{ marker.failedTaskId }}</code></p>
      <p v-if="task">新任务 <code>{{ task.id }}</code>：{{ task.status === 'Completed' ? (task.postProcessingPending ? '后处理进行中' : '已完成，请核查草稿') : task.status === 'Failed' ? '未通过' : '处理中' }}</p>
      <p v-if="status === 'unknown' || (!task && !checking)">提交结果待核，只能查询这次请求，不要重新提交。</p>
      <button type="button" :disabled="checking || busy" @click="queryOriginalAttempt">查询该请求</button>
    </div>
  </section>
</template>
