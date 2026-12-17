<script setup lang="ts">
import { computed, onBeforeUnmount, shallowRef, watch } from 'vue'
import { chapterOneStatusEnabled, type ProtectedCh1PageFrame } from '@/api/first-case-ch1-material-status'
import {
  frameFromPreparedPage, getPreparedChapterOnePage, preparedPageRequest, samePreparedPageRequest,
  type PreparedPageClues, type PreparedPageRequest,
} from '@/api/first-case-ch1-prepared-page'
import FirstCaseChapterOneMaterialStatusMount from './FirstCaseChapterOneMaterialStatusMount.vue'

const props = defineProps<{ readClues: () => PreparedPageClues }>()
const allowed = computed(() => chapterOneStatusEnabled() ? preparedPageRequest(props.readClues()) : undefined)
const resolved = shallowRef<{ bound: PreparedPageRequest, frame: ProtectedCh1PageFrame }>()
const proof = computed(() => {
  const current = allowed.value
  const result = resolved.value
  return current && result && samePreparedPageRequest(current, result.bound) ? result : undefined
})
let generation = 0
let pending: AbortController | undefined
let alive = true

function clearBridge() {
  generation++
  pending?.abort()
  pending = undefined
  resolved.value = undefined
}

watch(allowed, bound => {
  clearBridge()
  if (!bound) return
  const mine = generation
  const controller = new AbortController()
  pending = controller
  const stillActive = () => alive && mine === generation && !!allowed.value && samePreparedPageRequest(allowed.value, bound)
  void (async () => {
    try {
      const body = await getPreparedChapterOnePage(bound, controller.signal)
      if (!stillActive()) return
      const frame = frameFromPreparedPage(body, bound)
      if (frame) resolved.value = { bound, frame }
    } catch { /* No authoritative bridge, no first-case panel and no fallback. */ }
    finally { if (stillActive()) pending = undefined }
  })()
}, { immediate: true, flush: 'sync' })

onBeforeUnmount(() => { alive = false; clearBridge() })

// Use the same bridge snapshot for the actual visible panel header and downstream read.
// An old child calling after route invalidation gets an ineligible frame before Vue removes its view.
const inactive: ProtectedCh1PageFrame = {
  pageKey: 'invalidated', view: 'Other', projectId: '', outlineId: '', chapterId: '', chapterNumber: 0,
}
function readVerifiedFrame(): ProtectedCh1PageFrame {
  return proof.value?.frame ?? inactive
}
</script>

<template>
  <aside v-if="proof" class="prepared-ch1-status-panel" aria-label="首案资料版本核对（只读）">
    <p>本面板核对的是首案第 {{ proof.frame.chapterNumber }} 章，读取版本 {{ proof.frame.prepared?.chapterVersion }}。</p>
    <p>此版本标识不用于标记普通章节编辑区里的正文。</p>
    <FirstCaseChapterOneMaterialStatusMount :read-frame="readVerifiedFrame" />
  </aside>
</template>

<style scoped>
.prepared-ch1-status-panel {
  padding: 12px;
  margin-bottom: 12px;
  border: 1px solid var(--color-border);
  border-radius: 8px;
}
</style>
