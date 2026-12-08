<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppModal from '@/components/base/AppModal.vue'
import AppSelect from '@/components/base/AppSelect.vue'
import { exportProjectChapters } from '@/api/export'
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
const hasFinal = (chapter: ChapterResponse) => chapter.status === 3 && !!chapter.finalText?.trim()
const count = computed(() =>
  props.chapters.filter((chapter) => {
    if (customRange.value && (chapter.number < Number(from.value) || chapter.number > Number(to.value)))
      return false
    return hasFinal(chapter) || (includeDraft.value && !!(chapter.finalText?.trim() || chapter.draftText?.trim()))
  }).length,
)

watch([open, () => props.loading], ([isOpen, loading], [wasOpen]) => {
  if (!isOpen) return
  if (!wasOpen) {
    format.value = 'md'
    range.value = 'all'
  }
  if (loading) return

  const numbers = props.chapters.map((chapter) => chapter.number)
  from.value = numbers.length ? Math.min(...numbers) : 1
  to.value = numbers.length ? Math.max(...numbers) : 1
  includeDraft.value =
    !props.chapters.some(hasFinal) &&
    props.chapters.some((chapter) => !!(chapter.finalText?.trim() || chapter.draftText?.trim()))
})

async function download() {
  if (downloading.value || props.loading || !validRange.value || count.value === 0) return
  downloading.value = true
  try {
    await exportProjectChapters(props.projectId, {
      storyOutlineId: props.outlineId,
      chapterId: props.chapterId,
      format: format.value === 'txt' ? 'txt' : 'md',
      from: customRange.value ? Number(from.value) : undefined,
      to: customRange.value ? Number(to.value) : undefined,
      onlyFinal: !includeDraft.value,
      includeDraft: includeDraft.value,
    })
    open.value = false
    toast.success('已开始下载')
  } catch (err) {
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
        <template v-if="loading">正在加载章节…</template>
        <template v-else-if="!validRange">请填写有效的章号范围。</template>
        <template v-else-if="count > 0">本次将导出 {{ count }} 章。</template>
        <template v-else-if="!includeDraft && chapters.length > 0">没有可导出的定稿。可勾选上方选项包含未定稿正文。</template>
        <template v-else>所选范围还没有可导出的正文。</template>
      </p>
    </div>
    <template #footer>
      <AppButton variant="ghost" @click="open = false">取消</AppButton>
      <AppButton
        :loading="downloading"
        :disabled="loading || !validRange || count === 0"
        @click="download"
      >
        <i class="i-lucide-download" /> 下载
      </AppButton>
    </template>
  </AppModal>
</template>

<style scoped>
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
