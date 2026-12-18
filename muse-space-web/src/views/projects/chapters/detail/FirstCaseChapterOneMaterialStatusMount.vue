<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import FirstCaseChapterOneMaterialCard from './FirstCaseChapterOneMaterialCard.vue'
import { originalDraftTrialEnabled } from '@/api/first-case-original-draft'
import {
  bindPreparedCh1Page, chapterOneStatusEnabled, getFirstCaseChapterOneMaterialStatus, matchChapterOneMaterialStatus,
  sameProtectedCh1Page, type FirstCaseChapterOneMaterialStatus, type ProtectedCh1PageFrame,
} from '@/api/first-case-ch1-material-status'

// A future mount must pass a stable getter bound to the same owner-verified page frame as the view.
const props = defineProps<{ readFrame: () => ProtectedCh1PageFrame }>()
const version = originalDraftTrialEnabled() ? 3 : 2
const eligible = computed(() => chapterOneStatusEnabled() ? bindPreparedCh1Page(props.readFrame()) : undefined)
const status = ref<FirstCaseChapterOneMaterialStatus>()
const pending = ref(false)
const unavailable = ref(false)
let controller: AbortController | undefined
let request = 0
let mounted = true

function clear() {
  request++
  controller?.abort()
  controller = undefined
  status.value = undefined
  pending.value = false
  unavailable.value = false
}

watch(eligible, target => {
  clear()
  if (!target) return
  const currentRequest = request
  const current = new AbortController()
  controller = current
  pending.value = true
  const stillCurrent = () => mounted && request === currentRequest &&
    !!eligible.value && sameProtectedCh1Page(eligible.value, target)
  void (async () => {
    try {
      const result = await getFirstCaseChapterOneMaterialStatus(target, current.signal, version)
      if (!stillCurrent()) return
      status.value = matchChapterOneMaterialStatus(result, target, version)
      unavailable.value = !status.value
    } catch {
      if (stillCurrent()) unavailable.value = true
    } finally {
      if (stillCurrent()) {
        pending.value = false
        controller = undefined
      }
    }
  })()
}, { immediate: true, flush: 'sync' })

onBeforeUnmount(() => { mounted = false; clear() })
</script>

<template>
  <template v-if="eligible">
    <p v-if="pending" role="status">正在核对首章资料。</p>
    <FirstCaseChapterOneMaterialCard v-else-if="status" :status="status" />
    <section v-else-if="unavailable" aria-label="首案第 1 章资料（只读）">
      <h2>首案第 1 章资料（只读）</h2>
      <p role="status">没有可核实的资料状态。未显示之前的结果，也不会提交生成。</p>
    </section>
  </template>
</template>
