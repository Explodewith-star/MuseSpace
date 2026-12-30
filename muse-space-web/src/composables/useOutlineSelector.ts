import { ref, computed, watch } from 'vue'
import { getStoryOutlines } from '@/api/outlines'
import type { StoryOutlineResponse, GenerationMode } from '@/types/models'
import { useProjectStore } from '@/store/modules/project'

export const ALL_GEN_MODES: GenerationMode[] = [
  'Original',
  'ContinueFromOriginal',
  'SideStoryFromOriginal',
  'ExpandOrRewrite',
]

export const MODE_LABELS: Record<GenerationMode, string> = {
  Original: '原创主线',
  ContinueFromOriginal: '原著续写',
  SideStoryFromOriginal: '支线番外',
  ExpandOrRewrite: '扩写/改写',
}

export const MODE_ICONS: Record<GenerationMode, string> = {
  Original: 'i-lucide-pen-line',
  ContinueFromOriginal: 'i-lucide-book-copy',
  SideStoryFromOriginal: 'i-lucide-git-branch',
  ExpandOrRewrite: 'i-lucide-text-cursor-input',
}

/**
 * 大纲选择器 composable：加载大纲列表、维护「模式 Tab → 大纲二级选择」状态。
 * 被角色、伏笔追踪、剧情记忆等多个页面复用。
 */
export function useOutlineSelector(projectId: string) {
  const outlines = ref<StoryOutlineResponse[]>([])
  const selectedMode = ref<GenerationMode>('Original')
  const currentOutlineId = ref<string>('')

  const currentOutline = computed<StoryOutlineResponse | undefined>(() =>
    outlines.value.find((o) => o.id === currentOutlineId.value),
  )

  const modeOutlines = computed<StoryOutlineResponse[]>(() =>
    outlines.value
      .filter((o) => o.mode === selectedMode.value)
      .sort(
        (a, b) =>
          (a.chainIndex ?? 0) - (b.chainIndex ?? 0) || a.createdAt.localeCompare(b.createdAt),
      ),
  )

  /** 当前模式下各模式的大纲数量（用于 Tab badge）。 */
  const modeOutlineCounts = computed<Record<GenerationMode, number>>(() => {
    const counts = {
      Original: 0,
      ContinueFromOriginal: 0,
      SideStoryFromOriginal: 0,
      ExpandOrRewrite: 0,
    } as Record<GenerationMode, number>
    for (const o of outlines.value) counts[o.mode] = (counts[o.mode] ?? 0) + 1
    return counts
  })

  const projectStore = useProjectStore()

  async function loadOutlines(): Promise<void> {
    outlines.value = await getStoryOutlines(projectId)
    if (outlines.value.length > 0 && !currentOutlineId.value) {
      // 默认跟随当前创作大纲（跨页共享+持久化）；无记录时优先有章节的大纲，
      // 避免落到内置空大纲「原创主线」录错资料
      const stored = projectStore.restoreActiveOutline(projectId)
      const matched = stored ? outlines.value.find((o) => o.id === stored) : undefined
      const populated = outlines.value.filter((o) => (o.chapterCount ?? 0) > 0)
      const chosen = matched ?? populated.find((o) => o.isDefault) ?? populated[0]
        ?? outlines.value.find((o) => o.isDefault) ?? outlines.value[0]
      selectedMode.value = chosen.mode
      currentOutlineId.value = chosen.id
      projectStore.setActiveOutline(chosen.id)
    }
  }

  function switchOutline(id: string): void {
    currentOutlineId.value = id
    if (id) projectStore.setActiveOutline(id)
  }

  function selectMode(mode: GenerationMode): void {
    selectedMode.value = mode
    const first = modeOutlines.value[0]
    currentOutlineId.value = first?.id ?? ''
    if (first) projectStore.setActiveOutline(first.id)
  }

  // 大纲加载后，确保 selectedMode 与当前选中大纲一致
  watch(
    outlines,
    (list) => {
      if (!list.length) return
      const current = list.find((o) => o.id === currentOutlineId.value)
      if (current) selectedMode.value = current.mode
    },
    { immediate: false },
  )

  return {
    outlines,
    selectedMode,
    currentOutlineId,
    currentOutline,
    modeOutlines,
    modeOutlineCounts,
    loadOutlines,
    switchOutline,
    selectMode,
  }
}
