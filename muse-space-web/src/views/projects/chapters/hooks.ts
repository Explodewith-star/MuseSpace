import { computed, onScopeDispose, ref, reactive, watch } from 'vue'
import { useRoute } from 'vue-router'
import { useRouter } from 'vue-router'
import {
  getChapters,
  createChapter,
  deleteChapter,
  batchReorderChapters,
} from '@/api/chapters'
import { useToast } from '@/composables/useToast'
import type { ChapterResponse } from '@/types/models'
import type { CreateChapterForm } from './types'

export function initChaptersState(options?: {
  getSelectedOutlineId?: () => string | undefined
  onChapterCountChanged?: () => Promise<void>
}) {
  const route = useRoute()
  const router = useRouter()
  const toast = useToast()
  const projectId = route.params.id as string

  const chapters = ref<ChapterResponse[]>([])
  const loading = ref(false)
  const chapterListKnown = ref(false)
  const roleProtectedOutline = computed(() => chapters.value.some(c => c.identityPolicy?.version === 2 || c.roleContinuationEnabled === true))
  const roleOrdinaryMutationBlocked = computed(() => roleProtectedOutline.value || loading.value || !chapterListKnown.value)
  let loadVersion = 0

  const drawerOpen = ref(false)
  const createLoading = ref(false)
  const createOutlineId = ref<string>()
  const currentCreateOutline = () => route.params.id === projectId ? options?.getSelectedOutlineId?.() : undefined
  const scopeEpoch = ref(0)
  const drawerScopeEpoch = ref(-1)
  let disposed = false
  onScopeDispose(() => { disposed = true })
  // Synchronous A→B→A (even in one tick) invalidates the old author action exactly once per change.
  watch(currentCreateOutline, () => { scopeEpoch.value++ }, { flush: 'sync' })
  const createScopeLost = computed(() => drawerOpen.value && (
    !createOutlineId.value || currentCreateOutline() !== createOutlineId.value || drawerScopeEpoch.value !== scopeEpoch.value
  ))
  const canSubmitCreate = computed(() => drawerOpen.value && !createLoading.value && !createScopeLost.value && !roleOrdinaryMutationBlocked.value)
  const createForm = reactive<CreateChapterForm>({
    number: '', title: '', summary: '', goal: '', targetWordCountMin: '', targetWordCountMax: '',
  })

  const deleteTarget = ref<ChapterResponse | null>(null)
  const deleteLoading = ref(false)

  const reorderLoading = ref(false)

  async function loadChapters(): Promise<void> {
    const version = ++loadVersion
    chapterListKnown.value = false
    const outlineId = options?.getSelectedOutlineId?.()
    if (options?.getSelectedOutlineId && !outlineId) {
      chapters.value = []
      loading.value = false
      return
    }

    loading.value = true
    try {
      const list = await getChapters(projectId, outlineId)
      if (version === loadVersion) {
        chapters.value = list.sort((a, b) => a.number - b.number)
        chapterListKnown.value = true
      }
    } catch {
      // handled
    } finally {
      if (version === loadVersion) loading.value = false
    }
  }

  const createTrigger = ref(0)

  function openCreate(): void {
    if (disposed || createLoading.value || roleOrdinaryMutationBlocked.value) return
    if (!drawerOpen.value) {
      const outlineId = currentCreateOutline()
      if (!outlineId) {
        toast.warning('请先新建或选择大纲，再添加章节。')
        return
      }
      createOutlineId.value = outlineId
      drawerScopeEpoch.value = scopeEpoch.value
      Object.assign(createForm, {
        number: '', title: '', summary: '', goal: '', targetWordCountMin: '', targetWordCountMax: '',
      })
    }
    drawerOpen.value = true
    createTrigger.value++
  }

  async function submitCreate(openPlan = false): Promise<void> {
    const num = parseInt(createForm.number)
    if (disposed || !num || num < 1 || !canSubmitCreate.value || !createOutlineId.value) return
    const wordMin = createForm.targetWordCountMin.trim()
      ? parseInt(createForm.targetWordCountMin)
      : undefined
    const wordMax = createForm.targetWordCountMax.trim()
      ? parseInt(createForm.targetWordCountMax)
      : undefined
    if (
      (wordMin !== undefined && (!Number.isFinite(wordMin) || wordMin < 1)) ||
      (wordMax !== undefined && (!Number.isFinite(wordMax) || wordMax < 1)) ||
      (wordMin !== undefined && wordMax !== undefined && wordMin > wordMax)
    ) {
      toast.warning('目标字数区间无效：下限须为正数且不大于上限（留空用默认 2000–3000）')
      return
    }
    const outlineId = createOutlineId.value
    const requestScopeEpoch = drawerScopeEpoch.value
    const isCurrentRequestScope = () =>
      !disposed && scopeEpoch.value === requestScopeEpoch && currentCreateOutline() === outlineId
    createLoading.value = true
    try {
      const chapter = await createChapter(projectId, {
        number: num,
        storyOutlineId: outlineId,
        title: createForm.title || undefined,
        summary: createForm.summary || undefined,
        goal: createForm.goal || undefined,
        targetWordCountMin: wordMin,
        targetWordCountMax: wordMax,
      })
      // The save already sent to its original outline is not undone or submitted again.
      if (!drawerOpen.value || !isCurrentRequestScope()) return
      chapters.value.push(chapter)
      chapters.value.sort((a, b) => a.number - b.number)
      drawerOpen.value = false
      toast.success('章节添加成功')
      if (isCurrentRequestScope()) void options?.onChapterCountChanged?.()
      if (openPlan && isCurrentRequestScope()) {
        await router.push({ name: 'ChapterDetail', params: { id: projectId, chapterId: chapter.id }, hash: '#chapter-plan' })
      }
    } catch {
      // handled
    } finally {
      createLoading.value = false
    }
  }

  function openDelete(chapter: ChapterResponse): void {
    if (!roleOrdinaryMutationBlocked.value) deleteTarget.value = chapter
  }

  async function confirmDelete(): Promise<void> {
    if (!deleteTarget.value || roleOrdinaryMutationBlocked.value) return
    deleteLoading.value = true
    try {
      await deleteChapter(projectId, deleteTarget.value.id)
      chapters.value = chapters.value.filter((c) => c.id !== deleteTarget.value!.id)
      deleteTarget.value = null
      toast.success('章节已删除')
      void options?.onChapterCountChanged?.()
    } catch {
      // handled
    } finally {
      deleteLoading.value = false
    }
  }

  /**
   * 重排所有章节编号：按当前列表顺序（已按 Number 升序）重新赋值 1..N，
   * 用于消除删除章节后编号出现的空洞。
   */
  async function reorderAll(): Promise<void> {
    if (roleOrdinaryMutationBlocked.value || reorderLoading.value || chapters.value.length === 0) return
    // 检查是否真的有空洞或不连续
    const ids = chapters.value.map((c) => c.id)
    const hasGap = chapters.value.some((c, i) => c.number !== i + 1)
    if (!hasGap) {
      toast.success('章节编号已是连续 1..N，无需重排')
      return
    }
    reorderLoading.value = true
    try {
      const updated = await batchReorderChapters(projectId, ids, 1, options?.getSelectedOutlineId?.())
      // 本地同步：直接按顺序重赋 number，避免再发一次 GET
      chapters.value = chapters.value.map((c, i) => ({ ...c, number: i + 1 }))
      toast.success(`重排完成，共更新 ${updated} 个章节`)
    } catch {
      // handled
    } finally {
      reorderLoading.value = false
    }
  }

  return {
    chapters,
    loading,
    roleProtectedOutline,
    roleOrdinaryMutationBlocked,
    loadChapters,
    drawerOpen,
    createTrigger,
    createForm,
    createLoading,
    canSubmitCreate,
    createScopeLost,
    openCreate,
    submitCreate,
    deleteTarget,
    deleteLoading,
    openDelete,
    cancelDelete: () => { deleteTarget.value = null },
    confirmDelete,
    reorderAll,
    reorderLoading,
  }
}
