<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppModal from '@/components/base/AppModal.vue'
import AppSelect from '@/components/base/AppSelect.vue'
import { exportProjectChapters, previewChapterExport, type ChapterExportPreview, type ExportChaptersOptions } from '@/api/export'
import { useToast } from '@/composables/useToast'
import type { ChapterResponse } from '@/types/models'

const open = defineModel<boolean>({ required: true })
const props = defineProps<{
  projectId: string
  chapters: ChapterResponse[]
  outlineId?: string
  outlineName?: string
  chapterId?: string
  loading?: boolean
}>()

const toast = useToast()
const downloading = ref(false)
const format = ref('md')
const range = ref('all')
const from = ref<number | ''>(1)
const to = ref<number | ''>(1)
const includeDraft = ref(false)
const formatOptions = [
  { value: 'md', label: 'Markdown (.md)' },
  { value: 'txt', label: '纯文本 (.txt)' },
]
const rangeOptions = [
  { value: 'all', label: '全部章节' },
  { value: 'custom', label: '指定章号范围' },
]

const customRange = computed(() => !props.chapterId && range.value === 'custom')
const validRange = computed(
  () =>
    !customRange.value ||
    (typeof from.value === 'number' &&
      typeof to.value === 'number' &&
      Number.isInteger(from.value) &&
      Number.isInteger(to.value) &&
      from.value >= 1 &&
      to.value >= from.value),
)
const preview = ref<ChapterExportPreview>()
const previewLoading = ref(false)
const previewError = ref(false)
const refresh = ref(0)
const options = computed<ExportChaptersOptions>(() => ({
  storyOutlineId: props.outlineId,
  chapterId: props.chapterId,
  format: format.value === 'txt' ? 'txt' : 'md',
  from: customRange.value ? Number(from.value) : undefined,
  to: customRange.value ? Number(to.value) : undefined,
  onlyFinal: !includeDraft.value,
  includeDraft: includeDraft.value,
}))

watch(open, (isOpen) => {
  if (!isOpen) return
  format.value = 'md'
  range.value = 'all'
  includeDraft.value = false
  const numbers = props.chapters.map((chapter) => chapter.number)
  from.value = numbers.length ? Math.min(...numbers) : 1
  to.value = numbers.length ? Math.max(...numbers) : 1
})

watch([open, validRange, options, () => props.projectId, refresh], ([isOpen, valid, selected, projectId], _, onCleanup) => {
  preview.value = undefined
  previewError.value = false
  previewLoading.value = isOpen && valid
  if (!isOpen || !valid) return

  let current = true
  const timer = setTimeout(async () => {
    try {
      const result = await previewChapterExport(projectId, selected)
      if (current) preview.value = result
    } catch {
      if (current) previewError.value = true
    } finally {
      if (current) previewLoading.value = false
    }
  }, 180)
  onCleanup(() => {
    current = false
    clearTimeout(timer)
  })
})

async function download() {
  const snapshot = preview.value
  if (downloading.value || !validRange.value || !snapshot?.chapterCount) return
  downloading.value = true
  try {
    await exportProjectChapters(props.projectId, { ...options.value, previewVersion: snapshot.version })
    open.value = false
    toast.success('已开始下载')
  } catch (err) {
    refresh.value++
    toast.error(err instanceof Error ? err.message : '导出失败')
  } finally {
    downloading.value = false
  }
}
</script>

<template>
  <AppModal v-model="open" :title="chapterId ? '导出本章' : '导出章节'" width="480px">
    <div class="export-form">
      <p v-if="outlineName" class="export-hint">所属大纲 <strong>{{ outlineName }}</strong></p>
      <AppSelect v-model="format" label="文件格式" :options="formatOptions" :searchable="false" />
      <AppSelect
        v-if="!chapterId"
        v-model="range"
        label="章节范围"
        :options="rangeOptions"
        :searchable="false"
      />
      <div v-if="customRange" class="export-range">
        <label>起始章号 <input v-model.number="from" type="number" min="1" /></label>
        <label>结束章号 <input v-model.number="to" type="number" min="1" /></label>
      </div>
      <label class="export-checkbox">
        <input v-model="includeDraft" type="checkbox" />
        包含未定稿正文（草稿会标注）
      </label>
      <p class="export-hint" aria-live="polite">
        <template v-if="!validRange">请填写有效的章号范围。</template>
        <template v-else-if="previewLoading">正在核对导出范围…</template>
        <template v-else-if="previewError">无法加载预览。<button type="button" @click="refresh++">重试</button></template>
        <template v-else-if="preview">本次将导出 {{ preview.chapterCount }} / {{ preview.totalCount }} 章。</template>
      </p>
      <details v-if="preview?.skipped.length" open class="export-skipped">
        <summary>将跳过 {{ preview.skipped.length }} 章</summary>
        <ul>
          <li v-for="(chapter, index) in preview.skipped" :key="index">
            第 {{ chapter.number }} 章 {{ chapter.title }} · {{ chapter.reason }}
          </li>
        </ul>
      </details>
    </div>
    <template #footer>
      <AppButton variant="ghost" @click="open = false">取消</AppButton>
      <AppButton
        :loading="downloading"
        :disabled="previewLoading || !validRange || !preview?.chapterCount"
        @click="download"
      >
        <i class="i-lucide-download" /> 下载
      </AppButton>
    </template>
  </AppModal>
</template>

<style scoped>
.export-skipped {
  max-height: 10rem;
  overflow: auto;
  color: var(--color-text-secondary);
}

.export-form {
  display: grid;
  gap: 16px;
}

.export-range {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}

.export-range label {
  display: grid;
  gap: 4px;
  font-size: 13px;
}

.export-range input {
  width: 100%;
  padding: 7px 10px;
  border: 1px solid var(--color-border);
  border-radius: 6px;
  background: var(--color-bg-elevated);
  color: var(--color-text-primary);
}

.export-checkbox {
  display: flex;
  align-items: center;
  gap: 8px;
  cursor: pointer;
  font-size: 13px;
}

.export-hint {
  margin: 0;
  color: var(--color-text-muted);
  font-size: 13px;
}
</style>
