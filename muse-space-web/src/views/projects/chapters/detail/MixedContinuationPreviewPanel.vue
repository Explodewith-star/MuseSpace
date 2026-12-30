<script setup lang="ts">
import { onMounted, onUnmounted, ref } from 'vue'
import { isAxiosError } from 'axios'
import AppCard from '@/components/base/AppCard.vue'
import { readMixedContinuationPreview, type MixedContinuationPreview } from '@/api/mixed-continuation-preview'

const props = defineProps<{ projectId: string; chapterId: string }>()
const request = new AbortController()
const preview = ref<MixedContinuationPreview>()
const held = ref(false)

onMounted(async () => {
  try {
    const value = await readMixedContinuationPreview(props.projectId, props.chapterId, request.signal)
    if (!request.signal.aborted) preview.value = value
  } catch (error) {
    if (!request.signal.aborted && isAxiosError(error)) held.value = error.response?.status === 409
  }
})
onUnmounted(() => request.abort())
</script>

<template>
  <AppCard v-if="preview || held" role="region" aria-label="第三章承接预检">
    <h2>第三章承接预检</h2>
    <p v-if="held" role="status">当前前稿选择、授权或版本待核。</p>
    <template v-else-if="preview?.writerPreflight.fitsBudget">
      <p>前稿与写手输入已核验。</p>
      <ul>
        <li>第一章 · 受保护生成稿</li>
        <li>第二章 · 作者已采用的协作稿</li>
      </ul>
    </template>
  </AppCard>
</template>
