import { ref, reactive, onMounted, onUnmounted, computed, watch, nextTick } from 'vue'
import { useRoute } from 'vue-router'
import {
  getChapter,
  updateChapter,
  autoPlanChapter,
  generateChapterDraft,
  getChapterDraftTask,
  type ChapterDraftTask,
  adoptChapterDraft,
  reviseDraft,
  type AdoptDraftResponse,
  type GenerateChapterDraftRequest,
  type ReviseDraftRequest,
} from '@/api/chapters'
import { getCharacters } from '@/api/characters'
import { getStoryOutline } from '@/api/outlines'
import { getSuggestions } from '@/api/suggestions'
import { useToast } from '@/composables/useToast'
import { useAgentProgress } from '@/composables/useAgentProgress'
import type {
  AgentSuggestionResponse,
  ChapterResponse,
  CharacterResponse,
  StoryOutlineResponse,
  UpdateChapterRequest,
} from '@/types/models'

export const CHAPTER_STATUS_LABELS: Record<number, string> = {
  0: '计划中',
  1: '草稿中',
  2: '修改中',
  3: '已定稿',
}

export const CHAPTER_STATUS_VARIANTS: Record<number, 'muted' | 'accent' | 'primary' | 'success'> = {
  0: 'muted',
  1: 'accent',
  2: 'primary',
  3: 'success',
  4: 'accent',
  5: 'accent',
}

type EditableSection = 'meta' | 'plan' | 'draft' | 'final' | null

export const REFERENCE_FOCUS_OPTIONS = [
  { value: 'Emotion', label: '情绪氛围' },
  { value: 'Dialogue', label: '对话方式' },
  { value: 'NarrativeRhythm', label: '叙事节奏' },
  { value: 'StyleTexture', label: '文风质感' },
  { value: 'SceneStructure', label: '场景结构' },
  { value: 'InteractionTension', label: '人物互动' },
]

export const REFERENCE_STRENGTH_OPTIONS = [
  { value: 'Low', label: '轻度参考' },
  { value: 'Medium', label: '中度参考' },
  { value: 'High', label: '强参考' },
]

export function initChapterDetailState() {
  const route = useRoute()
  const toast = useToast()
  const agentProgress = useAgentProgress()

  const projectId = computed(() => route.params.id as string)
  const chapterId = computed(() => route.params.chapterId as string)

  const chapter = ref<ChapterResponse | null>(null)
  const chapterLoadError = ref(false)
  const slowLoading = ref(false)
  const loading = ref(true)
  const saving = ref(false)
  const editingSection = ref<EditableSection>(null)
  const characters = ref<CharacterResponse[]>([])
  const charactersLoaded = ref(false)
  const outline = ref<StoryOutlineResponse | null>(null)
  const outlineLoading = ref(true)
  const consistencySuggestions = ref<AgentSuggestionResponse[]>([])
  let loadVersion = 0

  // 自动规划/草稿生成 loading
  const autoPlanLoading = ref(false)
  const draftSubmitting = ref(false)
  const draftTask = ref<ChapterDraftTask | null>(null)
  const draftStatusError = ref(false)
  const reviewTask = ref<ChapterDraftTask | null>(null)
  const reviewLoading = ref(false)
  const draftActive = computed(() => draftTask.value?.status === 'Pending' || draftTask.value?.status === 'Running')
  const generateDraftLoading = computed(() => draftSubmitting.value || draftActive.value)
  const goalMissing = computed(() => !chapter.value?.goal?.trim())
  let draftStatusVersion = 0
  let generationRequestId: string | undefined
  let autoPlanTimer: ReturnType<typeof setTimeout> | null = null
  let generateDraftTimer: ReturnType<typeof setTimeout> | null = null

  // ── 草稿修改弹框 ─────────────────────────────────────────────
  const revisionLoading = ref(false)
  const showRevisionModal = ref(false)
  const revisionForm = reactive({ instruction: '', selectedPassage: '' })

  // ── 一键采用草稿为定稿 ───────────────────────────────────────
  const adoptDraftLoading = ref(false)
  const adoptDraftConfirmVisible = ref(false)
  const adoptDraftConfirmInfo = ref<AdoptDraftResponse | null>(null)

  // 本地编辑表单
  const metaForm = reactive({ title: '', goal: '', summary: '', status: 0 })
  const planForm = reactive({
    conflict: '',
    emotionCurve: '',
    keyCharacterIds: [] as string[],
    mustIncludePoints: [] as string[],
    allowedRevealLevel: undefined as number | undefined,
    pointInput: '',
  })
  const draftForm = reactive({ draftText: '' })
  const finalForm = reactive({ finalText: '' })
  const referenceForm = reactive({
    text: '',
    focus: 'Emotion',
    strength: 'Medium',
  })

  async function load() {
    const version = ++loadVersion
    const pid = projectId.value
    const cid = chapterId.value
    chapterLoadError.value = false
    if (!chapter.value) loading.value = true
    let chapterData: ChapterResponse
    try {
      chapterData = await getChapter(pid, cid)
    } catch {
      if (version !== loadVersion) return
      loading.value = false
      if (!chapter.value) chapterLoadError.value = true
      return
    }
    if (version !== loadVersion) return

    const outlineId = chapterData.storyOutlineId
    if (chapter.value?.storyOutlineId !== outlineId) {
      characters.value = []
      charactersLoaded.value = false
      outline.value = null
    }
    const firstLoad = !chapter.value
    chapter.value = chapterData
    loading.value = false
    if (firstLoad && route.hash === '#chapter-plan')
      void nextTick(() => document.getElementById('chapter-plan')?.scrollIntoView({ block: 'start' }))

    if (!charactersLoaded.value) {
      void getCharacters(pid, outlineId).then((result) => {
        if (version !== loadVersion) return
        characters.value = result
        charactersLoaded.value = true
      }).catch(() => {})
    }

    if (!outline.value) {
      outlineLoading.value = true
      void getStoryOutline(pid, outlineId)
        .then((result) => { if (version === loadVersion) outline.value = result })
        .catch(() => {})
        .finally(() => { if (version === loadVersion) outlineLoading.value = false })
    }

    void getSuggestions(pid, { targetEntityId: cid })
      .then((result) => {
        if (version === loadVersion) consistencySuggestions.value = result.filter(s => s.category.endsWith('Consistency'))
      })
      .catch(() => {})
  }

  function startEdit(section: EditableSection) {
    if (!chapter.value) return
    if (section === 'meta') {
      metaForm.title = chapter.value.title ?? ''
      metaForm.goal = chapter.value.goal ?? ''
      metaForm.summary = chapter.value.summary ?? ''
      metaForm.status = chapter.value.status ?? 0
    } else if (section === 'plan') {
      planForm.conflict = chapter.value.conflict ?? ''
      planForm.emotionCurve = chapter.value.emotionCurve ?? ''
      planForm.keyCharacterIds = [...(chapter.value.keyCharacterIds ?? [])]
      planForm.mustIncludePoints = [...(chapter.value.mustIncludePoints ?? [])]
      planForm.allowedRevealLevel = chapter.value.allowedRevealLevel
      planForm.pointInput = ''
    } else if (section === 'draft') {
      draftForm.draftText = chapter.value.draftText ?? ''
    } else if (section === 'final') {
      finalForm.finalText = chapter.value.finalText ?? ''
    }
    editingSection.value = section
  }

  function cancelEdit() {
    editingSection.value = null
  }

  function togglePlanCharacter(id: string) {
    const idx = planForm.keyCharacterIds.indexOf(id)
    if (idx === -1) planForm.keyCharacterIds.push(id)
    else planForm.keyCharacterIds.splice(idx, 1)
  }

  function addPlanPoint() {
    const v = planForm.pointInput.trim()
    if (!v) return
    planForm.mustIncludePoints.push(v)
    planForm.pointInput = ''
  }
  function removePlanPoint(idx: number) {
    planForm.mustIncludePoints.splice(idx, 1)
  }

  async function saveEdit() {
    if (!chapter.value || !editingSection.value) return
    saving.value = true
    const payload: UpdateChapterRequest = {}
    if (editingSection.value === 'meta') {
      payload.title = metaForm.title || undefined
      payload.goal = metaForm.goal || undefined
      payload.summary = metaForm.summary || undefined
      payload.status = metaForm.status
    } else if (editingSection.value === 'plan') {
      payload.conflict = planForm.conflict
      payload.emotionCurve = planForm.emotionCurve
      payload.keyCharacterIds = [...planForm.keyCharacterIds]
      payload.mustIncludePoints = [...planForm.mustIncludePoints]
      payload.allowedRevealLevel = planForm.allowedRevealLevel
    } else if (editingSection.value === 'draft') {
      payload.draftText = draftForm.draftText
    } else if (editingSection.value === 'final') {
      payload.finalText = finalForm.finalText
    }
    try {
      chapter.value = await updateChapter(projectId.value, chapterId.value, payload)
      editingSection.value = null
      toast.success('保存成功')
    } catch {
      // handled
    } finally {
      saving.value = false
    }
  }

  // ── 自动规划 ────────────────────────────────────────────────
  async function triggerAutoPlan() {
    if (autoPlanLoading.value) return
    autoPlanLoading.value = true
    try {
      await autoPlanChapter(projectId.value, chapterId.value)
      toast.success('已提交自动规划任务，请稍候...')
    } catch {
      autoPlanLoading.value = false
    }
  }

  // ── 草稿生成 ────────────────────────────────────────────────
  async function refreshDraftTask(taskId?: string) {
    if (generateDraftTimer) clearTimeout(generateDraftTimer)
    const version = ++draftStatusVersion
    try {
      const task = await getChapterDraftTask(projectId.value, chapterId.value, taskId)
      if (version !== draftStatusVersion) return
      const previous = draftTask.value
      draftTask.value = task
      draftStatusError.value = false
      if (task?.candidateText) reviewTask.value = task
      else if (reviewTask.value?.id !== task?.reviewTaskId) reviewTask.value = null
      if (task?.status === 'Completed' && previous && (previous.id !== task.id || previous.status !== 'Completed'))
        void load()
    } catch {
      if (version !== draftStatusVersion) return
      draftStatusError.value = true
    } finally {
      if (version === draftStatusVersion && (draftActive.value || draftTask.value?.postProcessingPending || draftStatusError.value)) {
        generateDraftTimer = setTimeout(() => void refreshDraftTask(taskId ?? draftTask.value?.id),
          draftStatusError.value || draftTask.value?.status === 'Completed' ? 5000 : 2000)
      }
    }
  }

  function refreshDraftTaskOnVisible() {
    if (document.visibilityState === 'visible'
      && (draftActive.value || draftTask.value?.postProcessingPending || draftStatusError.value)) {
      void refreshDraftTask(draftTask.value?.id)
    }
  }

  async function showRejectedDraft() {
    const taskId = draftTask.value?.reviewTaskId
    if (!taskId || reviewTask.value?.id === taskId || reviewLoading.value) return
    const pid = projectId.value
    const cid = chapterId.value
    reviewLoading.value = true
    try {
      const candidate = await getChapterDraftTask(pid, cid, taskId)
      if (pid === projectId.value && cid === chapterId.value) reviewTask.value = candidate
    } catch {
      toast.error('未能读取候选草稿，请重试。')
    } finally {
      reviewLoading.value = false
    }
  }

  async function triggerGenerateDraft() {
    if (generateDraftLoading.value) return
    if (goalMissing.value) {
      startEdit('meta')
      toast.error('请先填写并保存本章目标。')
      return
    }
    const pid = projectId.value
    const cid = chapterId.value
    draftSubmitting.value = true
    generationRequestId ??= crypto.randomUUID()
    try {
      const payload: GenerateChapterDraftRequest = { requestId: generationRequestId }
      const referenceText = referenceForm.text.trim()
      if (referenceText) {
        payload.referenceText = referenceText
        payload.referenceFocus = referenceForm.focus
        payload.referenceStrength = referenceForm.strength
      }
      const submitted = await generateChapterDraft(pid, cid, payload)
      if (pid !== projectId.value || cid !== chapterId.value) return
      generationRequestId = undefined
      draftTask.value = submitted
      if (draftActive.value) toast.success('已提交草稿生成任务')
      if (submitted.status === 'Completed') void load()
      await refreshDraftTask(submitted.id)
    } catch {
      if (pid === projectId.value && cid === chapterId.value) {
        await refreshDraftTask()
        if (draftActive.value || draftTask.value?.requestId === generationRequestId) generationRequestId = undefined
      }
    } finally {
      if (pid === projectId.value && cid === chapterId.value) draftSubmitting.value = false
    }
  }

  // ── 草稿修改 ────────────────────────────────────────────────
  async function triggerRevision() {
    if (revisionLoading.value) return
    if (!revisionForm.instruction.trim()) return
    revisionLoading.value = true
    showRevisionModal.value = false
    try {
      const payload: ReviseDraftRequest = {
        instruction: revisionForm.instruction.trim(),
        selectedPassage: revisionForm.selectedPassage.trim() || undefined,
      }
      await reviseDraft(projectId.value, chapterId.value, payload)
      toast.success('已提交草稿修改任务，请稍候...')
      revisionForm.instruction = ''
      revisionForm.selectedPassage = ''
    } catch {
      revisionLoading.value = false
    }
  }

  // ── 采用草稿为定稿 ──────────────────────────────────────────
  async function adoptDraft(overrideExisting: boolean) {
    if (!chapter.value) return
    if (adoptDraftLoading.value) return
    if (!chapter.value.draftText || chapter.value.draftText.trim().length === 0) {
      toast.error('草稿为空，无法采用')
      return
    }
    adoptDraftLoading.value = true
    try {
      const res = await adoptChapterDraft(projectId.value, chapterId.value, overrideExisting)
      if (chapter.value && res.status !== undefined) {
        chapter.value = { ...chapter.value, status: res.status }
      }
      // 成功：刷新章节、关闭确认框
      adoptDraftConfirmVisible.value = false
      adoptDraftConfirmInfo.value = null
      await load()
      toast.success(`已采用为定稿（${res.finalLength} 字）`)
    } catch (err: unknown) {
      // 409：定稿已有内容，弹二次确认
      const e = err as { response?: { status?: number; data?: { data?: AdoptDraftResponse } } }
      if (e.response?.status === 409 && e.response.data?.data) {
        adoptDraftConfirmInfo.value = e.response.data.data
        adoptDraftConfirmVisible.value = true
      } else {
        toast.error('采用失败')
      }
    } finally {
      adoptDraftLoading.value = false
    }
  }

  function triggerAdoptDraft() {
    void adoptDraft(false)
  }

  function confirmAdoptDraftOverride() {
    void adoptDraft(true)
  }

  function cancelAdoptDraft() {
    adoptDraftConfirmVisible.value = false
    adoptDraftConfirmInfo.value = null
  }

  watch(agentProgress.latestEvent, (ev) => {
    if (!ev) return
    if (ev.taskType === 'chapter-auto-plan') {
      if (ev.stage === 'done') {
        if (autoPlanTimer) { clearTimeout(autoPlanTimer); autoPlanTimer = null }
        autoPlanLoading.value = false
        toast.success(ev.summary ?? '章节计划已自动填充')
        void load()
      } else if (ev.stage === 'failed') {
        if (autoPlanTimer) { clearTimeout(autoPlanTimer); autoPlanTimer = null }
        autoPlanLoading.value = false
        toast.error(ev.error ?? '自动规划失败')
      }
    } else if (ev.taskType === 'draft-revision') {
      if (ev.stage === 'done') {
        revisionLoading.value = false
        toast.success(ev.summary ?? '草稿已修改完成')
        void load()
      } else if (ev.stage === 'failed') {
        revisionLoading.value = false
        toast.error(ev.error ?? '草稿修改失败')
      }
    }
  })

  const statusLabel = computed(() => {
    const status = chapter.value?.status
    if (status === 4) return '草稿待复核'
    if (status === 5) return '草稿已生成，后处理未完成'
    return status === undefined ? '' : CHAPTER_STATUS_LABELS[status] ?? '未知'
  })

  const characterMap = computed(() => {
    const m: Record<string, CharacterResponse> = {}
    for (const c of characters.value) m[c.id] = c
    return m
  })

  onMounted(() => {
    agentProgress.onReconnected(() => void refreshDraftTask(draftTask.value?.id))
    document.addEventListener('visibilitychange', refreshDraftTaskOnVisible)
  })

  watch([projectId, chapterId], ([pid]) => {
    if (generateDraftTimer) clearTimeout(generateDraftTimer)
    ++draftStatusVersion
    generationRequestId = undefined
    draftTask.value = null
    draftSubmitting.value = false
    reviewTask.value = null
    chapter.value = null
    editingSection.value = null
    loading.value = true
    void load()
    void refreshDraftTask(typeof route.query.draftTask === 'string' ? route.query.draftTask : undefined)
    void agentProgress.joinProject(pid)
  }, { immediate: true })

  watch(() => route.query.draftTask, (id) => {
    if (typeof id === 'string') void refreshDraftTask(id)
  })

  watch(loading, (pending, _, onCleanup) => {
    slowLoading.value = false
    if (!pending) return
    const timer = setTimeout(() => { slowLoading.value = true }, 3000)
    onCleanup(() => clearTimeout(timer))
  }, { immediate: true })

  onUnmounted(() => {
    ++loadVersion
    ++draftStatusVersion
    document.removeEventListener('visibilitychange', refreshDraftTaskOnVisible)
    if (autoPlanTimer) clearTimeout(autoPlanTimer)
    if (generateDraftTimer) clearTimeout(generateDraftTimer)
  })

  return {
    chapter,
    characters,
    charactersLoaded,
    outline,
    outlineLoading,
    characterMap,
    consistencySuggestions,
    loading,
    slowLoading,
    chapterLoadError,
    retryChapterLoad: load,
    saving,
    editingSection,
    metaForm,
    planForm,
    draftForm,
    finalForm,
    referenceForm,
    REFERENCE_FOCUS_OPTIONS,
    REFERENCE_STRENGTH_OPTIONS,
    startEdit,
    cancelEdit,
    saveEdit,
    togglePlanCharacter,
    addPlanPoint,
    removePlanPoint,
    triggerAutoPlan,
    triggerGenerateDraft,
    autoPlanLoading,
    generateDraftLoading,
    goalMissing,
    draftTask,
    draftStatusError,
    reviewTask,
    reviewLoading,
    refreshDraftTask,
    showRejectedDraft,
    revisionLoading,
    showRevisionModal,
    revisionForm,
    triggerRevision,
    triggerAdoptDraft,
    confirmAdoptDraftOverride,
    cancelAdoptDraft,
    adoptDraftLoading,
    adoptDraftConfirmVisible,
    adoptDraftConfirmInfo,
    statusLabel,
    CHAPTER_STATUS_LABELS,
  }
}
