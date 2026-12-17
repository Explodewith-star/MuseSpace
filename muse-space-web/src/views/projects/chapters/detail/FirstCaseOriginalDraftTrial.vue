<script setup lang="ts">
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import {
  preparedPageRequest, samePreparedPageRequest, type PreparedPageClues, type PreparedPageRequest,
} from '@/api/first-case-ch1-prepared-page'
import {
  lockOriginalDraftTrialOnce, matchOriginalDraftTrial, originalDraftTrialEnabled, originalDraftTrialWasLocked,
  readOriginalDraftTrial, readTrialOriginalDraft, submitOriginalDraftTrial, type OriginalDraftTrial,
} from '@/api/first-case-original-draft'

const props = defineProps<{ readClues: () => PreparedPageClues }>()
const page = computed(() => originalDraftTrialEnabled() ? preparedPageRequest(props.readClues()) : undefined)
const permit = shallowRef<OriginalDraftTrial>()
const original = ref<string>()
const phase = ref<'disabled' | 'loading' | 'ready' | 'submitting' | 'waiting' | 'held' | 'saved'>('disabled')
let generation = 0
let alive = true

function current(bound: PreparedPageRequest, mine: number) {
  // Re-evaluate the actual account on each action, including local token expiry.
  const now = originalDraftTrialEnabled() ? preparedPageRequest(props.readClues()) : undefined
  return alive && mine === generation && !!now && samePreparedPageRequest(now, bound)
}

async function load(bound: PreparedPageRequest, mine: number, frozen?: OriginalDraftTrial) {
  if (!current(bound, mine)) return
  phase.value = 'loading'
  original.value = undefined
  try {
    const value = await readOriginalDraftTrial(bound, frozen?.taskId)
    if (!current(bound, mine)) return
    const next = matchOriginalDraftTrial(value, bound, frozen)
    if (!next) {
      phase.value = frozen ? 'held' : 'disabled'
      return
    }
    permit.value = next
    if (next.state === 'saved') {
      const raw = await readTrialOriginalDraft(bound, next)
      if (!current(bound, mine)) return
      if (raw !== undefined) {
        original.value = raw
        phase.value = 'saved'
      } else phase.value = 'held'
    } else if (next.state === 'ready' && (frozen || originalDraftTrialWasLocked(next))) phase.value = 'held'
    else phase.value = next.state
  } catch {
    if (current(bound, mine)) phase.value = frozen || permit.value ? 'held' : 'disabled'
  }
}

watch(page, bound => {
  const mine = ++generation
  permit.value = undefined
  original.value = undefined
  phase.value = 'disabled'
  if (bound) void load(bound, mine)
}, { immediate: true, flush: 'sync' })

onBeforeUnmount(() => { alive = false; generation++ })

async function start() {
  const bound = page.value
  const selected = permit.value
  if (!bound || !selected || phase.value !== 'ready' || selected.state !== 'ready' || !current(bound, generation)) return
  const mine = ++generation
  if (!lockOriginalDraftTrialOnce(selected)) { phase.value = 'held'; return }
  phase.value = 'submitting'
  try {
    const received = await submitOriginalDraftTrial(bound, selected)
    // The acknowledged response cannot supply a different ID or publish the body.
    if (current(bound, mine) && !matchOriginalDraftTrial(received, bound, selected)) phase.value = 'held'
  } catch { if (current(bound, mine)) phase.value = 'held' }
  if (current(bound, mine)) await load(bound, mine, selected)
}

function checkOriginal() {
  const bound = page.value
  const selected = permit.value
  if (phase.value === 'loading' || phase.value === 'submitting' || !bound || !selected || !current(bound, generation)) return
  void load(bound, ++generation, selected)
}
</script>

<template>
  <aside class="original-draft-trial" aria-label="只生成首稿" v-if="page">
    <h2>只生成首稿</h2>
    <p>使用本章已批准的写作资料生成一次未评审初稿。不会覆盖章节正文，不会改走普通生成。</p>
    <button type="button" :disabled="phase !== 'ready'" @click="start">只生成首稿</button>
    <button v-if="permit && phase !== 'ready' && phase !== 'saved'" type="button"
      :disabled="phase === 'loading' || phase === 'submitting'" @click="checkOriginal">重查原任务</button>
    <p v-if="phase === 'disabled'" role="status">批准资料、专用模型或一次计量尚未确认，不能生成。</p>
    <p v-else-if="phase === 'loading' || phase === 'submitting' || phase === 'waiting'" role="status">正在核查原首稿任务。</p>
    <p v-else-if="phase === 'held'" role="status">原任务结果尚未确认。只重查原任务，不要再次提交。</p>
    <p v-else-if="phase === 'saved'" role="status">原任务初稿已保存，尚未评审。</p>
    <pre v-if="phase === 'saved' && original !== undefined">{{ original }}</pre>
  </aside>
</template>

<style scoped>
.original-draft-trial { padding: 12px; margin-bottom: 12px; border: 1px solid var(--color-border); border-radius: 8px; }
.original-draft-trial button { margin-inline-end: 8px; }
.original-draft-trial pre { white-space: pre-wrap; overflow-wrap: anywhere; }
</style>
