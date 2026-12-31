<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppBadge from '@/components/base/AppBadge.vue'
import { updateStoryOutline } from '@/api/outlines'
import { useToast } from '@/composables/useToast'
import type { OutlineCaseDto, OutlineVolumeDto, StoryOutlineResponse } from '@/types/models'

interface ChapterLite {
  number: number
  status: number
  finalText?: string | null
  draftText?: string | null
}

const props = defineProps<{
  projectId: string
  outline: StoryOutlineResponse | null
  chapters: ChapterLite[]
}>()
const emit = defineEmits<{ updated: [outline: StoryOutlineResponse] }>()
const toast = useToast()

const editing = ref(false)
const saving = ref(false)
const draft = ref<OutlineVolumeDto[]>([])

const volumes = computed<OutlineVolumeDto[]>(() => props.outline?.volumes ?? [])
const hasStructure = computed(() => volumes.value.length > 0)

function clone(v: OutlineVolumeDto[]): OutlineVolumeDto[] {
  return JSON.parse(JSON.stringify(v)) as OutlineVolumeDto[]
}
watch(
  () => props.outline?.id,
  () => {
    editing.value = false
    draft.value = clone(volumes.value)
  },
)

function inRange(n: number, start?: number | null, end?: number | null) {
  if (start == null && end == null) return false
  return n >= (start ?? 1) && n <= (end ?? Number.MAX_SAFE_INTEGER)
}
function stats(start?: number | null, end?: number | null) {
  const list = props.chapters.filter((c) => inRange(c.number, start, end))
  const words = list.reduce(
    (s, c) => s + (c.finalText || c.draftText || '').replace(/\s/g, '').length,
    0,
  )
  return {
    count: list.length,
    finalized: list.filter((c) => c.status === 3).length,
    words,
  }
}
function rangeLabel(start?: number | null, end?: number | null) {
  if (start == null && end == null) return '未定章段'
  return `第 ${start ?? '?'}–${end ?? '?'} 章`
}

function startEdit() {
  draft.value = clone(volumes.value)
  if (!draft.value.length) addVolume()
  editing.value = true
}
function cancelEdit() {
  editing.value = false
  draft.value = clone(volumes.value)
}
function addVolume() {
  const last = draft.value[draft.value.length - 1]
  const start = last?.chapterEnd ? last.chapterEnd + 1 : 1
  draft.value.push({
    number: draft.value.length + 1,
    title: '',
    theme: '',
    chapterStart: start,
    chapterEnd: null,
    cases: [],
  })
}
function removeVolume(i: number) {
  draft.value.splice(i, 1)
  draft.value.forEach((v, idx) => (v.number = idx + 1))
}
function addCase(v: OutlineVolumeDto) {
  v.cases = v.cases ?? []
  const last = v.cases[v.cases.length - 1]
  const start = last?.chapterEnd ? last.chapterEnd + 1 : (v.chapterStart ?? 1)
  v.cases.push({ number: v.cases.length + 1, title: '', theme: '', chapterStart: start, chapterEnd: null })
}
function removeCase(v: OutlineVolumeDto, i: number) {
  v.cases?.splice(i, 1)
  v.cases?.forEach((c, idx) => (c.number = idx + 1))
}

function validate(): string | null {
  for (const v of draft.value) {
    if (!v.title.trim()) return `第 ${v.number} 卷标题不能为空`
    if (v.chapterStart && v.chapterEnd && v.chapterStart > v.chapterEnd)
      return `第 ${v.number} 卷章段起止倒置`
    const cases = [...(v.cases ?? [])].sort(
      (a, b) => (a.chapterStart ?? 0) - (b.chapterStart ?? 0),
    )
    let prevEnd = 0
    for (const c of cases) {
      if (!c.title.trim()) return `第 ${v.number} 卷第 ${c.number} 案标题不能为空`
      if (c.chapterStart && c.chapterEnd && c.chapterStart > c.chapterEnd)
        return `「${c.title}」章段起止倒置`
      if (c.chapterStart && prevEnd && c.chapterStart <= prevEnd)
        return `「${c.title}」与上一案章段重叠`
      if (v.chapterStart && c.chapterStart && c.chapterStart < v.chapterStart)
        return `「${c.title}」超出本卷章段`
      if (v.chapterEnd && c.chapterEnd && c.chapterEnd > v.chapterEnd)
        return `「${c.title}」超出本卷章段`
      prevEnd = c.chapterEnd ?? prevEnd
    }
  }
  return null
}

async function save() {
  if (!props.outline) return
  const err = validate()
  if (err) {
    toast.error(err)
    return
  }
  saving.value = true
  try {
    const payload = draft.value.map((v, i) => ({
      ...v,
      number: i + 1,
      title: v.title.trim(),
      theme: (v.theme ?? '').trim(),
      cases: (v.cases ?? []).map((c: OutlineCaseDto, j: number) => ({
        ...c,
        number: j + 1,
        title: c.title.trim(),
        theme: (c.theme ?? '').trim(),
      })),
    }))
    const updated = await updateStoryOutline(props.projectId, props.outline.id, {
      volumes: payload,
    })
    emit('updated', updated)
    editing.value = false
    toast.success('卷/案结构已保存')
  } catch {
    toast.error('保存失败，请稍后重试')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <section v-if="outline" class="vc-panel">
    <header class="vc-panel__head">
      <span class="vc-panel__title"><i class="i-lucide-library" /> 卷 / 案结构</span>
      <span class="vc-panel__hint">卷 → 案 → 章，章节按案分组展示</span>
      <span class="vc-panel__spacer" />
      <template v-if="!editing">
        <AppButton size="sm" variant="ghost" @click="startEdit">
          <i class="i-lucide-pencil" />{{ hasStructure ? '编辑卷/案' : '设置卷/案' }}
        </AppButton>
      </template>
      <template v-else>
        <AppButton size="sm" variant="ghost" :disabled="saving" @click="cancelEdit">取消</AppButton>
        <AppButton size="sm" :loading="saving" @click="save">保存结构</AppButton>
      </template>
    </header>

    <!-- 展示模式 -->
    <div v-if="!editing && hasStructure" class="vc-list">
      <article v-for="v in volumes" :key="v.number" class="vc-volume">
        <div class="vc-volume__head">
          <strong>第{{ v.number }}卷《{{ v.title }}》</strong>
          <AppBadge size="sm" variant="default">{{ rangeLabel(v.chapterStart, v.chapterEnd) }}</AppBadge>
          <span class="vc-meta">
            {{ stats(v.chapterStart, v.chapterEnd).count }} 章 · 定稿
            {{ stats(v.chapterStart, v.chapterEnd).finalized }} ·
            {{ stats(v.chapterStart, v.chapterEnd).words.toLocaleString() }} 字
          </span>
          <span v-if="v.theme" class="vc-theme">{{ v.theme }}</span>
        </div>
        <div v-if="v.cases?.length" class="vc-cases">
          <div v-for="c in v.cases" :key="c.number" class="vc-case">
            <span class="vc-case__name">第{{ c.number }}案《{{ c.title }}》</span>
            <span class="vc-meta">{{ rangeLabel(c.chapterStart, c.chapterEnd) }}</span>
            <span class="vc-meta">
              {{ stats(c.chapterStart, c.chapterEnd).count }} 章 · 定稿
              {{ stats(c.chapterStart, c.chapterEnd).finalized }} ·
              {{ stats(c.chapterStart, c.chapterEnd).words.toLocaleString() }} 字
            </span>
            <span v-if="c.theme" class="vc-theme">{{ c.theme }}</span>
          </div>
        </div>
      </article>
    </div>
    <p v-else-if="!editing" class="vc-empty">
      尚未设置卷/案结构。长篇可按「卷 → 案 → 章」组织，章节列表将按案分组。
    </p>

    <!-- 编辑模式 -->
    <div v-else class="vc-editor">
      <article v-for="(v, vi) in draft" :key="vi" class="vc-volume vc-volume--editing">
        <div class="vc-edit-row">
          <span class="vc-edit-label">第{{ v.number }}卷</span>
          <input v-model="v.title" class="vc-input vc-input--title" placeholder="卷名，如：入梦" />
          <input v-model="v.theme" class="vc-input vc-input--theme" placeholder="本卷主题（可选）" />
          <label class="vc-range">第
            <input v-model.number="v.chapterStart" type="number" min="1" class="vc-input vc-input--num" />
            –<input v-model.number="v.chapterEnd" type="number" min="1" class="vc-input vc-input--num" />章
          </label>
          <button type="button" class="vc-icon-btn" title="删除此卷" @click="removeVolume(vi)">
            <i class="i-lucide-trash-2" />
          </button>
        </div>
        <div v-for="(c, ci) in v.cases ?? []" :key="ci" class="vc-edit-row vc-edit-row--case">
          <span class="vc-edit-label">第{{ c.number }}案</span>
          <input v-model="c.title" class="vc-input vc-input--title" placeholder="案名，如：亲领" />
          <input v-model="c.theme" class="vc-input vc-input--theme" placeholder="本案主题（可选）" />
          <label class="vc-range">第
            <input v-model.number="c.chapterStart" type="number" min="1" class="vc-input vc-input--num" />
            –<input v-model.number="c.chapterEnd" type="number" min="1" class="vc-input vc-input--num" />章
          </label>
          <button type="button" class="vc-icon-btn" title="删除此案" @click="removeCase(v, ci)">
            <i class="i-lucide-trash-2" />
          </button>
        </div>
        <AppButton size="sm" variant="ghost" @click="addCase(v)">
          <i class="i-lucide-plus" />添加案
        </AppButton>
      </article>
      <AppButton size="sm" variant="secondary" @click="addVolume">
        <i class="i-lucide-plus" />添加卷
      </AppButton>
    </div>
  </section>
</template>

<style scoped>
.vc-panel {
  border: 1px solid var(--color-border);
  border-radius: 12px;
  background: var(--color-bg-surface);
  padding: 14px 16px;
  margin: 12px 0;
}
.vc-panel__head {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
}
.vc-panel__title {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 14px;
  font-weight: 600;
  color: var(--color-text-primary);
}
.vc-panel__title i { color: var(--color-primary); }
.vc-panel__hint { font-size: 12px; color: var(--color-text-muted); }
.vc-panel__spacer { flex: 1; }
.vc-list, .vc-editor { display: flex; flex-direction: column; gap: 10px; margin-top: 12px; }
.vc-volume {
  border: 1px solid var(--color-border);
  border-radius: 8px;
  padding: 10px 12px;
  background: color-mix(in srgb, var(--color-primary) 3%, transparent);
}
.vc-volume__head {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 14px;
  color: var(--color-text-primary);
}
.vc-cases { display: flex; flex-direction: column; gap: 6px; margin-top: 8px; }
.vc-case {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
  margin-left: 18px;
  padding: 7px 10px;
  border-left: 3px solid color-mix(in srgb, var(--color-primary) 45%, transparent);
  border-radius: 0 8px 8px 0;
  background: var(--color-bg-surface);
  font-size: 13px;
}
.vc-case__name { font-weight: 600; color: var(--color-text-primary); }
.vc-meta { font-size: 12px; color: var(--color-text-muted); white-space: nowrap; }
.vc-theme { font-size: 12px; color: var(--color-text-secondary); }
.vc-empty { margin: 10px 0 2px; font-size: 13px; color: var(--color-text-muted); }
.vc-edit-row {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  margin-bottom: 8px;
}
.vc-edit-row--case { margin-left: 18px; }
.vc-edit-label {
  font-size: 13px;
  font-weight: 600;
  color: var(--color-primary);
  white-space: nowrap;
}
.vc-input {
  border: 1px solid var(--color-border);
  border-radius: 8px;
  background: var(--color-bg-surface);
  color: var(--color-text-primary);
  padding: 6px 10px;
  font-size: 13px;
  outline: none;
  transition: border-color 0.15s;
}
.vc-input:focus { border-color: var(--color-primary); }
.vc-input--title { width: 150px; }
.vc-input--theme { flex: 1; min-width: 160px; }
.vc-input--num { width: 68px; }
.vc-range {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 12px;
  color: var(--color-text-muted);
  white-space: nowrap;
}
.vc-icon-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 28px;
  height: 28px;
  border: none;
  border-radius: 6px;
  background: transparent;
  color: var(--color-text-muted);
  cursor: pointer;
}
.vc-icon-btn:hover {
  background: color-mix(in srgb, var(--color-danger) 12%, transparent);
  color: var(--color-danger);
}
</style>
