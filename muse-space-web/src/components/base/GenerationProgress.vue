<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import type { ChapterDraftTask } from '@/api/chapters'

const props = defineProps<{ task: ChapterDraftTask }>()

const PHASES = [
  { key: 'context', label: '组装上下文', typicalSec: 15 },
  { key: 'model', label: '调用模型', typicalSec: 120 },
  { key: 'review', label: '评审', typicalSec: 30 },
  { key: 'commit', label: '落稿', typicalSec: 5 },
] as const

function phaseOf(stage?: string): number {
  if (!stage) return 0
  if (/LlmGenerate/i.test(stage)) return 1
  if (/Review|Judge|Validate|Repair|SummaryGround/i.test(stage)) return 2
  if (/Commit/i.test(stage)) return 3
  return 0
}

const now = ref(Date.now())
let timer: ReturnType<typeof setInterval> | undefined
onMounted(() => { timer = setInterval(() => { now.value = Date.now() }, 1000) })
onUnmounted(() => { if (timer) clearInterval(timer) })

const running = computed(() => props.task.status === 'Pending' || props.task.status === 'Running')
const currentPhase = computed(() =>
  props.task.status === 'Completed' ? 4 : phaseOf(props.task.stage))
const elapsedSec = computed(() => {
  if (props.task.durationMs != null) return Math.round(props.task.durationMs / 1000)
  const start = props.task.startedAt ?? props.task.createdAt
  return Math.max(0, Math.round((now.value - new Date(start).getTime()) / 1000))
})
const remainingSec = computed(() => {
  if (!running.value) return 0
  const totalTypical = PHASES.reduce((s, p) => s + p.typicalSec, 0)
  return Math.max(5, totalTypical - elapsedSec.value)
})
const percent = computed(() => {
  if (props.task.status === 'Completed') return 100
  if (props.task.status === 'Failed') return Math.min(95, currentPhase.value * 25)
  const base = currentPhase.value * 25
  const phaseTypical = PHASES[Math.min(currentPhase.value, 3)].typicalSec
  const inPhase = Math.min(20, (elapsedSec.value / Math.max(phaseTypical, 1)) * 20)
  return Math.min(97, Math.round(base + inPhase))
})
</script>

<template>
  <div class="gen-progress" role="status" aria-label="生成进度">
    <div class="gen-progress__phases">
      <template v-for="(p, i) in PHASES" :key="p.key">
        <span
          class="gen-progress__phase"
          :class="{
            'is-done': i < currentPhase,
            'is-current': i === currentPhase && running,
            'is-failed': i === currentPhase && task.status === 'Failed',
          }"
        >
          <i v-if="i < currentPhase" class="i-lucide-check" />
          <i v-else-if="i === currentPhase && running" class="i-lucide-loader-circle gen-progress__spin" />
          {{ p.label }}
        </span>
        <span v-if="i < PHASES.length - 1" class="gen-progress__arrow">→</span>
      </template>
    </div>
    <div class="gen-progress__bar">
      <div class="gen-progress__fill" :style="{ width: percent + '%' }" />
    </div>
    <p class="gen-progress__meta">
      已用 {{ elapsedSec }} 秒
      <template v-if="running"> · 预计还需约 {{ remainingSec }} 秒（模型调用最长约 170 秒，超时会自动给出中文失败原因）</template>
      <template v-else-if="task.status === 'Completed'"> · 生成完成</template>
      <template v-else-if="task.status === 'Failed'"> · 生成未完成，原因见下方</template>
    </p>
  </div>
</template>

<style scoped>
.gen-progress { margin: 8px 0; }
.gen-progress__phases { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; font-size: 13px; }
.gen-progress__phase { display: inline-flex; align-items: center; gap: 4px; padding: 2px 10px; border-radius: 999px; border: 1px solid var(--color-border); color: var(--color-text-muted); }
.gen-progress__phase.is-done { color: var(--color-success, #16a34a); border-color: var(--color-success, #16a34a); }
.gen-progress__phase.is-current { color: var(--color-primary); border-color: var(--color-primary); font-weight: 600; }
.gen-progress__phase.is-failed { color: var(--color-danger, #dc2626); border-color: var(--color-danger, #dc2626); }
.gen-progress__arrow { color: var(--color-text-muted); }
.gen-progress__spin { animation: gen-spin 1s linear infinite; }
@keyframes gen-spin { to { transform: rotate(360deg); } }
.gen-progress__bar { height: 6px; border-radius: 3px; background: var(--color-bg-elevated); margin-top: 8px; overflow: hidden; }
.gen-progress__fill { height: 100%; background: var(--color-primary); border-radius: 3px; transition: width 0.6s ease; }
.gen-progress__meta { font-size: 12px; color: var(--color-text-muted); margin: 6px 0 0; }
</style>
