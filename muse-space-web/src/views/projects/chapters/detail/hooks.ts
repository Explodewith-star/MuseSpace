import { ref, reactive, onMounted, onUnmounted, computed, watch, nextTick } from 'vue'
import { useRoute } from 'vue-router'
import {
  getChapter,
  updateChapter,
  autoPlanChapter,
  generateChapterDraft,
  getChapterDraftRequest,
  getChapterDraftTask,
  abandonChapterDraftTask,
  recheckTaskRecovery,
  taskRecoveryAction,
  type TaskRecovery,
  listChapterFinalVersions,
  type ChapterFinalVersion,
  type ChapterDraftTask,
  adoptChapterDraft,
  adoptManagedChapterDraft,
  placeNextRoleChapter,
  reviseDraft,
  type AdoptDraftResponse,
  type GenerateChapterDraftRequest,
  type ReviseDraftRequest,
} from '@/api/chapters'
import { getCharacters } from '@/api/characters'
import { getStoryOutline } from '@/api/outlines'
import { getChapterChecks } from '@/api/suggestions'
import { useToast } from '@/composables/useToast'
import { useAgentProgress } from '@/composables/useAgentProgress'
import { useAuthStore } from '@/store/modules/auth'
import { useProjectStore } from '@/store/modules/project'
import { identityEditable, identityUpdate, isIdentityReceipt, roleIdentityPrototypeEligible, type IdentityScope } from './chapterIdentityPolicy'
import { submitManagedAdoptionOnce } from './managedAdoptionLatch'
import { nativeRoleEvidenceEnabled, nativeIdentityConfirmed, roleContinuationEnabled, roleAdoptionPin, rolePlacementPin, rolePlacementMaterial, sameRolePin, validRoleGuid, type RolePlacementMaterial } from './roleContinuation'
import type {
  AgentSuggestionResponse,
  ChapterResponse,
  ChapterIdentityPolicy,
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
type OriginalDraftReceiptState = 'checking' | 'unavailable' | 'hold' | null
const PROTECTED_PHYSICAL_HOLD = 'PROTECTED_MODEL_RECEIPT_UNCONFIRMED'
const taskUuid = /^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i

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
  const adoptionAuth = useAuthStore()
  const adoptionProjects = useProjectStore()

  const projectId = computed(() => route.params.id as string)
  const chapterId = computed(() => route.params.chapterId as string)
  const requestedDraftTaskId = computed(() => {
    const id = route.query.draftTask
    return typeof id === 'string' && taskUuid.test(id) ? id.toLowerCase() : undefined
  })
  const originalDraftReceiptState = ref<OriginalDraftReceiptState>(null)
  let originalDraftReceiptVersion = 0

  const chapter = ref<ChapterResponse | null>(null)
  const chapterLoadError = ref(false)
  const chapterReadFresh = ref(false)
  const slowLoading = ref(false)
  const loading = ref(true)
  const saving = ref(false)
  const editingSection = ref<EditableSection>(null)
  const characters = ref<CharacterResponse[]>([])
  const charactersLoaded = ref(false)
  const outline = ref<StoryOutlineResponse | null>(null)
  const outlineLoading = ref(true)
  const checks = ref<AgentSuggestionResponse[]>([])
  const checksFailed = ref(false)
  const consistencySuggestions = computed(() => checks.value.filter(s =>
    !!s.sourceDraftTaskId && s.sourceDraftTaskId === chapter.value?.lastDraftTaskId
    && s.sourceChapterId === chapter.value?.id && s.sourceTextHash === chapter.value?.draftTextHash))
  const unattributed = computed(() => checks.value.filter(s => !s.sourceDraftTaskId))
  let loadVersion = 0

  // 自动规划/草稿生成 loading
  const autoPlanLoading = ref(false)
  const draftSubmitting = ref(false)
  const draftTask = ref<ChapterDraftTask | null>(null)
  const draftStatusError = ref(false)
  const draftStatusKnown = ref(false)
  const pendingDraftRequestId = ref<string>()
  const draftRequestChecking = ref(false)
  const rolePrototype = computed(() => chapter.value?.identityPolicy?.version === 2)
  const roleContinuation = computed(() => roleContinuationEnabled(chapter.value))
  const draftActive = computed(() => draftTask.value?.status === 'Pending' || draftTask.value?.status === 'Running')
  const draftRetryBlocked = computed(() => !draftStatusKnown.value ||
    (draftTask.value !== null && draftTask.value.canSubmitNewRequest !== true))
  const generateDraftLoading = computed(() => draftSubmitting.value || draftActive.value)
  const privateSubmitLatched = ref(false)
  const singleAttemptRequired = computed(() => !!chapter.value?.privateSingleSubmit || rolePrototype.value)
  const rolePrototypeLocked = computed(() => rolePrototype.value && (!chapter.value ||
    !identityEditable(chapter.value) || !!draftTask.value || draftSubmitting.value || privateSubmitLatched.value ||
    !chapterReadFresh.value || !draftStatusKnown.value || draftStatusError.value))
  // An author configuration allowance alone is not an approved runtime writer scope.
  const rolePrototypeGenerationBlocked = computed(() => rolePrototype.value &&
    (rolePrototypeLocked.value || chapter.value?.privateSingleSubmit !== true))
  function privateSubmitKey() {
    return `musespace.private.chapter.once.${projectId.value}.${chapterId.value}`
  }
  function draftReceiptKey() {
    return `musespace.chapter.draft-request.${adoptionAuth.user?.id ?? 'guest'}.${projectId.value}.${chapterId.value}`
  }
  watch(() => [singleAttemptRequired.value, projectId.value, chapterId.value], () => {
    try { privateSubmitLatched.value = singleAttemptRequired.value && !!localStorage.getItem(privateSubmitKey()) }
    catch { privateSubmitLatched.value = singleAttemptRequired.value }
  }, { immediate: true })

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
  let adoptScopeEpoch = 0
  watch([projectId, chapterId, () => adoptionAuth.user?.id, () => adoptionAuth.token], () => {
    ++adoptScopeEpoch
    adoptDraftLoading.value = false
    adoptDraftConfirmVisible.value = false
    adoptDraftConfirmInfo.value = null
  }, { flush: 'sync' })

  let identityScopeEpoch = 0
  const identityScopeVersion = ref(0)
  watch([projectId, chapterId, () => route.fullPath, () => adoptionAuth.user?.id, () => adoptionAuth.token,
    () => adoptionProjects.current?.id, () => adoptionProjects.current?.userId], () => {
    ++identityScopeEpoch
    identityScopeVersion.value = identityScopeEpoch
  }, { flush: 'sync' })
  let identityReadOwner: string | undefined
  let identityReadToken: string | null | undefined

  function readIdentityScope(): IdentityScope | undefined {
    const ownerId = adoptionAuth.user?.id
    const record = chapter.value
    const version = record?.adoptionVersion
    if (!ownerId || !adoptionAuth.isTokenValid() || adoptionAuth.user?.role !== 'User' ||
      adoptionProjects.current?.id !== projectId.value || adoptionProjects.current?.userId !== ownerId ||
      identityReadOwner !== ownerId || identityReadToken !== adoptionAuth.token ||
      !chapterReadFresh.value || !record || record.id !== chapterId.value ||
      record.storyProjectId !== projectId.value || version == null || !Number.isInteger(version) ||
      version < 0 || version > 0xffffffff) return undefined
    return { ownerId, projectId: projectId.value, chapterId: chapterId.value,
      chapterVersion: version, epoch: identityScopeVersion.value }
  }

  const roleCanAdopt = computed(() => draftStatusKnown.value && !draftStatusError.value && !!readIdentityScope() &&
    !saving.value && !editingSection.value && !!roleAdoptionPin(chapter.value, draftTask.value))
  const rolePlaceBusy = ref(false)
  const rolePlaceMessage = ref('')
  const rolePlaceForm = reactive<RolePlacementMaterial>({ title: '', goal: '', summary: '' })
  const rolePlaceVisible = ref(false)
  const currentRolePlacePin = computed(() => !!readIdentityScope() && !saving.value && !editingSection.value &&
    !adoptDraftLoading.value && !generateDraftLoading.value ? rolePlacementPin(chapter.value) : undefined)
  const roleCanPlaceNext = computed(() => !!currentRolePlacePin.value && !rolePlaceBusy.value)
  const roleNextChapterId = computed(() => {
    const current = chapter.value
    return current && roleContinuation.value && !!readIdentityScope() && current.managedPublicationState === 'published' &&
      validRoleGuid(current.roleSelectionId) && validRoleGuid(current.roleContinuationNextChapterId)
      ? current.roleContinuationNextChapterId : undefined
  })
  let placementScope: { scope: IdentityScope; pin: NonNullable<ReturnType<typeof rolePlacementPin>>; token: string } | undefined
  watch([projectId, chapterId, () => adoptionAuth.user?.id, () => adoptionAuth.token], () => {
    placementScope = undefined
    rolePlaceVisible.value = false
    rolePlaceBusy.value = false
    rolePlaceMessage.value = ''
  }, { flush: 'sync' })

  function openRolePlacement() {
    const scope = readIdentityScope(), pin = currentRolePlacePin.value, token = adoptionAuth.token
    if (!scope || !pin || !token || !roleCanPlaceNext.value) return
    placementScope = { scope, pin, token }
    Object.assign(rolePlaceForm, { title: '', goal: '', summary: '' })
    rolePlaceMessage.value = ''
    rolePlaceVisible.value = true
  }

  async function submitRolePlacement(): Promise<string | undefined> {
    const expected = placementScope, material = rolePlacementMaterial(rolePlaceForm), currentChapter = chapter.value
    if (!expected || !material || !currentChapter || !rolePlaceVisible.value || rolePlaceBusy.value) {
      rolePlaceMessage.value = '请填写明确的下一章标题、目标和概要。'
      return undefined
    }
    const { scope, pin, token } = expected
    const epoch = adoptScopeEpoch, readEpoch = loadVersion
    const sameScope = () => epoch === adoptScopeEpoch && projectId.value === scope.projectId &&
      chapterId.value === scope.chapterId && adoptionAuth.user?.id === scope.ownerId &&
      adoptionAuth.token === token
    const stillCurrent = () => sameScope() && readEpoch === loadVersion && !!readIdentityScope() &&
      readIdentityScope()!.epoch === scope.epoch && sameRolePin(currentRolePlacePin.value, pin)
    if (!stillCurrent()) { rolePlaceMessage.value = '前章已变化，请刷新核对已选定稿后再操作。'; return undefined }
    rolePlaceBusy.value = true
    rolePlaceMessage.value = ''
    const key = `musespace-role-place:${scope.ownerId}:${scope.projectId}:${scope.chapterId}:${pin.expectedSelectionId}`
    try {
      if (!navigator.locks) throw Error('cannot verify one-attempt placement')
      const response = await submitManagedAdoptionOnce(key, (name, body) => navigator.locks.request(name, body),
        localStorage, stillCurrent, () => placeNextRoleChapter(scope.projectId, scope.chapterId, token, { ...pin, ...material }))
      if (!sameScope() || readEpoch !== loadVersion) return undefined
      if (!validRoleGuid(response.id) || response.id === currentChapter.id ||
        response.storyProjectId !== scope.projectId || response.storyOutlineId !== currentChapter.storyOutlineId ||
        response.number !== currentChapter.number + 1 || !roleContinuationEnabled(response) ||
        (response.firstCaseNativeDraft === true) !== (currentChapter.firstCaseNativeDraft === true) ||
        response.status !== 0 || !!response.draftText || !!response.finalText || !!response.lastDraftTaskId) throw Error('placement unconfirmed')
      const readback = await getChapter(scope.projectId, response.id)
      if (!sameScope() || readEpoch !== loadVersion) return undefined
      if (readback.id !== response.id || readback.storyProjectId !== scope.projectId ||
        readback.storyOutlineId !== currentChapter.storyOutlineId || readback.number !== response.number ||
        !roleContinuationEnabled(readback) ||
        (readback.firstCaseNativeDraft === true) !== (currentChapter.firstCaseNativeDraft === true) ||
        readback.title !== material.title || readback.goal !== material.goal ||
        readback.summary !== material.summary || readback.status !== 0 || !!readback.draftText ||
        !!readback.finalText || !!readback.lastDraftTaskId) throw Error('placement readback unconfirmed')
      await load()
      if (!sameScope() || !chapterReadFresh.value) return undefined
      // Require authoritative parent readback rather than accepting an arbitrary same-number row.
      if (roleNextChapterId.value !== readback.id) throw Error('placement parent readback unconfirmed')
      rolePlaceVisible.value = false
      placementScope = undefined
      toast.success('下一章已放置；请核对继承的角色 ID 并确认本章动作，生成不会自动启动。')
      return readback.id
    } catch {
      if (sameScope()) {
        await load().catch(() => undefined)
        if (sameScope()) {
          rolePlaceVisible.value = false
          rolePlaceMessage.value = '放置结果待核，请只读取原已选前章与服务器返回的下一章；不会重复提交。'
          placementScope = undefined
        }
      }
      return undefined
    } finally {
      if (sameScope()) rolePlaceBusy.value = false
    }
  }

  async function saveIdentityPolicy(expected: IdentityScope, policy: ChapterIdentityPolicy): Promise<boolean> {
    if (saving.value || editingSection.value || !chapter.value || !identityEditable(chapter.value) ||
      draftTask.value || draftSubmitting.value || privateSubmitLatched.value ||
      (policy.version === 2 && (!roleIdentityPrototypeEligible(chapter.value) || !draftStatusKnown.value || draftStatusError.value)) ||
      (chapter.value.identityPolicy?.version === 2 && policy.version !== 2) ||
      (nativeRoleEvidenceEnabled(chapter.value) && policy.version !== 2)) return false
    const payload = identityUpdate(expected, readIdentityScope(), policy)
    if (!payload) return false
    const current = () => identityScopeEpoch === expected.epoch && adoptionAuth.user?.id === expected.ownerId &&
      projectId.value === expected.projectId && chapterId.value === expected.chapterId
    saving.value = true
    try {
      const updated = await updateChapter(expected.projectId, expected.chapterId, payload)
      if (!current()) return false
      if (!isIdentityReceipt(updated, expected, policy)) {
        await load()
        return false
      }
      // Confirm the server's persisted canonical policy and fresh xmin with an ordinary chapter GET.
      await load()
      if (!current()) return false
      if (!chapterReadFresh.value || !chapter.value || chapter.value.adoptionVersion !== updated.adoptionVersion ||
        chapter.value.identityPolicySha256 !== updated.identityPolicySha256 ||
        !isIdentityReceipt(chapter.value, expected, policy)) return false
      return true
    } catch {
      if (current()) await load()
      return false
    } finally {
      saving.value = false
    }
  }

  // 本地编辑表单
  const metaForm = reactive({ title: '', goal: '', summary: '', status: 0 })
  const planForm = reactive({
    conflict: '',
    emotionCurve: '',
    keyCharacterIds: [] as string[],
    mustIncludePoints: [] as string[],
    planEventTags: '',
    eventMechanism: '',
    targetWordCountMin: undefined as number | undefined,
    targetWordCountMax: undefined as number | undefined,
    allowedRevealLevel: undefined as number | undefined,
    pointInput: '',
    pointPrefix: '',
  })
  const draftForm = reactive({ draftText: '' })
  const finalForm = reactive({ finalText: '' })
  const disclosures = ref<NonNullable<GenerateChapterDraftRequest['disclosures']>>([])
  const referenceForm = reactive({
    text: '',
    focus: 'Emotion',
    strength: 'Medium',
  })

  function clearBodyEditors() {
    if (editingSection.value === 'draft' || editingSection.value === 'final') editingSection.value = null
    draftForm.draftText = ''
    finalForm.finalText = ''
  }

  async function load() {
    const version = ++loadVersion
    // Keep the current view during a soft refresh, and revoke its adoption proof until readback.
    chapterReadFresh.value = false
    const pid = projectId.value
    const cid = chapterId.value
    const ownerAtRead = adoptionAuth.user?.id
    const tokenAtRead = adoptionAuth.token
    chapterLoadError.value = false
    if (!chapter.value) loading.value = true
    let chapterData: ChapterResponse
    try {
      chapterData = await getChapter(pid, cid)
    } catch {
      if (version !== loadVersion) return
      loading.value = false
      if (chapter.value?.firstCaseNativeDraft || chapter.value?.managedPublication) {
        chapter.value = null
        clearBodyEditors()
      }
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
    if (chapterData.protectedDraftWithheld) clearBodyEditors()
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

    checks.value = []
    checksFailed.value = false
    void getChapterChecks(pid, cid)
      .then((result) => {
        if (version === loadVersion) checks.value = result
      })
      .catch(() => { if (version === loadVersion) checksFailed.value = true })

    if (version === loadVersion && pid === projectId.value && cid === chapterId.value &&
      chapterData.storyProjectId === pid && chapterData.id === cid &&
      ownerAtRead === adoptionAuth.user?.id && tokenAtRead === adoptionAuth.token) {
      identityReadOwner = ownerAtRead
      identityReadToken = tokenAtRead
      chapterReadFresh.value = true
    }
  }

  function startEdit(section: EditableSection) {
    if (!chapter.value || saving.value) return
    if ((chapter.value.firstCaseNativeDraft || chapter.value.protectedDraftWithheld ||
        ['published', 'savedUnpublished'].includes(chapter.value.managedPublicationState ?? '')) && (section === 'draft' || section === 'final')) return
    if (nativeRoleEvidenceEnabled(chapter.value)) return
    if (rolePrototype.value && (section !== 'meta' || rolePrototypeLocked.value || !roleIdentityPrototypeEligible(chapter.value))) return
    if (editingSection.value) {
      toast.error('请先保存或取消当前编辑。')
      return
    }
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
      planForm.planEventTags = chapter.value.planEventTags ?? ''
      planForm.eventMechanism = chapter.value.eventMechanism ?? ''
      planForm.targetWordCountMin = chapter.value.targetWordCountMin ?? undefined
      planForm.targetWordCountMax = chapter.value.targetWordCountMax ?? undefined
      planForm.allowedRevealLevel = chapter.value.allowedRevealLevel
      planForm.pointInput = ''
      planForm.pointPrefix = ''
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
    if (!v) return true
    const point = planForm.pointPrefix + v
    if (/^【(?:章末)?逐字】\s*(?:【(?:章末)?逐字】|$)/.test(point)) {
      toast.error('逐字要求请只填写原句，核验方式选择一次即可。')
      return false
    }
    if (!planForm.pointPrefix && /^(本章)?(无|不|未|禁止|不要)/.test(v)) {
      toast.error('这条像否定要求，请先在左侧选择「否定约束（本章不出现）」再添加，否则评审会要求正面引文。')
      return false
    }
    if (point.startsWith('【章末逐字】') && planForm.mustIncludePoints.some(p => p.trimStart().startsWith('【章末逐字】'))) {
      toast.error('请先移除已有的章末逐字要求。')
      return false
    }
    planForm.mustIncludePoints.push(point)
    planForm.pointPrefix = ''
    planForm.pointInput = ''
    return true
  }
  function removePlanPoint(idx: number) {
    planForm.mustIncludePoints.splice(idx, 1)
  }

  async function saveEdit() {
    if (!chapter.value || !editingSection.value || saving.value) return
    if ((chapter.value.firstCaseNativeDraft || chapter.value.protectedDraftWithheld ||
        ['published', 'savedUnpublished'].includes(chapter.value.managedPublicationState ?? '')) &&
        (editingSection.value === 'draft' || editingSection.value === 'final')) return
    if (rolePrototype.value && (editingSection.value !== 'meta' || rolePrototypeLocked.value || !roleIdentityPrototypeEligible(chapter.value))) return
    if (editingSection.value === 'plan' && !addPlanPoint()) return
    if (editingSection.value === 'plan') {
      const { targetWordCountMin: wMin, targetWordCountMax: wMax } = planForm
      if ((wMin != null && (!Number.isFinite(wMin) || wMin < 1)) ||
          (wMax != null && (!Number.isFinite(wMax) || wMax < 1)) ||
          (wMin != null && wMax != null && wMin > wMax)) {
        toast.error('目标字数区间无效：下限须为正数且不大于上限。')
        return
      }
    }
    const pid = projectId.value
    const cid = chapterId.value
    const isPrototypeMeta = rolePrototype.value && editingSection.value === 'meta'
    saving.value = true
    const payload: UpdateChapterRequest = {}
    if (editingSection.value === 'meta') {
      payload.title = metaForm.title || undefined
      payload.goal = metaForm.goal || undefined
      payload.summary = metaForm.summary || undefined
      if (!chapter.value.firstCaseNativeDraft && !rolePrototype.value) payload.status = metaForm.status
    } else if (editingSection.value === 'plan') {
      payload.conflict = planForm.conflict
      payload.emotionCurve = planForm.emotionCurve
      payload.keyCharacterIds = [...planForm.keyCharacterIds]
      payload.mustIncludePoints = [...planForm.mustIncludePoints]
      payload.planEventTags = planForm.planEventTags
      payload.eventMechanism = planForm.eventMechanism
      payload.targetWordCountMin = planForm.targetWordCountMin
      payload.targetWordCountMax = planForm.targetWordCountMax
      payload.allowedRevealLevel = planForm.allowedRevealLevel
    } else if (editingSection.value === 'draft') {
      payload.draftText = draftForm.draftText
    } else if (editingSection.value === 'final') {
      payload.finalText = finalForm.finalText
    }
    try {
      const updated = await updateChapter(pid, cid, payload)
      if (pid !== projectId.value || cid !== chapterId.value) return
      // round4 字数落库回读校验：回读值与输入不一致不假报成功（曾输入3500/4000仍显示2000–3000）
      if (editingSection.value === 'plan' &&
          ((payload.targetWordCountMin != null && updated.targetWordCountMin !== payload.targetWordCountMin) ||
           (payload.targetWordCountMax != null && updated.targetWordCountMax !== payload.targetWordCountMax))) {
        chapter.value = updated
        toast.error(`字数区间未落库：输入 ${payload.targetWordCountMin}–${payload.targetWordCountMax}，回读 ${updated.targetWordCountMin ?? '未设'}–${updated.targetWordCountMax ?? '未设'}，请重试。`)
        return
      }
      chapter.value = updated
      editingSection.value = null
      if (isPrototypeMeta) await load() // Fresh GET also refreshes the scoped, default-off configuration allowance.
      toast.success('保存成功')
    } catch {
      // handled
    } finally {
      saving.value = false
    }
  }

  // ── 自动规划 ────────────────────────────────────────────────
  async function triggerAutoPlan() {
    if (chapter.value?.firstCaseNativeDraft || rolePrototype.value || autoPlanLoading.value) return
    autoPlanLoading.value = true
    try {
      await autoPlanChapter(projectId.value, chapterId.value)
      toast.success('已提交自动规划任务，请稍候...')
    } catch {
      autoPlanLoading.value = false
    }
  }

  // ── 草稿生成 ────────────────────────────────────────────────
  async function recoverDraftRequest(attempts = 1) {
    const requestId = pendingDraftRequestId.value
    if (!requestId || draftRequestChecking.value) return
    const version = ++draftStatusVersion
    const pid = projectId.value
    const cid = chapterId.value
    const key = draftReceiptKey()
    draftTask.value = null
    draftRequestChecking.value = true
    try {
      for (let attempt = 0; attempt < attempts && version === draftStatusVersion; attempt++) {
        try {
          const task = await getChapterDraftRequest(pid, cid, requestId)
          if (version !== draftStatusVersion || key !== draftReceiptKey()) return
          if (task.requestId !== requestId || task.chapterId !== cid) return
          confirmDraftRequest(key, task)
          draftTask.value = task
          void load()
          void refreshDraftTask(task.id)
          return
        } catch {
          if (attempt + 1 < attempts) await new Promise((resolve) => setTimeout(resolve, 750))
        }
      }
    } finally {
      if (key === draftReceiptKey()) draftRequestChecking.value = false
    }
  }

  function clearDraftRequest(key: string) {
    pendingDraftRequestId.value = undefined
    generationRequestId = undefined
    try { localStorage.removeItem(key) } catch { /* Persisted key can still be read on reload. */ }
  }

  function confirmDraftRequest(key: string, task: ChapterDraftTask) {
    if (task.status === 'Pending' || task.status === 'Running') {
      pendingDraftRequestId.value = undefined
      generationRequestId = undefined
    } else clearDraftRequest(key)
  }

  async function refreshDraftTask(taskId?: string) {
    if (pendingDraftRequestId.value) return recoverDraftRequest()
    if (generateDraftTimer) clearTimeout(generateDraftTimer)
    const version = ++draftStatusVersion
    try {
      const task = await getChapterDraftTask(projectId.value, chapterId.value, taskId)
      if (version !== draftStatusVersion) return
      const previous = draftTask.value
      draftTask.value = task
      if (task?.requestId && (task.status === 'Completed' || task.status === 'Failed')) {
        const key = draftReceiptKey()
        try { if (localStorage.getItem(key) === task.requestId) localStorage.removeItem(key) }
        catch { /* Reload can still read the exact terminal response. */ }
      }
      draftStatusError.value = false
      draftStatusKnown.value = true
      if (task?.status === 'Completed' && previous && (previous.id !== task.id || previous.status !== 'Completed'
          || (previous.postProcessingPending && !task.postProcessingPending)))
        void load()
    } catch {
      if (version !== draftStatusVersion) return
      draftStatusError.value = true
      draftStatusKnown.value = false
    } finally {
      if (version === draftStatusVersion && (draftActive.value || draftTask.value?.postProcessingPending || draftStatusError.value)) {
        generateDraftTimer = setTimeout(() => void refreshDraftTask(taskId ?? draftTask.value?.id),
          draftStatusError.value || draftTask.value?.status === 'Completed' ? 5000 : 2000)
      }
    }
  }

  const abandoningTask = ref(false)
  async function abandonFailedDraftTask() {
    if (!draftTask.value || abandoningTask.value) return
    abandoningTask.value = true
    try {
      draftTask.value = await abandonChapterDraftTask(projectId.value, chapterId.value, draftTask.value.id)
      toast.success('已放弃失败任务，本章可重新生成；失败记录保留在生成历史中。')
    } catch {
      toast.error('放弃失败，请先核对原任务状态。')
      void refreshDraftTask(draftTask.value.id)
    } finally { abandoningTask.value = false }
  }

  const taskRecovery = ref<TaskRecovery | null>(null)
  const recoveryBusy = ref(false)
  async function refreshTaskRecovery() {
    if (!draftTask.value) { taskRecovery.value = null; return }
    try { taskRecovery.value = await recheckTaskRecovery(projectId.value, chapterId.value, draftTask.value.id) }
    catch { taskRecovery.value = null }
  }
  async function runRecoveryAction(action: 'safe-retry' | 'restore-saved' | 'confirm-failed-regenerate') {
    if (!draftTask.value || recoveryBusy.value) return
    if (action === 'confirm-failed-regenerate' && !window.confirm('确认旧任务失败并重新生成？旧结果会归档保留，定稿不会被覆盖。')) return
    recoveryBusy.value = true
    try {
      taskRecovery.value = await taskRecoveryAction(projectId.value, chapterId.value, draftTask.value.id, action, taskRecovery.value?.rowVersion)
      toast.success(taskRecovery.value.message)
      await refreshDraftTask(taskRecovery.value.newTaskId ?? draftTask.value.id)
      await load()
    } catch { toast.error('操作未完成，状态可能已变化，请先重查。'); await refreshTaskRecovery() }
    finally { recoveryBusy.value = false }
  }
  watch(draftTask, () => { void refreshTaskRecovery() })

  const finalVersions = ref<ChapterFinalVersion[]>([])
  async function loadFinalVersions() {
    try { finalVersions.value = await listChapterFinalVersions(projectId.value, chapterId.value) }
    catch { finalVersions.value = [] }
  }

  function refreshDraftTaskOnVisible() {
    if (document.visibilityState === 'visible'
      && (draftActive.value || draftTask.value?.postProcessingPending || draftStatusError.value)) {
      void refreshDraftTask(draftTask.value?.id)
    }
  }

  async function refreshOriginalDraftReceipt() {
    const version = ++originalDraftReceiptVersion
    const id = requestedDraftTaskId.value
    const pid = projectId.value
    const cid = chapterId.value
    originalDraftReceiptState.value = id && pid && cid ? 'checking' : null
    if (!id || !pid || !cid) return

    try {
      const original = await getChapterDraftTask(pid, cid, id)
      if (version !== originalDraftReceiptVersion) return
      // The exact-task GET is independently project/chapter-scoped on the server.
      if (!original || original.id.toLowerCase() !== id ||
        original.chapterId.toLowerCase() !== cid.toLowerCase()) {
        originalDraftReceiptState.value = 'unavailable'
        return
      }
      originalDraftReceiptState.value = original.status === 'Failed' &&
        original.failureCode === PROTECTED_PHYSICAL_HOLD ? 'hold' : null
    } catch {
      if (version === originalDraftReceiptVersion) originalDraftReceiptState.value = 'unavailable'
    }
  }

  async function triggerGenerateDraft() {
    if (saving.value || draftRetryBlocked.value || pendingDraftRequestId.value || chapter.value?.identityPolicyStale === true || chapter.value?.firstCaseNativeDraft || chapter.value?.privateRecoveryParentTaskId || originalDraftReceiptState.value || generateDraftLoading.value || editingSection.value || autoPlanLoading.value) return
    if (rolePrototype.value && (rolePrototypeGenerationBlocked.value || !readIdentityScope() || chapter.value?.identityPolicyStale !== false || !chapter.value?.identityPolicySha256)) return
    if (goalMissing.value) {
      startEdit('meta')
      toast.error('请先填写并保存本章目标。')
      return
    }
    const pid = projectId.value
    const cid = chapterId.value
    const receiptKey = draftReceiptKey()
    const privateSubmit = singleAttemptRequired.value
    const bounds = (rolePrototype.value ? [] : disclosures.value).map(({ actor, knowledge, expression, readerLimit }) => ({
      actor: actor.trim(), knowledge: knowledge.trim(), expression: expression.trim(), readerLimit: readerLimit.trim(),
    }))
    if (bounds.some(row => !row.actor || row.actor.length > 80 ||
      [row.knowledge, row.expression, row.readerLimit].some(x => !x || x.length > 600))) {
      toast.error('请补全本章信息边界或移除空行。角色名限 80 字，其他每项限 600 字。')
      return
    }
    draftSubmitting.value = true
    generationRequestId ??= crypto.randomUUID()
    try {
      const payload: GenerateChapterDraftRequest = { requestId: generationRequestId }
      if (bounds.length) payload.disclosures = bounds
      const referenceText = rolePrototype.value ? '' : referenceForm.text.trim()
      if (referenceText) {
        payload.referenceText = referenceText
        payload.referenceFocus = referenceForm.focus
        payload.referenceStrength = referenceForm.strength
      }
      let submitted: Awaited<ReturnType<typeof generateChapterDraft>>
      if (privateSubmit) {
        const lockApi = navigator.locks
        if (!lockApi) { privateSubmitLatched.value = true; toast.error('不能确认安全提交，仅查询原任务。'); return }
        const lock = privateSubmitKey()
        const reply = await lockApi.request(lock, async () => {
          if (localStorage.getItem(lock)) return null
          localStorage.setItem(lock, payload.requestId!)
          if (localStorage.getItem(lock) !== payload.requestId) throw new Error('single submit marker not confirmed')
          privateSubmitLatched.value = true
          return generateChapterDraft(pid, cid, { requestId: payload.requestId })
        })
        if (!reply) {
          privateSubmitLatched.value = true
          pendingDraftRequestId.value = localStorage.getItem(lock) ?? undefined
          await recoverDraftRequest()
          return
        }
        submitted = reply
      } else {
        const reserve = () => {
          const existing = localStorage.getItem(receiptKey)
          if (existing) return existing
          localStorage.setItem(receiptKey, payload.requestId!)
          return localStorage.getItem(receiptKey)
        }
        const reserved = navigator.locks ? await navigator.locks.request(receiptKey, reserve) : reserve()
        if (receiptKey !== draftReceiptKey()) return
        if (!reserved) throw new Error('Draft request marker unavailable')
        pendingDraftRequestId.value = reserved
        if (reserved !== payload.requestId) {
          await recoverDraftRequest(3)
          return
        }
        submitted = await generateChapterDraft(pid, cid, payload)
      }
      if (receiptKey !== draftReceiptKey()) return
      if (submitted.requestId !== payload.requestId || submitted.chapterId !== cid) throw new Error('Unconfirmed draft request')
      confirmDraftRequest(receiptKey, submitted)
      draftTask.value = submitted
      if (draftActive.value) toast.success('已提交草稿生成任务')
      if (submitted.status === 'Completed') void load()
      await refreshDraftTask(submitted.id)
    } catch (error) {
      if (receiptKey === draftReceiptKey()) {
        if (privateSubmit && privateSubmitLatched.value) pendingDraftRequestId.value = generationRequestId
        const status = (error as { response?: { status?: number } })?.response?.status
        if (!privateSubmit && (status === 400 || status === 422)) {
          clearDraftRequest(receiptKey)
          toast.error('本章请求未通过检查，请核对章节设置。')
        } else if (pendingDraftRequestId.value) await recoverDraftRequest(3)
        else toast.error('无法保存请求编号，本次生成未提交。')
      }
    } finally {
      if (pid === projectId.value && cid === chapterId.value) draftSubmitting.value = false
    }
  }

  // ── 草稿修改 ────────────────────────────────────────────────
  async function triggerRevision() {
    if (chapter.value?.firstCaseNativeDraft || rolePrototype.value || revisionLoading.value) return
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
  async function adoptDraft(overrideExisting: boolean, nativeCandidate?: { taskId: string; chapterVersion: number }) {
    if (!chapter.value || adoptDraftLoading.value) return
    const scope = chapter.value
    const scopedRole = rolePrototype.value && scope.firstCaseNativeDraft !== true
    const nativeRole = nativeRoleEvidenceEnabled(scope)
    if (scope.firstCaseNativeDraft && rolePrototype.value && !nativeRole) return
    if (nativeRole && !nativeIdentityConfirmed(scope)) return
    if (scopedRole && (!roleCanAdopt.value || overrideExisting || nativeCandidate)) return
    if (scope.firstCaseNativeDraft && (!chapterReadFresh.value || !scope.managedPublication ||
      !scope.managedPublicationCanAdopt || overrideExisting || !nativeCandidate ||
      (nativeRole && (scope.managedPublicationState !== 'ready' || !!scope.finalText)) ||
      nativeCandidate.taskId !== scope.lastDraftTaskId || nativeCandidate.chapterVersion !== scope.adoptionVersion)) return
    if (!scope.draftText || scope.draftText.trim().length === 0) {
      toast.error('草稿为空，无法采用')
      return
    }
    const pin = scopedRole ? roleAdoptionPin(scope, draftTask.value) : scope.managedPublication &&
      scope.lastDraftTaskId && scope.draftTextHash && scope.adoptionVersion
      ? { expectedTaskId: scope.lastDraftTaskId, expectedDraftHash: scope.draftTextHash, expectedChapterVersion: scope.adoptionVersion }
      : undefined
    if (scopedRole && !pin) return
    if (scope.managedPublication && (!pin || overrideExisting)) {
      toast.error('没有可核对的待采用版本，请查看原任务')
      return
    }
    const pid = projectId.value, cid = chapterId.value, owner = adoptionAuth.user?.id, token = adoptionAuth.token
    const epoch = adoptScopeEpoch, readEpoch = loadVersion
    const stillInScope = () => epoch === adoptScopeEpoch && pid === projectId.value && cid === chapterId.value &&
      owner === adoptionAuth.user?.id && token === adoptionAuth.token
    const stillCurrent = () => {
      const ch = chapter.value
      return stillInScope() && readEpoch === loadVersion && chapterReadFresh.value && !!ch &&
        ch.id === cid && ch.storyProjectId === pid && ch.managedPublication === true &&
        ch.managedPublicationCanAdopt === true && ch.lastDraftTaskId === pin?.expectedTaskId &&
        ch.draftTextHash === pin?.expectedDraftHash && ch.adoptionVersion === pin?.expectedChapterVersion &&
        !!owner && !!token && adoptionAuth.isTokenValid() && adoptionProjects.current?.id === pid &&
        adoptionProjects.current.userId === owner &&
        (!scopedRole || (roleCanAdopt.value && sameRolePin(roleAdoptionPin(ch, draftTask.value), pin))) &&
        (!nativeRole || (nativeIdentityConfirmed(ch) && nativeRoleEvidenceEnabled(ch) &&
          ch.managedPublicationState === 'ready' && !ch.finalText)) &&
        (!scope.firstCaseNativeDraft || (nativeCandidate?.taskId === ch.lastDraftTaskId &&
          nativeCandidate?.chapterVersion === ch.adoptionVersion))
    }
    adoptDraftLoading.value = true
    const key = pin ? `musespace-adopt:${pid}:${cid}:${pin.expectedTaskId}:${pin.expectedChapterVersion}` : null
    try {
      let res: AdoptDraftResponse
      if (key && pin) {
        if (!navigator.locks || !token || !stillCurrent()) throw Error('cannot verify a one-attempt adoption')
        res = await submitManagedAdoptionOnce(key, (name, body) => navigator.locks.request(name, body),
          localStorage, stillCurrent, () => adoptManagedChapterDraft(pid, cid, token, pin))
      } else {
        if (scopedRole || scope.firstCaseNativeDraft || !stillInScope()) return
        res = await adoptChapterDraft(pid, cid, overrideExisting)
      }
      // A late response may not update a different chapter or account, including a switch away and back.
      if (!stillInScope() || readEpoch !== loadVersion) return
      if (chapter.value?.id === cid && chapter.value.storyProjectId === pid && res.status !== undefined) {
        chapter.value = { ...chapter.value, status: res.status }
      }
      adoptDraftConfirmVisible.value = false
      adoptDraftConfirmInfo.value = null
      await load()
      if (stillInScope() && (scopedRole || nativeRole)) {
        const readback = chapter.value
        if (!pin || !chapterReadFresh.value || !readback || !roleContinuationEnabled(readback) ||
          (nativeRole && (!nativeRoleEvidenceEnabled(readback) || !nativeIdentityConfirmed(readback))) ||
          readback.managedPublicationState !== 'published' || !validRoleGuid(readback.roleSelectionId) ||
          readback.lastDraftTaskId !== pin?.expectedTaskId || readback.draftTextHash !== pin.expectedDraftHash ||
          readback.adoptionVersion === pin.expectedChapterVersion || readback.finalText !== scope.draftText)
          { toast.error('采用结果待核，请只查看原任务与定稿；不会重复提交。'); return }
      }
      if (stillInScope()) toast.success(`已采用为定稿（${res.finalLength} 字）`)
    } catch (err: unknown) {
      if (!stillInScope() || readEpoch !== loadVersion) return
      if (scope.managedPublication) {
        await load().catch(() => undefined)
        if (stillInScope()) toast.error('采用未确认，请查看原任务和本章定稿；不会重复提交')
        return
      }
      const e = err as { response?: { status?: number; data?: { data?: AdoptDraftResponse } } }
      if (e.response?.status === 409 && e.response.data?.data) {
        adoptDraftConfirmInfo.value = e.response.data.data
        adoptDraftConfirmVisible.value = true
      } else {
        toast.error('采用失败')
      }
    } finally {
      if (stillInScope()) adoptDraftLoading.value = false
    }
  }

  function triggerAdoptDraft(nativeCandidate?: { taskId: string; chapterVersion: number }) {
    void adoptDraft(false, nativeCandidate)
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

  watch([projectId, chapterId, () => adoptionAuth.user?.id], ([pid]) => {
    if (generateDraftTimer) clearTimeout(generateDraftTimer)
    ++draftStatusVersion
    generationRequestId = undefined
    draftRequestChecking.value = false
    try { pendingDraftRequestId.value = localStorage.getItem(draftReceiptKey()) ?? undefined }
    catch { pendingDraftRequestId.value = undefined }
    disclosures.value = []
    draftTask.value = null
    draftStatusKnown.value = false
    draftSubmitting.value = false
    checks.value = []
    chapter.value = null
    editingSection.value = null
    clearBodyEditors()
    loading.value = true
    void load()
    void refreshDraftTask()
    void agentProgress.joinProject(pid)
  }, { immediate: true })

  watch(singleAttemptRequired, (required) => {
    if (!required || pendingDraftRequestId.value) return
    try {
      pendingDraftRequestId.value = localStorage.getItem(privateSubmitKey()) ?? undefined
      if (pendingDraftRequestId.value) void recoverDraftRequest()
    } catch { /* Protected submission remains latched. */ }
  })

  // Invalidate synchronously on scope change, including switching away and back to the same row.
  watch([projectId, chapterId, requestedDraftTaskId], () => void refreshOriginalDraftReceipt(),
    { immediate: true, flush: 'sync' })

  watch(loading, (pending, _, onCleanup) => {
    slowLoading.value = false
    if (!pending) return
    const timer = setTimeout(() => { slowLoading.value = true }, 3000)
    onCleanup(() => clearTimeout(timer))
  }, { immediate: true })

  onUnmounted(() => {
    ++adoptScopeEpoch
    ++identityScopeEpoch
    ++loadVersion
    ++draftStatusVersion
    ++originalDraftReceiptVersion
    document.removeEventListener('visibilitychange', refreshDraftTaskOnVisible)
    if (autoPlanTimer) clearTimeout(autoPlanTimer)
    if (generateDraftTimer) clearTimeout(generateDraftTimer)
  })

  return {
    chapter,
    pendingDraftRequestId, draftRequestChecking, recoverDraftRequest, draftRetryBlocked,
    characters,
    charactersLoaded,
    outline,
    outlineLoading,
    characterMap,
    consistencySuggestions, unattributed, checksFailed, retryChecks: load,
    loading,
    slowLoading,
    chapterLoadError,
    chapterReadFresh,
    rolePrototype,
    rolePrototypeLocked,
    rolePrototypeGenerationBlocked,
    roleContinuation,
    roleCanAdopt,
    roleCanPlaceNext,
    roleNextChapterId,
    rolePlaceVisible,
    rolePlaceBusy,
    rolePlaceMessage,
    rolePlaceForm,
    openRolePlacement,
    submitRolePlacement,
    readIdentityScope,
    saveIdentityPolicy,
    retryChapterLoad: load,
    saving,
    editingSection,
    metaForm,
    planForm,
    draftForm,
    finalForm,
    disclosures,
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
    privateSubmitLatched,
    originalDraftReceiptState,
    refreshOriginalDraftReceipt,
    goalMissing,
    draftTask,
    draftStatusError,
    refreshDraftTask,
    abandoningTask,
    abandonFailedDraftTask,
    taskRecovery,
    recoveryBusy,
    refreshTaskRecovery,
    runRecoveryAction,
    finalVersions,
    loadFinalVersions,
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
