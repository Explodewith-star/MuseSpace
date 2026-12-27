<script setup lang="ts">
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import {
  matchNativeDraft, nativeCanStart, nativeMarkerKey, nativeReadbackNeedsRefresh, readNativeMarker, sameNativePage, sameNativePin, submitNativeOnce,
  validNativeUuid, type NativeDraft, type NativePage, type NativePin,
} from '@/api/first-case-native-draft-contract'
import { readFirstCaseNativeDraft, readFirstCaseNativeRequest, submitFirstCaseNativeDraft,
  type NativeRequestStatus } from '@/api/first-case-native-draft'
import FirstCaseSyntheticRetryPanel from './FirstCaseSyntheticRetryPanel.vue'

const props = defineProps<{ readPage: () => NativePage | undefined; identityConfirmed: boolean; roleEvidence?: boolean }>()
const emit = defineEmits<{ settled: [taskId: string]; adoptable: [candidate: { taskId: string; chapterVersion: number } | null]; refreshPage: [] }>()
const page = computed(props.readPage)
const result = shallowRef<NativeDraft>()
const frozen = shallowRef<NativePin>()
const phase = ref<'loading' | 'submitting' | 'held' | 'loaded' | 'refreshRequired'>('loading')
const blocked = ref(false)
const historyId = ref('')
const history = shallowRef<NativeRequestStatus>()
const historyError = ref(false)
let historyRead: AbortController | undefined
let alive = true
let generation = 0
let timer: ReturnType<typeof setTimeout> | undefined
let controller: AbortController | undefined
let lastSettled: string | undefined
const canStart = computed(() => props.identityConfirmed && phase.value === 'loaded' && nativeCanStart(result.value, blocked.value))
function current(bound: NativePage, mine: number) {
  const now = props.readPage()
  return alive && mine === generation && !!now && sameNativePage(now, bound)
}
function stopReads() {
  controller?.abort()
  if (timer) clearTimeout(timer)
  timer = undefined
}
function readLatch(bound: NativePage) {
  const saved = readNativeMarker(localStorage, nativeMarkerKey(bound))
  blocked.value = blocked.value || saved.blocked || !navigator.locks
  if (saved.pin) {
    if (frozen.value && !sameNativePin(frozen.value, saved.pin)) throw Error('native marker changed')
    frozen.value = saved.pin
  }
}
function applyLoaded(bound: NativePage, mine: number, value: unknown, pin?: NativePin) {
  if (!current(bound, mine)) return
  const next = matchNativeDraft(value, bound, pin)
  if (!next) {
    phase.value = nativeReadbackNeedsRefresh(value, bound, pin) ? 'refreshRequired' : 'held'
    return
  }
  if (next.state === 'ready' && blocked.value) { phase.value = 'held'; return }
  result.value = next
  // Once a task is pending or has progressed, scope discovery must never be used instead of the known request.
  if (next.pin && next.state !== 'ready' && next.state !== 'notReady') frozen.value = next.pin
  phase.value = 'loaded'
  emit('adoptable', next.state === 'candidateReady' && next.pin ? { taskId: next.pin.taskId, chapterVersion: next.currentChapterVersion } : null)
  if (next.pin && (next.state === 'candidateReady' || next.state === 'published')) {
    const key = next.pin.taskId + ':' + next.state
    if (lastSettled !== key) {
      lastSettled = key
      emit('settled', next.pin.taskId)
    }
  }
  if (next.pin && (next.state === 'pending' || next.state === 'running'))
    timer = setTimeout(() => void load(bound, mine), 2500)
}
async function load(bound: NativePage, mine: number) {
  if (!current(bound, mine)) return
  stopReads()
  const pin = frozen.value
  controller = new AbortController()
  phase.value = 'loading'
  emit('adoptable', null)
  try {
    const value = await readFirstCaseNativeDraft(bound, pin?.requestId, controller.signal)
    if (!current(bound, mine)) return
    readLatch(bound)
    // If another browser tab has submitted since discovery began, require its exact persisted receipt.
    if (frozen.value && !pin) {
      if (matchNativeDraft(value, bound, frozen.value)?.state === 'ready') { phase.value = 'held'; return }
      void load(bound, mine)
      return
    }
    applyLoaded(bound, mine, value, pin)
  } catch { if (current(bound, mine)) phase.value = 'held' }
}
watch(page, bound => {
  const mine = ++generation
  stopReads()
  historyRead?.abort()
  historyId.value = ''
  history.value = undefined
  historyError.value = false
  result.value = undefined
  frozen.value = undefined
  blocked.value = false
  emit('adoptable', null)
  phase.value = 'loading'
  if (!bound) return
  try { readLatch(bound) } catch { blocked.value = true }
  void load(bound, mine)
}, { immediate: true, flush: 'sync' })
onBeforeUnmount(() => { alive = false; generation++; stopReads(); historyRead?.abort(); emit('adoptable', null) })
async function checkHistory() {
  const bound = page.value
  const id = historyId.value.trim().toLowerCase()
  if (!bound || !validNativeUuid(id)) return
  historyRead?.abort()
  const read = new AbortController()
  historyRead = read
  history.value = undefined
  historyError.value = false
  try {
    const matched = await readFirstCaseNativeRequest(bound, id, read.signal)
    if (!read.signal.aborted) history.value = matched
  } catch {
    if (!read.signal.aborted) historyError.value = true
  }
}
const historyLabels: Record<NativeRequestStatus['outcome'], string> = {
  inFlight: '原任务仍在处理',
  consumptionPending: '已收到写手回执，消费待核',
  recoverable: '原候选稿可在本章找回',
  published: '原任务的草稿已采用',
  notSent: '原任务已确认未派发',
  unconfirmed: '原任务结果待核',
}
async function start() {
  const bound = page.value
  const permit = result.value?.pin
  if (!bound || !permit || !canStart.value || !current(bound, generation) || !navigator.locks) return
  const mine = ++generation
  stopReads()
  frozen.value = permit
  blocked.value = true
  phase.value = 'submitting'
  emit('adoptable', null)
  try {
    await submitNativeOnce(bound, permit, (key, body) => navigator.locks.request(key, body),
      localStorage, () => current(bound, mine), async body => {
        const value = await submitFirstCaseNativeDraft(bound, body)
        // Even a valid HTTP 202 may not establish the next state: verify the exact pin and read it back.
        if (!matchNativeDraft(value, bound, permit)) throw Error('native receipt mismatch')
        return value
      })
  } catch { /* ambiguous: only query the original request; never submit again */ }
  if (current(bound, mine)) {
    try { readLatch(bound) } catch { blocked.value = true }
    blocked.value = true
    await load(bound, mine)
  }
}
function checkOriginal() {
  const bound = page.value
  if (!bound || phase.value === 'submitting' || phase.value === 'loading') return
  void load(bound, ++generation)
}
const labels: Record<NativeDraft['state'], string> = {
  notReady: '首案授权或当前章材料尚未就绪，不能提交。', ready: '本章批准版本已就绪，可生成一次。',
  pending: '已保留原任务，等待执行。', running: '原任务正在执行。',
  candidateReady: '候选稿已就绪，请在本页草稿和评审区核对，决定是否采用。',
  held: '原任务待核，不要再次提交。', published: '本章已采用，下一章需重新核对批准材料和前稿。',
  draftSaved: '合成草稿已保存。',
}
</script>

<template>
  <aside class="native-draft-panel" aria-label="首案本章生成（Dot）">
    <h2>首案本章生成（Dot）</h2>
    <p>使用本轮批准的章节材料和本轮已采用前章，生成一次完整候选草稿，经过评审后方可采用为定稿。</p>
    <p v-if="!identityConfirmed">{{ roleEvidence
      ? '请先以本章独立配置授权明确确认角色 ID 与动作清单；确认清单不等于首案写手授权。'
      : '请先明确确认本章身份和动作清单（允许确认空清单）。' }}</p>
    <button type="button" :disabled="!canStart" @click="start">生成首案本章（Dot）</button>
    <button type="button" :disabled="phase === 'loading' || phase === 'submitting'" @click="checkOriginal">
      {{ frozen ? '重查原任务' : '核对本章授权' }}
    </button>
    <button v-if="phase === 'refreshRequired' || phase === 'held'" type="button" @click="emit('refreshPage')">刷新本章</button>
    <p role="status" v-if="phase === 'loading'">正在核查本章原任务或授权。</p>
    <p role="status" v-else-if="phase === 'submitting'">正在提交本轮唯一任务。</p>
    <p role="status" v-else-if="phase === 'refreshRequired'">本章页面版本与服务端当前版本不同，不能生成或采用。请先刷新本章，再核对原任务。</p>
    <p role="status" v-else-if="phase === 'held'">当前任务或授权无法确认。只重查原任务，不要改点普通生成、再次提交或只生成首稿。</p>
    <p role="status" v-else-if="result">{{ labels[result.state] }}</p>
    <p v-if="result?.state === 'held' && result.receiptState === 'consumptionPending'">已收到写手回执，消费待核。请核对原任务。</p>
    <p v-else-if="result?.state === 'held' && result.receiptState === 'received'">原始回执已保存。请核对原任务，候选仍需完成审批检查。</p>
    <p v-else-if="result?.state === 'held' && result.receiptState === 'expired'">原任务已超过接收时限。</p>
    <p v-if="result?.state === 'held' && result.costState === 'unknown'">费用仍待核，请以原任务的记录为准。</p>
    <dl v-if="frozen || result?.pin" class="native-pin">
      <dt>请求编号</dt><dd>{{ (frozen || result?.pin)?.requestId }}</dd>
      <dt>任务编号</dt><dd>{{ (frozen || result?.pin)?.taskId }}</dd>
      <dt>批准章版本</dt><dd>{{ (frozen || result?.pin)?.approvedChapterVersion }}</dd>
    </dl>
    <form @submit.prevent="checkHistory">
      <label>历史请求编号 <input v-model="historyId" autocomplete="off" /></label>
      <button type="submit" :disabled="!validNativeUuid(historyId.trim().toLowerCase())">查询历史请求</button>
    </form>
    <p v-if="historyError" role="status">未能核对这个请求编号。</p>
    <dl v-if="history" class="native-pin" aria-label="历史请求结果">
      <dt>历史请求编号</dt><dd>{{ history.requestId }}</dd>
      <dt>历史任务编号</dt><dd>{{ history.taskId }}</dd>
      <dt>原任务结果</dt><dd>{{ historyLabels[history.outcome] }}</dd>
      <dt>费用</dt><dd>{{ history.feeState === 'noCharge' ? '确认未产生本次派发费用' : '费用待核' }}</dd>
      <dt>新尝试资格</dt><dd>{{ history.qualification === 'approvalRequired' ? '仍需独立批准新请求和费用' : '当前不可新建请求' }}</dd>
    </dl>
    <FirstCaseSyntheticRetryPanel v-if="page && result?.syntheticRetryAvailable"
      :page="page" :identity-confirmed="identityConfirmed" />
  </aside>
</template>

<style scoped>
.native-draft-panel { padding: 12px; margin-bottom: 12px; border: 1px solid var(--color-border); border-radius: 8px; }
.native-draft-panel button { margin-inline-end: 8px; }
.native-pin dd { overflow-wrap: anywhere; margin: 0 0 4px; }
</style>
