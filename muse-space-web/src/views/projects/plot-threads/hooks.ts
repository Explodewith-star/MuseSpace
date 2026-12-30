import { ref, computed, watch, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import {
  getPlotThreads,
  createPlotThread,
  updatePlotThread,
  deletePlotThread,
  type PlotThreadResponse,
  type PlotThreadStatus,
  type UpsertPlotThreadRequest,
} from '@/api/plotThreads'
import { getChapters } from '@/api/chapters'
import { useOutlineSelector } from '@/composables/useOutlineSelector'
import { useToast } from '@/composables/useToast'

export function initPlotThreadsState() {
  const route = useRoute()
  const toast = useToast()
  const projectId = route.params.id as string

  // ── 大纲选择 ──────────────────────────────────────────────
  const {
    outlines,
    selectedMode,
    currentOutlineId,
    currentOutline,
    modeOutlines,
    modeOutlineCounts,
    loadOutlines,
    switchOutline,
    selectMode,
  } = useOutlineSelector(projectId)

  // ── 数据 ──────────────────────────────────────────────────
  const threads = ref<PlotThreadResponse[]>([])
  const loading = ref(false)
  const maxChapterNumber = ref(0)

  async function refresh(): Promise<void> {
    if (!currentOutlineId.value) {
      threads.value = []
      return
    }
    loading.value = true
    try {
      // 看板是管理视图：须含已回收/已放弃四列全状态。带 storyOutlineId 的
      // 可见性接口为写手上下文语义（排除 PaidOff/Abandoned、Chain 无链时
      // 全滤），不能用于看板。改取全量后按作用域在客户端过滤：
      // ThisOutline 限本大纲、Chain 限同链（无链数据归本大纲）、
      // Project 全书可见、历史无归属数据不过滤。
      const [list, chapters] = await Promise.all([
        getPlotThreads(projectId),
        getChapters(projectId).catch(() => []),
      ])
      const outlineId = currentOutlineId.value
      const chainId = currentOutline.value?.chainId ?? null
      threads.value = list.filter((t) => {
        if (!t.outlineId && !t.chainId) return true
        if (t.visibility === 'Project') return true
        if (t.visibility === 'ThisOutline') return t.outlineId === outlineId
        // Chain：同链可见；大纲无链时，本大纲埋设的 Chain 伏笔仍归本看板
        if (chainId) return !t.chainId || t.chainId === chainId
        return t.outlineId === outlineId
      })
      maxChapterNumber.value =
        chapters.length === 0 ? 0 : Math.max(...chapters.map((c) => c.number))
    } finally {
      loading.value = false
    }
  }

  // 切换大纲时自动刷新
  watch(currentOutlineId, () => {
    void refresh()
  })

  // ── 批量选择 ─────────────────────────────────────────────
  const selectedIds = ref(new Set<string>())
  const batchDeleting = ref(false)

  const allSelected = computed(
    () =>
      filteredThreads.value.length > 0 &&
      filteredThreads.value.every((t) => selectedIds.value.has(t.id)),
  )

  function toggleSelect(id: string): void {
    if (selectedIds.value.has(id)) selectedIds.value.delete(id)
    else selectedIds.value.add(id)
  }

  function toggleSelectAll(): void {
    if (allSelected.value) filteredThreads.value.forEach((t) => selectedIds.value.delete(t.id))
    else filteredThreads.value.forEach((t) => selectedIds.value.add(t.id))
  }

  async function batchDelete(): Promise<void> {
    if (!confirm(`确定删除选中的 ${selectedIds.value.size} 条线索？`)) return
    batchDeleting.value = true
    try {
      await Promise.all([...selectedIds.value].map((id) => deletePlotThread(projectId, id)))
      selectedIds.value.clear()
      toast.success('批量删除成功')
      void refresh()
    } finally {
      batchDeleting.value = false
    }
  }

  // ── 搜索 ─────────────────────────────────────────────────
  const searchQuery = ref('')

  const filteredThreads = computed<PlotThreadResponse[]>(() => {
    if (!searchQuery.value.trim()) return threads.value
    const q = searchQuery.value.trim().toLowerCase()
    return threads.value.filter(
      (t) =>
        t.title.toLowerCase().includes(q) ||
        (t.description ?? '').toLowerCase().includes(q) ||
        (t.tags ?? '').toLowerCase().includes(q),
    )
  })

  // ── 过期提醒 ─────────────────────────────────────────────
  function isStale(t: PlotThreadResponse): boolean {
    if (t.status !== 'Introduced' && t.status !== 'Active') return false
    if (!t.expectedResolveByChapterNumber) return false
    return maxChapterNumber.value > t.expectedResolveByChapterNumber
  }

  const staleThreads = computed(() => threads.value.filter(isStale))

  // ── 编辑模态 ─────────────────────────────────────────────
  const modalOpen = ref(false)
  const editing = ref<PlotThreadResponse | null>(null)
  const form = ref<UpsertPlotThreadRequest>({ title: '' })

  function openCreate(): void {
    if (!currentOutlineId.value) {
      toast.error('请先选择一个大纲，才能新建伏笔')
      return
    }
    editing.value = null
    form.value = {
      title: '',
      description: '',
      importance: 'Medium',
      status: 'Introduced',
      visibility: 'Chain',
    }
    modalOpen.value = true
  }

  function openEdit(t: PlotThreadResponse): void {
    editing.value = t
    form.value = {
      title: t.title,
      description: t.description,
      importance: t.importance ?? 'Medium',
      status: t.status,
      tags: t.tags,
      expectedResolveByChapterNumber: t.expectedResolveByChapterNumber,
      plantedInChapterId: t.plantedInChapterId,
      resolvedInChapterId: t.resolvedInChapterId,
      relatedCharacterIds: t.relatedCharacterIds,
      visibility: t.visibility ?? 'Chain',
    }
    modalOpen.value = true
  }

  async function save(): Promise<void> {
    if (!form.value.title.trim()) {
      toast.error('标题不能为空')
      return
    }
    if (editing.value) {
      await updatePlotThread(projectId, editing.value.id, form.value)
    } else {
      // 新建时绑定当前选中大纲
      await createPlotThread(projectId, {
        ...form.value,
        outlineId: currentOutlineId.value || undefined,
        chainId: currentOutline.value?.chainId ?? undefined,
      })
    }
    modalOpen.value = false
    toast.success('已保存')
    void refresh()
  }

  async function changeStatus(t: PlotThreadResponse, s: PlotThreadStatus): Promise<void> {
    if (t.status === s) return
    await updatePlotThread(projectId, t.id, {
      title: t.title,
      description: t.description,
      importance: t.importance,
      status: s,
      plantedInChapterId: t.plantedInChapterId,
      resolvedInChapterId: t.resolvedInChapterId,
      relatedCharacterIds: t.relatedCharacterIds,
      expectedResolveByChapterNumber: t.expectedResolveByChapterNumber,
      tags: t.tags,
      visibility: t.visibility,
    })
    toast.success('状态已更新')
    void refresh()
  }

  async function removeOne(t: PlotThreadResponse): Promise<void> {
    if (!confirm(`确定删除线索"${t.title}"？`)) return
    await deletePlotThread(projectId, t.id)
    void refresh()
  }

  onMounted(async () => {
    await loadOutlines()
    await refresh()
  })

  return {
    projectId,
    // 大纲选择
    outlines,
    selectedMode,
    currentOutlineId,
    currentOutline,
    modeOutlines,
    modeOutlineCounts,
    switchOutline,
    selectMode,
    // 数据
    threads,
    loading,
    maxChapterNumber,
    filteredThreads,
    staleThreads,
    isStale,
    refresh,
    // 批量操作
    selectedIds,
    batchDeleting,
    allSelected,
    toggleSelect,
    toggleSelectAll,
    batchDelete,
    // 搜索
    searchQuery,
    // 编辑模态
    modalOpen,
    editing,
    form,
    openCreate,
    openEdit,
    save,
    changeStatus,
    removeOne,
  }
}
