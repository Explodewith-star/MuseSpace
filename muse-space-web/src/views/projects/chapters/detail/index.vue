<script setup lang="ts">
import { ref, computed, watch } from 'vue'
import { useRouter, useRoute } from 'vue-router'
import AppButton from '@/components/base/AppButton.vue'
import AppBadge from '@/components/base/AppBadge.vue'
import AppInput from '@/components/base/AppInput.vue'
import AppTextarea from '@/components/base/AppTextarea.vue'
import AppSkeleton from '@/components/base/AppSkeleton.vue'
import AppCard from '@/components/base/AppCard.vue'
import AppConfirm from '@/components/base/AppConfirm.vue'
import AppModal from '@/components/base/AppModal.vue'
import AppSelect from '@/components/base/AppSelect.vue'
import ChapterExportDialog from '../ChapterExportDialog.vue'
import GenerationProgress from '@/components/base/GenerationProgress.vue'
import ChapterEventsPanel from './ChapterEventsPanel.vue'
import ChapterDraftTracePanel from './ChapterDraftTracePanel.vue'
import ChapterDraftRecoveryPanel from './ChapterDraftRecoveryPanel.vue'
import FirstCaseChapterOnePreparedStatusPanel from './FirstCaseChapterOnePreparedStatusPanel.vue'
import FirstCaseOriginalDraftTrial from './FirstCaseOriginalDraftTrial.vue'
import ChapterIdentityPolicyPanel from './ChapterIdentityPolicyPanel.vue'
import FirstCaseNativeDraftPanel from './FirstCaseNativeDraftPanel.vue'
import ProtectedAuthorManuscriptPanel from './ProtectedAuthorManuscriptPanel.vue'
import MixedContinuationPreviewPanel from './MixedContinuationPreviewPanel.vue'
import { validNativePage, type NativePage } from '@/api/first-case-native-draft-contract'
import { originalDraftTrialEnabled } from '@/api/first-case-original-draft'
import { chapterOneStatusEnabled } from '@/api/first-case-ch1-material-status'
import type { PreparedPageClues } from '@/api/first-case-ch1-prepared-page'
import { useAuthStore } from '@/store/modules/auth'
import { useProjectStore } from '@/store/modules/project'
import { initChapterDetailState, CHAPTER_STATUS_LABELS, CHAPTER_STATUS_VARIANTS } from './hooks'
import { nativeIdentityConfirmed, nativeRoleEvidenceEnabled } from './roleContinuation'
import { failureGuidance } from './failureGuidance'

const router = useRouter()
const route = useRoute()

const draftExpanded = ref(false)
const finalExpanded = ref(false)
const exportModalOpen = ref(false)

// ── 字数目标区间与偏差 ──
function countWords(text?: string | null): number {
  return (text ?? '').replace(/\s/g, '').length
}
const draftWordCount = computed(() => countWords(chapter.value?.draftText))
const finalWordCount = computed(() => countWords(chapter.value?.finalText))
const wordTargetLabel = computed(() => {
  const min = chapter.value?.targetWordCountMin
  const max = chapter.value?.targetWordCountMax
  if (!min && !max) return '未设置字数目标（在章节计划中设置目标区间）'
  return `目标 ${min ?? 0}–${max ?? '∞'} 字`
})
function wordDeviation(n: number): boolean {
  if (!n) return false
  const min = chapter.value?.targetWordCountMin
  const max = chapter.value?.targetWordCountMax
  return (!!min && n < min) || (!!max && n > max)
}

// ── 检测报告：忽略/确认（本地持久化，按建议 id） ──
const DISMISS_KEY = 'musespace-dismissed-checks'
const dismissedChecks = ref<Record<string, 'ignored' | 'confirmed'>>(
  (() => { try { return JSON.parse(localStorage.getItem(DISMISS_KEY) ?? '{}') } catch { return {} } })(),
)
const showDismissed = ref(false)
function setCheckState(id: string, state: 'ignored' | 'confirmed' | null) {
  const next = { ...dismissedChecks.value }
  if (state) next[id] = state
  else delete next[id]
  dismissedChecks.value = next
  try { localStorage.setItem(DISMISS_KEY, JSON.stringify(next)) } catch { /* ignore */ }
}
const visibleConsistency = computed(() =>
  consistencySuggestions.value.filter(s => showDismissed.value || !dismissedChecks.value[s.id]))
const dismissedCount = computed(() =>
  consistencySuggestions.value.filter(s => dismissedChecks.value[s.id]).length)
function locateExcerpt(excerpt?: string) {
  draftExpanded.value = true
  finalExpanded.value = true
  requestAnimationFrame(() => {
    const draftEl = document.getElementById('draft-text-content')
    const finalEl = document.getElementById('final-text-content')
    const el = excerpt && finalEl?.textContent?.includes(excerpt) && !draftEl?.textContent?.includes(excerpt)
      ? finalEl
      : draftEl ?? finalEl
    el?.scrollIntoView({ behavior: 'smooth', block: 'center' })
    if (el) {
      el.classList.add('text-content--flash')
      setTimeout(() => el.classList.remove('text-content--flash'), 2400)
    }
  })
}

const {
  chapter,
  characters,
  charactersLoaded,
  outline,
  outlineLoading,
  characterMap,
  consistencySuggestions, unattributed, checksFailed, retryChecks,
  loading,
  saving,
  editingSection,
  metaForm,
  planForm,
  draftForm,
  finalForm,
  startEdit,
  cancelEdit,
  saveEdit,
  togglePlanCharacter,
  addPlanPoint,
  removePlanPoint,
  triggerAutoPlan,
  disclosures,
  triggerGenerateDraft,
  autoPlanLoading,
  generateDraftLoading,
  privateSubmitLatched,
  originalDraftReceiptState,
  refreshOriginalDraftReceipt,
  goalMissing,
  draftTask,
  pendingDraftRequestId, draftRequestChecking, recoverDraftRequest, draftRetryBlocked,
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
  retryChapterLoad,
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
} = initChapterDetailState()

// 建议中心「定位原文」跳转：?locate=<摘录> 到达后展开正文滚动高亮
let locateHandledFor = ''
watch(chapter, (ch) => {
  const locate = route.query.locate
  if (!ch || typeof locate !== 'string' || !locate) return
  const key = `${ch.id}:${locate}`
  if (locateHandledFor === key) return
  locateHandledFor = key
  setTimeout(() => locateExcerpt(locate === '1' ? undefined : locate), 350)
})

const statusAuth = useAuthStore()
const statusProjects = useProjectStore()
const recoveryLatched = ref(false)
const recoveryPathActive = computed(() => !!chapter.value?.privateRecoveryParentTaskId || recoveryLatched.value)
watch(() => [route.params.id, route.params.chapterId, statusAuth.user?.id], () => { recoveryLatched.value = false }, { flush: 'sync' })
const statusPanelEnabled = chapterOneStatusEnabled()
const originalTrialEnabled = originalDraftTrialEnabled()
// Only the server discriminator controls this lane; a failed status GET never enables a fallback.
const firstCaseNative = computed(() => chapter.value?.firstCaseNativeDraft === true)
const nativeRoleEvidence = computed(() => nativeRoleEvidenceEnabled(chapter.value))
const nativeIdentityReady = computed(() => nativeIdentityConfirmed(chapter.value))
const nativeCandidate = ref<{ taskId: string; chapterVersion: number } | null>(null)
const nativeCanAdopt = computed(() => chapterReadFresh.value && chapter.value?.managedPublication === true &&
  chapter.value.managedPublicationCanAdopt === true && !!nativeCandidate.value &&
  (!nativeRoleEvidence.value || (nativeIdentityReady.value && chapter.value.managedPublicationState === 'ready' && !chapter.value.finalText)) &&
  chapter.value.lastDraftTaskId === nativeCandidate.value.taskId &&
  chapter.value.adoptionVersion === nativeCandidate.value.chapterVersion)
watch(() => [route.params.id, route.params.chapterId, statusAuth.user?.id], () => { nativeCandidate.value = null }, { flush: 'sync' })
const statusPageEpoch = ref(0)

watch([chapter, outline, () => statusAuth.token, () => statusProjects.current], () => {
  statusPageEpoch.value++
}, { flush: 'sync' })

function readFirstCaseStatusClues(): PreparedPageClues {
  const record = chapter.value
  const currentOutline = outline.value
  const project = statusProjects.current
  return {
    pageKey: route.fullPath,
    localEpoch: statusPageEpoch.value,
    viewName: typeof route.name === 'string' ? route.name : '',
    routeProjectId: typeof route.params.id === 'string' ? route.params.id : undefined,
    routeChapterId: typeof route.params.chapterId === 'string' ? route.params.chapterId : undefined,
    viewerId: statusAuth.isTokenValid() ? statusAuth.user?.id : undefined,
    projectId: project?.id,
    projectOwnerId: project?.userId,
    projectType: project?.outlineType,
    chapterProjectId: record?.storyProjectId,
    chapterId: record?.id,
    chapterNumber: record?.number,
    chapterOutlineId: record?.storyOutlineId,
    outlineId: currentOutline?.id,
    outlineProjectId: currentOutline?.storyProjectId,
    outlineBranchId: currentOutline?.chainId,
    outlineIndex: currentOutline?.chainIndex,
    outlineMode: currentOutline?.mode,
    outlineIsDefault: currentOutline?.isDefault,
    outlineParentId: currentOutline?.previousOutlineId,
    paused: !chapterReadFresh.value || loading.value || outlineLoading.value || statusProjects.loading || saving.value || !!editingSection.value,
  }
}

function readNativePage(): NativePage | undefined {
  const clues = readFirstCaseStatusClues()
  if (!firstCaseNative.value || statusAuth.user?.role !== 'User' || clues.paused ||
    clues.viewName !== 'ChapterDetail' || clues.viewerId !== clues.projectOwnerId ||
    clues.projectType !== '原创主线' || clues.projectId !== clues.routeProjectId ||
    clues.chapterProjectId !== clues.projectId || clues.outlineProjectId !== clues.projectId ||
    clues.chapterId !== clues.routeChapterId || clues.chapterOutlineId !== clues.outlineId ||
    clues.outlineMode !== 'Original' || clues.outlineIsDefault !== true ||
    clues.outlineIndex !== 1 || clues.outlineParentId != null ||
    outline.value?.sourceNovelId != null) return
  const { viewerId, projectId, outlineBranchId, outlineId, chapterId, chapterNumber } = clues
  if (!viewerId || !projectId || !outlineBranchId || !outlineId || !chapterId || chapterNumber == null) return
  const currentChapterVersion = chapter.value?.adoptionVersion
  if (currentChapterVersion == null) return
  const page: NativePage = { pageKey: clues.pageKey, epoch: clues.localEpoch, ownerId: viewerId,
    projectId, branchId: outlineBranchId, outlineId, chapterId, chapterNumber, currentChapterVersion }
  return validNativePage(page) ? page : undefined
}

async function placeRoleSuccessor() {
  const next = await submitRolePlacement()
  if (next) await router.push({ name: 'ChapterDetail', params: { id: route.params.id, chapterId: next } })
}
async function openPlacedRoleSuccessor() {
  const next = roleNextChapterId.value
  if (next) await router.push({ name: 'ChapterDetail', params: { id: route.params.id, chapterId: next } })
}

function nativeTaskSettled(taskId: string) {
  void refreshDraftTask(taskId)
  void retryChapterLoad()
}

const restrictions = computed(() => characters.value.filter(c =>
  chapter.value?.keyCharacterIds?.includes(c.id) && c.forbiddenBehaviors?.trim(),
))

const legacyPlanCharacterIds = computed(() =>
  charactersLoaded.value ? planForm.keyCharacterIds.filter((id) => !characterMap.value[id]) : [],
)

function characterName(id: string): string {
  return characterMap.value[id]?.name ?? chapter.value?.keyCharacterNames?.[id] ?? '无法找到角色'
}

const MODE_LABELS: Record<string, string> = {
  Original: '原创主线',
  ContinueFromOriginal: '原著续写',
  SideStoryFromOriginal: '支线番外',
  ExpandOrRewrite: '扩写/改写',
}

const REVEAL_LEVEL_LABELS: Record<number, string> = {
  0: '日常',
  1: '伏笔',
  2: '直接异常',
  3: '正面冲突',
  4: '揭示/收束',
}

const REVEAL_OPTIONS = [
  { value: '', label: '自动推断' },
  { value: '0', label: '日常' },
  { value: '1', label: '伏笔' },
  { value: '2', label: '直接异常' },
  { value: '3', label: '正面冲突' },
  { value: '4', label: '揭示/收束' },
]

const revealLevelStr = computed({
  get: () => planForm.allowedRevealLevel == null ? '' : String(planForm.allowedRevealLevel),
  set: (v: string) => { planForm.allowedRevealLevel = v === '' ? undefined : Number(v) },
})

function goBack() {
  router.push(`/projects/${route.params.id}/chapters`)
}

interface ConsistencyItem {
  dimension?: string
  severity?: 'high' | 'medium' | 'low' | string
  excerpt?: string
  issue?: string
  suggestion?: string
  // 角色一致性使用的字段（兼容显示）
  characterName?: string
  conflictType?: string
  conflictSnippet?: string
  explanation?: string
}

function parseConsistency(json: string): ConsistencyItem {
  try {
    return JSON.parse(json) as ConsistencyItem
  } catch {
    return {}
  }
}

function severityVariant(s?: string): 'danger' | 'warning' | 'muted' {
  if (s === 'high') return 'danger'
  if (s === 'medium') return 'warning'
  return 'muted'
}
function severityLabel(s?: string): string {
  if (s === 'high') return '高'
  if (s === 'medium') return '中'
  if (s === 'low') return '低'
  return s ?? '—'
}
const validationLabels: Record<string, string> = {
  goal_adherence: '章节目标',
  character_fidelity: '角色设定',
  temporal_boundary: '时间线边界',
  continuity: '前章衔接',
  reveal_compliance: '揭示等级',
  rule_compliance: '规则锁表',
  identity_compliance: '身份表',
  state_compliance: '人物状态',
  length_adequacy: '篇幅',
  must_include_points: '必中要点',
}
</script>

<template>
  <div class="chapter-detail">
    <!-- 顶部导航 -->
    <div class="detail-header">
      <button class="back-btn" @click="goBack">
        <i class="i-lucide-arrow-left" />
        返回章节列表
      </button>
      <AppButton v-if="chapter && !rolePrototype" size="sm" @click="exportModalOpen = true">
        <i class="i-lucide-download" /> 导出本章
      </AppButton>
    </div>

    <!-- 加载骨架 -->
    <div v-if="loading" class="skeleton-wrap">
      <AppSkeleton width="30%" height="24px" style="margin-bottom:12px" />
      <AppSkeleton width="100%" height="80px" style="margin-bottom:12px" />
      <AppSkeleton width="100%" height="200px" />
      <p v-if="slowLoading" role="status">章节正文加载时间比平时长，正在等待服务器响应。</p>
    </div>

    <AppCard v-else-if="chapterLoadError" class="section-card">
      <p>暂时无法加载章节正文。</p>
      <AppButton size="sm" @click="retryChapterLoad">重试</AppButton>
    </AppCard>

    <template v-else-if="chapter">
      <FirstCaseChapterOnePreparedStatusPanel v-if="statusPanelEnabled && !rolePrototype" :read-clues="readFirstCaseStatusClues" />
      <ChapterIdentityPolicyPanel
        :key="`${statusAuth.user?.id}/${chapter.storyProjectId}/${chapter.id}`"
        :chapter="chapter" :read-scope="readIdentityScope" :save-policy="saveIdentityPolicy" :busy="saving"
        :can-edit="!editingSection && !draftTask && !generateDraftLoading && !privateSubmitLatched && !rolePrototypeLocked"
      />
      <FirstCaseNativeDraftPanel
        v-if="firstCaseNative" :key="`${statusAuth.user?.id}/${chapter.storyProjectId}/${chapter.id}`"
        :read-page="readNativePage" :identity-confirmed="nativeIdentityReady" :role-evidence="nativeRoleEvidence" @settled="nativeTaskSettled" @adoptable="nativeCandidate = $event" @refresh-page="retryChapterLoad()"
      />
      <FirstCaseOriginalDraftTrial v-else-if="originalTrialEnabled && !rolePrototype" :read-clues="readFirstCaseStatusClues" />
      <ProtectedAuthorManuscriptPanel
        v-if="firstCaseNative && statusAuth.user?.id && chapter.number === 2"
        :key="`${statusAuth.user.id}/${chapter.storyProjectId}/${chapter.id}`"
        :owner-id="statusAuth.user.id" :project-id="chapter.storyProjectId" :chapter-id="chapter.id"
      />
      <MixedContinuationPreviewPanel
        v-if="firstCaseNative && statusAuth.user?.id && chapter.number === 3"
        :key="`${statusAuth.user.id}/${chapter.storyProjectId}/${chapter.id}`"
        :project-id="chapter.storyProjectId" :chapter-id="chapter.id"
      />
      <!-- 基本信息卡片 -->
      <AppCard class="section-card">
        <div class="section-header">
          <div class="chapter-title-row">
            <span class="chapter-number">第 {{ chapter.number }} 章</span>
            <h1 class="chapter-title">{{ chapter.title || '（未命名）' }}</h1>
            <AppBadge :variant="CHAPTER_STATUS_VARIANTS[chapter.status]">
              {{ statusLabel }}
            </AppBadge>
          </div>
          <AppButton v-if="!nativeRoleEvidence && editingSection !== 'meta' && (!rolePrototype || (!rolePrototypeLocked && chapter.rolePrototypeConfigurable === true))" variant="ghost" size="sm" aria-label="编辑目标与概要" @click="startEdit('meta')">
            <i class="i-lucide-pencil" /> 编辑目标概要
          </AppButton>
        </div>

        <!-- 查看模式 -->
        <template v-if="editingSection !== 'meta'">
          <div v-if="chapter.goal" class="field-block">
            <span class="field-label">本章目标</span>
            <p class="field-value">{{ chapter.goal }}</p>
          </div>
          <div v-if="chapter.summary" class="field-block">
            <span class="field-label">章纲概要</span>
            <p class="field-value">{{ chapter.summary }}</p>
          </div>
          <div v-if="!chapter.goal && !chapter.summary" class="empty-hint">
            还没有设置目标和概要，点击编辑添加
          </div>
        </template>

        <!-- 编辑模式 -->
        <div v-else class="edit-form">
          <AppInput v-model="metaForm.title" label="章节标题" placeholder="第X章标题" />
          <AppTextarea v-model="metaForm.goal" label="本章目标" placeholder="这一章需要完成什么叙事任务？" :rows="2" />
          <AppTextarea v-model="metaForm.summary" label="章纲概要" placeholder="用几句话概括本章计划..." :rows="3" />
          <div v-if="!firstCaseNative && !rolePrototype" class="field-block">
            <span class="field-label">章节状态</span>
            <div class="status-options">
              <button
                v-for="(label, val) in CHAPTER_STATUS_LABELS"
                :key="val"
                :class="['status-option', { 'status-option--active': metaForm.status === Number(val) }]"
                @click="metaForm.status = Number(val)"
              >
                {{ label }}
              </button>
            </div>
          </div>
          <div class="edit-actions">
            <AppButton variant="secondary" size="sm" @click="cancelEdit">取消</AppButton>
            <AppButton size="sm" :loading="saving" @click="saveEdit">保存</AppButton>
          </div>
        </div>
      </AppCard>

      <!-- 章节计划卡片 -->
      <AppCard id="chapter-plan" class="section-card">
        <div class="section-header">
          <h2 class="section-title">
            <i class="i-lucide-list-checks" /> 章节计划
          </h2>
          <div class="header-actions">
            <AppButton
              v-if="!firstCaseNative && !rolePrototype && editingSection !== 'plan'"
              variant="ghost"
              size="sm"
              :loading="autoPlanLoading"
              @click="triggerAutoPlan"
            >
              <i class="i-lucide-sparkles" /> 自动填充计划
            </AppButton>
            <AppButton
              v-if="!rolePrototype && editingSection !== 'plan'"
              variant="ghost"
              size="sm"
              aria-label="编辑章节计划" @click="startEdit('plan')"
            >
              <i class="i-lucide-pencil" /> 编辑章节计划
            </AppButton>
          </div>
        </div>

        <template v-if="editingSection !== 'plan'">
          <div v-if="chapter.conflict" class="field-block">
            <span class="field-label">核心冲突</span>
            <p class="field-value">{{ chapter.conflict }}</p>
          </div>
          <div v-if="chapter.emotionCurve" class="field-block">
            <span class="field-label">情感曲线</span>
            <p class="field-value">{{ chapter.emotionCurve }}</p>
          </div>
          <div v-if="chapter.keyCharacterIds && chapter.keyCharacterIds.length" class="field-block">
            <span class="field-label">关键角色</span>
            <div class="tag-list">
              <span v-for="id in chapter.keyCharacterIds" :key="id" class="tag">
                {{ characterName(id) }}
              </span>
            </div>
          </div>
          <div v-if="chapter.mustIncludePoints && chapter.mustIncludePoints.length" class="field-block">
            <span class="field-label">必中要点</span>
            <ul class="point-list">
              <li v-for="(p, i) in chapter.mustIncludePoints" :key="i">{{ p }}</li>
            </ul>
          </div>
          <div class="field-block">
            <span class="field-label">目标字数区间（低于下限触发续写修复）</span>
            <p class="field-value">{{ chapter.targetWordCountMin ?? 2000 }}–{{ chapter.targetWordCountMax ?? 3000 }} 字（点「编辑章节计划」修改）</p>
          </div>
          <div class="field-block">
            <span class="field-label">揭示等级</span>
            <p class="field-value">
              {{ chapter.allowedRevealLevel == null ? '自动推断' : REVEAL_LEVEL_LABELS[chapter.allowedRevealLevel] }}
            </p>
          </div>
          <div
            v-if="!chapter.conflict && !chapter.emotionCurve
              && (!chapter.keyCharacterIds || chapter.keyCharacterIds.length === 0)
              && (!chapter.mustIncludePoints || chapter.mustIncludePoints.length === 0)"
            class="empty-hint plan-empty-hint"
          >
            <i class="i-lucide-lightbulb" />
            <span>
              还没有章节计划。点击「<strong>自动填充计划</strong>」让 AI 根据章节大纲自动产出冲突、情感曲线、关键角色和必中要点；也可点击「<strong>编辑</strong>」手动填写。
              <br />
              <em>建议先填写计划再生成草稿，质量会更好。</em>
            </span>
          </div>
        </template>

        <div v-else class="edit-form">
          <AppTextarea
            v-model="planForm.conflict"
            label="核心冲突"
            placeholder="本章对立面与张力来源..."
            :rows="2"
          />
          <AppInput
            v-model="planForm.planEventTags"
            label="事件标签（节奏预警）"
            placeholder="逗号分隔：死亡/高潮/清算/真相/试错"
          />
          <AppInput
            v-model="planForm.eventMechanism"
            label="事件机制（同构查重）"
            placeholder="如：顶梁压身 / 火帘封门"
          />
          <AppTextarea
            v-model="planForm.emotionCurve"
            label="情感曲线"
            placeholder="例：平静→好奇→惊愕→愤怒→决断"
            :rows="2"
          />
          <div class="field-block">
            <span class="field-label">关键角色（可多选）</span>
            <div v-if="!charactersLoaded" class="empty-hint">暂未取得本大纲的角色列表</div>
            <div v-else-if="!characters.length && !legacyPlanCharacterIds.length" class="empty-hint">本大纲暂无角色</div>
            <div v-else class="tag-list">
              <button
                v-for="c in characters"
                :key="c.id"
                type="button"
                :class="['tag-toggle', { active: planForm.keyCharacterIds.includes(c.id) }]"
                @click="togglePlanCharacter(c.id)"
              >
                {{ c.name }}
              </button>
              <button
                v-for="id in legacyPlanCharacterIds"
                :key="id"
                type="button"
                class="tag-toggle active"
                @click="togglePlanCharacter(id)"
              >
                {{ characterName(id) }}（点此移除引用）
              </button>
            </div>
          </div>
          <div class="field-block">
            <span class="field-label">必中要点</span>
            <p class="empty-hint">逐字项请只填正文原句，保留标点。章末逐字要求末句完全相同。未标记的要点按语义核对。保存时会添加输入框中尚未提交的要点。</p>
            <ul class="point-edit-list">
              <li v-for="(p, i) in planForm.mustIncludePoints" :key="i">
                <span class="point-text">{{ p }}</span>
                <button class="point-remove" :aria-label="'移除第 ' + (i + 1) + ' 条要点'" @click="removePlanPoint(i)">
                  <i class="i-lucide-x" />删除
                </button>
              </li>
            </ul>
            <div class="point-add">
              <select v-model="planForm.pointPrefix" aria-label="要点核验方式">
                <option value="">语义核对</option>
                <option value="【逐字】">逐字出现</option>
                <option value="【章末逐字】">章末逐字</option>
                <option value="【否定约束】">否定约束（本章不出现）</option>
              </select>
              <AppInput
                v-model="planForm.pointInput"
                placeholder="输入一条要点后回车添加"
                @keydown.enter="!$event.isComposing && ($event.preventDefault(), addPlanPoint())"
              />
              <AppButton size="sm" variant="secondary" @click="addPlanPoint">添加</AppButton>
            </div>
          </div>
          <div class="field-block">
            <span class="field-label">目标字数区间（低于下限触发续写修复，保存后落库）</span>
            <label>下限 <input v-model.number="planForm.targetWordCountMin" type="number" min="1" placeholder="如 3500" aria-label="目标字数下限" /></label>
            <label>上限 <input v-model.number="planForm.targetWordCountMax" type="number" min="1" placeholder="如 4000" aria-label="目标字数上限" /></label>
          </div>
          <div class="field-block">
            <span class="field-label">揭示等级</span>
            <AppSelect
              v-model="revealLevelStr"
              :options="REVEAL_OPTIONS"
              :searchable="false"
              placeholder="自动推断"
            />
          </div>
          <div class="edit-actions">
            <AppButton variant="secondary" size="sm" @click="cancelEdit">取消</AppButton>
            <AppButton size="sm" :loading="saving" @click="saveEdit">保存</AppButton>
          </div>
        </div>
      </AppCard>

      <!-- 草稿文本卡片 -->
      <AppCard class="section-card">
        <div class="section-header">
          <h2 class="section-title">
            <i class="i-lucide-file-text" /> 草稿
          </h2>
          <div class="header-actions">
            <AppButton
              v-if="!firstCaseNative && editingSection !== 'draft'"
              variant="ghost"
              size="sm"
              :loading="generateDraftLoading"
              :disabled="chapter.identityPolicyStale === true || rolePrototypeGenerationBlocked || saving || recoveryPathActive || !!originalDraftReceiptState || !!pendingDraftRequestId || draftRetryBlocked || generateDraftLoading || privateSubmitLatched || !!editingSection || autoPlanLoading"
              @click="triggerGenerateDraft"
            >
              <i class="i-lucide-wand-2" /> {{ chapter.finalText ? '重新生成草稿' : '生成本章草稿' }}
            </AppButton>
            <AppButton
              v-if="!firstCaseNative && !rolePrototype && editingSection !== 'draft' && chapter.draftText"
              variant="ghost"
              size="sm"
              :loading="revisionLoading"
              :disabled="chapter.managedPublication"
              @click="showRevisionModal = true"
            >
              <i class="i-lucide-pencil-line" /> AI改稿
            </AppButton>
            <AppButton
              v-if="(firstCaseNative ? (nativeRoleEvidence ? nativeCanAdopt : !rolePrototype) : (!rolePrototype || (roleContinuation && roleCanAdopt))) && editingSection !== 'draft' && chapter.draftText"
              variant="ghost"
              size="sm"
              :loading="adoptDraftLoading"
              :disabled="firstCaseNative ? !nativeCanAdopt : rolePrototype ? !roleCanAdopt : chapter.managedPublication && !chapter.managedPublicationCanAdopt"
              @click="triggerAdoptDraft(firstCaseNative ? nativeCandidate ?? undefined : undefined)"
            >
              <i class="i-lucide-check-check" /> 采用为定稿
            </AppButton>
            <span v-if="(chapter.privateSingleSubmit || rolePrototype) && privateSubmitLatched && !draftTask" role="status">提交回执待核，只能查询原任务。</span>
            <span v-if="chapter.managedPublicationState && !rolePrototype" role="status">
              {{ chapter.managedPublicationState === 'ready' ? '草稿与记忆候选待选，尚未发布'
                : chapter.managedPublicationState === 'published' ? '已采用，共享记忆已发布'
                : chapter.managedPublicationState === 'savedUnpublished' ? '合成草稿可回读，尚未采用'
                : chapter.managedPublicationState === 'held' ? '发布状态待核，请查看原任务'
                : '后处理尚未完成，不可采用' }}
            </span>
            <AppButton
              v-if="!firstCaseNative && !rolePrototype && !chapter.protectedDraftWithheld &&
                !['published', 'savedUnpublished'].includes(chapter.managedPublicationState ?? '') && editingSection !== 'draft'"
              variant="ghost"
              size="sm"
              aria-label="手动编辑草稿" @click="startEdit('draft')"
            >
              <i class="i-lucide-pencil" /> 手动编辑草稿
            </AppButton>
          </div>
        </div>
        <p class="word-target" role="status">
          {{ wordTargetLabel }}
          <template v-if="draftWordCount"> · 草稿 <span :class="{ 'is-deviation': wordDeviation(draftWordCount) }">{{ draftWordCount.toLocaleString() }} 字{{ wordDeviation(draftWordCount) ? '（偏离目标）' : '' }}</span></template>
          <template v-if="finalWordCount"> · 定稿 <span :class="{ 'is-deviation': wordDeviation(finalWordCount) }">{{ finalWordCount.toLocaleString() }} 字{{ wordDeviation(finalWordCount) ? '（偏离目标）' : '' }}</span></template>
        </p>
        <GenerationProgress v-if="draftTask" :task="draftTask" />
        <div v-if="draftTask && taskRecovery" class="recovery-actions" aria-label="任务恢复操作">
          <span>任务状态：{{ taskRecovery.stateLabel }}（第 {{ taskRecovery.attemptNumber }} 次尝试）</span>
          <AppButton size="sm" variant="ghost" :disabled="!taskRecovery.canRecheck || recoveryBusy" @click="refreshTaskRecovery">重查状态</AppButton>
          <AppButton size="sm" variant="secondary" :disabled="!taskRecovery.canSafeRetry || recoveryBusy" @click="runRecoveryAction('safe-retry')">安全重试</AppButton>
          <AppButton size="sm" variant="secondary" :disabled="!taskRecovery.canRestoreSaved || recoveryBusy" @click="runRecoveryAction('restore-saved')">恢复已存结果</AppButton>
          <AppButton size="sm" variant="secondary" :disabled="!taskRecovery.canConfirmFailedRegenerate || recoveryBusy" @click="runRecoveryAction('confirm-failed-regenerate')">确认失败后重生成</AppButton>
        </div>
        <p v-if="rolePrototype && !roleContinuation && !nativeRoleEvidence" role="status">角色 ID 原型仅供隔离验证：页面只读展示渲染正文，不允许采用、自动修订、手工补稿或正式推进；原任务提交后只查询，不重新发起。</p>
        <p v-else-if="nativeRoleEvidence && !roleContinuation" role="status">首案角色与摘要证据：请按本章专用授权生成或核查同一原任务；采用须核对首案候选版本和原任务，不走普通生成。</p>
        <section v-else-if="roleContinuation" aria-label="角色续章状态" class="reference-panel">
          <p role="status">{{ chapter.managedPublicationState === 'published' && chapter.roleSelectionId
            ? '本章已采用；原稿与选稿证据保留。'
            : chapter.managedPublicationState === 'ready' && (firstCaseNative ? nativeCanAdopt : roleCanAdopt)
              ? '草稿及后处理已核对，可由作者明确采用。'
              : chapter.managedPublicationState === 'held' || draftTask?.status === 'Failed'
                ? '原任务未通过，不能采用或放置下一章；请查看原任务。'
                : '等待原稿与后处理完成，不能采用或放置下一章。' }}</p>
          <p>仅当真实前章已采用、版本及原文证据一致时，才可放置下一章；不会自动启动生成或重抽。</p>
          <AppButton v-if="roleCanPlaceNext" size="sm" @click="openRolePlacement">放置下一章</AppButton>
          <AppButton v-if="roleNextChapterId" size="sm" @click="openPlacedRoleSuccessor">打开已放置下一章</AppButton>
          <p v-if="rolePlaceMessage" role="alert">{{ rolePlaceMessage }}</p>
        </section>
        <p v-if="rolePrototype && !firstCaseNative && !chapter.privateSingleSubmit" role="status">当前只允许配置或读取，尚无本章独立写手授权，生成入口保持禁用。</p>

        <ChapterDraftRecoveryPanel
          v-if="!firstCaseNative && !rolePrototype && chapter && statusAuth.user?.role === 'User'"
          :key="`${statusAuth.user.id}/${route.params.id}/${chapter.id}`"
          :owner="statusAuth.user.id"
          :project="String(route.params.id)"
          :chapter="chapter.id"
          :failed-task="chapter.privateRecoveryParentTaskId"
          :basis="chapter.privateRecoveryChapterVersion"
          :enabled="chapterReadFresh && !editingSection && !generateDraftLoading && !autoPlanLoading"
          @guarded="recoveryLatched = $event"
          @completed="retryChapterLoad()"
        />
        <ChapterDraftTracePanel
          v-if="chapter"
          :key="chapter.id"
          :project-id="String(route.params.id)"
          :chapter-id="chapter.id"
          :current-id="chapter.lastDraftTaskId"
          :current-hash="chapter.draftTextHash"
          :requested-id="typeof route.query.draftTask === 'string' ? route.query.draftTask : undefined"
          :latest-task="draftTask"
        />
        <p v-if="originalDraftReceiptState" class="empty-hint" role="status">
          <template v-if="originalDraftReceiptState === 'hold'">原任务的模型回执待核。不要重新提交或改走普通生成。</template>
          <template v-else-if="originalDraftReceiptState === 'checking'">正在核查原任务。</template>
          <template v-else>暂时无法确认原任务。</template>
          <button v-if="originalDraftReceiptState !== 'checking'" type="button" @click="refreshOriginalDraftReceipt()">重查原任务</button>
        </p>
        <p v-else-if="editingSection && editingSection !== 'draft'" class="empty-hint" role="status">请先保存或取消当前编辑，再生成草稿。</p>
        <p v-else-if="autoPlanLoading" class="empty-hint" role="status">等待章节计划填充完成后再生成草稿。</p>
        <p v-else-if="chapter.identityPolicyStale" class="empty-hint" role="status">身份清单已失效，请先复核并重新确认本章清单。</p>
        <p v-else-if="goalMissing" class="empty-hint">
          生成前请先 <button type="button" @click="startEdit('meta')">填写本章目标</button>。
        </p>
        <div v-if="pendingDraftRequestId" class="draft-result" aria-live="polite">
          <strong>{{ draftRequestChecking ? '正在核对原请求' : '原请求待确认' }}</strong>
          <p>请求编号 <code>{{ pendingDraftRequestId }}</code></p>
          <p>结果和费用仍待核。请查询同一原请求，避免重复生成和计费。</p>
          <AppButton size="sm" variant="ghost" :loading="draftRequestChecking" @click="recoverDraftRequest()">
            核对原请求
          </AppButton>
        </div>
        <div v-else-if="draftTask || draftStatusError" class="draft-result" aria-live="polite">
          <template v-if="draftTask">
            草稿任务 <code>{{ draftTask.id.slice(0, 8) }}</code> · <strong>{{ draftTask.receiptState === 'saved' ? '当前草稿已保存' : draftTask.status === 'Failed' ? '草稿生成未完成'
              : draftTask.status === 'Completed' ? (chapter?.lastDraftTaskId === draftTask.id ? '当前草稿已保存' : '曾保存，非当前稿') : draftTask.stage }}</strong>
            <span v-if="draftTask.durationMs != null"> · {{ Math.round(draftTask.durationMs / 1000) }} 秒</span>
            <p v-if="draftTask.errorMessage" class="draft-error">{{ draftTask.errorMessage }}</p>
            <template v-if="draftTask.status === 'Failed' && failureGuidance(draftTask.failureCode)">
              <p class="draft-error">原因：{{ failureGuidance(draftTask.failureCode)!.cause }}</p>
              <p>怎么办：{{ failureGuidance(draftTask.failureCode)!.remedy }}</p>
            </template>
            <p v-if="draftTask.receiptState === 'saved' && draftTask.status === 'Running'">正文可查看，原任务的结束确认仍待核。</p>
            <p v-if="draftTask.receiptState === 'received' && draftTask.status !== 'Completed'">已保存原始回执。请从本任务的记录核对可用内容。</p>
            <p v-else-if="draftTask.receiptState === 'expired'">结果已超过接收时限。</p>
            <p v-else-if="draftTask.receiptState === 'rejected'">结果未通过校验，可核对本任务的评审记录。</p>
            <p v-else-if="draftTask.receiptState === 'missing'">当前没有写手回执。</p>
            <p v-if="draftTask.costState === 'unknown' && (draftTask.status === 'Failed' || draftTask.status === 'Completed')">
              费用仍待核，请查询原任务。
            </p>
            <p v-else-if="draftTask.costState === 'usageRecorded' && draftTask.status === 'Failed'">已记录写手用量，请核对原任务。用量记录不代表费用已结清。</p>
            <p v-if="draftTask.status === 'Failed' && draftTask.canSubmitNewRequest === true">已确认本次未向模型发出请求，可以重新提交。</p>
            <div v-if="draftTask.status === 'Failed' && draftTask.canSubmitNewRequest !== true && !firstCaseNative && !rolePrototype">
              <p>原任务结果或费用待核。先核对原任务；确认不再等待后可放弃此任务解锁本章，失败记录会保留在生成历史中。</p>
              <AppButton size="sm" variant="ghost" @click="refreshDraftTask(draftTask.id)">核对原任务</AppButton>
              <AppButton size="sm" variant="secondary" :loading="abandoningTask" @click="abandonFailedDraftTask">放弃此任务并解锁</AppButton>
            </div>
            <ul v-if="draftTask.validation.length">
              <li v-for="item in draftTask.validation" :key="item.dimension">
                <strong>{{ validationLabels[item.dimension] ?? item.dimension }}</strong> {{ item.evidence }}
              </li>
            </ul>
            <p v-if="draftTask.postProcessingPending">{{ rolePrototype ? '原型正文仅供读取，后台处理尚未完成，请查询原任务。' : '正文可编辑，后台正在提取事件、事实和一致性建议。' }}</p>
            <p v-if="draftTask.postProcessingWarning" class="draft-error">{{ draftTask.postProcessingWarning }}</p>
            <p v-if="draftTask.traceWarning" class="draft-error">{{ draftTask.traceWarning }}</p>
            <details>
              <summary>任务信息</summary>
              <p>{{ draftTask.id }} · {{ draftTask.provider }} {{ draftTask.model }}</p>
              <p v-if="draftTask.failureCode">{{ draftTask.stage }} · {{ draftTask.failureCode }}</p>
            </details>
          </template>
          <p v-if="draftStatusError">暂时无法确认任务状态。<button type="button" @click="refreshDraftTask()">重查</button></p>
        </div>
        <div v-if="editingSection !== 'draft'" class="mode-panel">
          <div class="mode-panel__head">
            <span class="field-label">所属大纲</span>
            <strong>{{ outline?.name ?? (outlineLoading ? '加载中…' : '大纲信息暂不可用') }}</strong>
          </div>
          <div v-if="outline && MODE_LABELS[outline.mode]" class="mode-panel__head">
            <span class="field-label">创作模式</span>
            <AppBadge size="sm" variant="default">{{ MODE_LABELS[outline.mode] }}</AppBadge>
          </div>
          <div v-if="chapter.draftContinuation" class="mode-panel__head">
            <span class="field-label">草稿承接依据</span>
            <strong>
              第 {{ chapter.draftContinuation.number }} 章
              {{ chapter.draftContinuation.title }} · {{ chapter.draftContinuation.isFinal ? '定稿' : '草稿' }}
            </strong>
          </div>
          <p v-if="chapter.draftContinuation?.hasChanged" class="draft-error">
            前章依据已变更。重新生成时将使用当前可用正文。
          </p>
          <div class="mode-panel__summary">
            <span v-if="outline?.outlineSummary">{{ outline.outlineSummary }}</span>
            <span v-else-if="outline?.branchTopic">{{ outline.branchTopic }}</span>
          </div>
        </div>

        <section v-if="!rolePrototype && (outline?.mode === 'Original' || disclosures.length)" class="reference-panel" aria-label="本章信息边界">
          <div class="reference-panel__head">
            <span class="field-label">本章信息边界 · {{ disclosures.length ? '按角色限定' : '自动隔离' }}</span>
            <AppButton
              size="sm" variant="secondary" :disabled="generateDraftLoading || disclosures.length >= 12"
              @click="disclosures.push({ actor: '', knowledge: '', expression: '', readerLimit: '' })"
            >添加角色边界</AppButton>
          </div>
          <span v-if="!disclosures.length" class="reference-panel__hint">
            全书简介、大纲、角色旧卡、世界规则和伏笔只供评审。请把必须遵守的限制写进章计划，或添加角色边界。
          </span>
          <template v-else>
            <p class="reference-panel__hint">
              仅本次生成使用，刷新或切章后清空。旧角色卡、世界规则、简介、大纲、摘要和伏笔只供评审。
              请补全必要的行为限制。写手仍会看到本章计划、前章正文片段、视角和文风，请先核对其中没有后文答案。
            </p>
            <fieldset v-for="(row, i) in disclosures" :key="i" class="reference-panel" :disabled="generateDraftLoading">
              <legend>角色边界 {{ i + 1 }}</legend>
              <AppInput v-model="row.actor" label="角色" placeholder="角色名" />
              <AppTextarea v-model="row.knowledge" :rows="2" label="角色知道什么（仅评审可见）" placeholder="写清事实与猜测，可填尚不知情" />
              <AppTextarea v-model="row.expression" :rows="2" label="允许的言行与禁令" placeholder="只描述可以写出的动作和限制" />
              <AppTextarea v-model="row.readerLimit" :rows="2" label="读者最多能知道什么" placeholder="例如，只能察觉声音异常" />
              <AppButton size="sm" variant="ghost" @click="disclosures.splice(i, 1)">移除边界</AppButton>
            </fieldset>
          </template>
          <details v-if="restrictions.length">
            <summary>核对关键角色的旧卡禁令（{{ restrictions.length }}）</summary>
            <p v-for="c in restrictions" :key="c.id" class="trace-lines">{{ c.name }} · {{ c.forbiddenBehaviors }}</p>
          </details>
          <span v-else-if="!charactersLoaded" class="reference-panel__hint">尚未取得角色资料，请核对角色禁令。</span>
        </section>

        <!-- 当前章节参考片段：临时关闭排查问题
        <div v-if="editingSection !== 'draft'" class="reference-panel">
          <div class="reference-panel__head">
            <span class="field-label">当前章节参考片段（可选）</span>
            <span class="reference-panel__hint">只影响本次生成，不写入长期设定</span>
          </div>
          <div class="reference-panel__controls">
            <AppSelect
              v-model="referenceForm.focus"
              :options="REFERENCE_FOCUS_OPTIONS"
              label="参考方向"
              :searchable="false"
            />
            <AppSelect
              v-model="referenceForm.strength"
              :options="REFERENCE_STRENGTH_OPTIONS"
              label="参考强度"
              :searchable="false"
            />
          </div>
          <AppTextarea
            v-model="referenceForm.text"
            placeholder="粘贴一段希望本章参考的片段。系统只参考你选择的方向，例如情绪、对话、节奏或人物互动，不会要求 AI 复述或照搬。"
            :rows="5"
          />
        </div>
        -->

        <div v-if="chapter.managedPublicationState === 'published' && chapter.finalText" class="empty-hint">
          已采用定稿见下方。
        </div>
        <div v-else-if="chapter.protectedDraftWithheld" class="empty-hint" role="status">
          候选草稿待核，正文暂不可读取。请查看原任务。
        </div>
        <template v-else-if="editingSection !== 'draft'">
          <div v-if="chapter.draftText && chapter.draftSummary" class="field-block">
            <span class="field-label">草稿摘要</span>
            <p class="field-value">{{ chapter.draftSummary }}</p>
          </div>
          <div v-if="chapter.draftText" id="draft-text-content" :class="['text-content', { 'text-content--collapsed': !draftExpanded }]">{{ chapter.draftText }}</div>
          <button v-if="chapter.draftText" class="expand-toggle" @click="draftExpanded = !draftExpanded">
            <i :class="draftExpanded ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'" />
            {{ draftExpanded ? '收起' : '展开全文' }}
          </button>
          <div v-else-if="firstCaseNative" class="empty-hint">
            尚无候选草稿。请在本章首案（Dot）入口核对原任务和批准版本，勿改用普通生成或手工补稿。
          </div>
          <div v-else-if="rolePrototype" class="empty-hint">{{ rolePrototypeLocked ? '原型尚无可读取正文，当前仅查询原任务；不得重抽或补稿。' : '原型尚无正文，实际生成仍需服务端批准的独立试验授权。' }}</div>
          <div v-else-if="chapter.status === 4" class="empty-hint">
            上次生成的草稿未通过校验。请检查本章计划后重新生成，或手动编写草稿。
          </div>
          <div v-else-if="chapter.goal?.trim() && (chapter.conflict || chapter.emotionCurve || chapter.mustIncludePoints?.length)" class="empty-hint draft-ready-hint">
            <i class="i-lucide-wand-2" />
            <span>章节计划已就绪，点击「<strong>生成本章草稿</strong>」让 AI 写出完整草稿，完成后将自动进行文风一致性审查。</span>
          </div>
          <div v-else class="empty-hint">
            暂无草稿内容。建议先填充章节计划，再点击「生成本章草稿」。
          </div>
        </template>

        <div v-else class="edit-form">
          <AppTextarea v-model="draftForm.draftText" label="" placeholder="在这里编写草稿..." :rows="16" />
          <div class="edit-actions">
            <AppButton variant="secondary" size="sm" @click="cancelEdit">取消</AppButton>
            <AppButton size="sm" :loading="saving" @click="saveEdit">保存</AppButton>
          </div>
        </div>
      </AppCard>

      <p v-if="checksFailed" role="alert">一致性建议加载失败。<button type="button" @click="retryChecks">重试</button></p>
      <details v-if="unattributed.length" class="section-card">
        <summary>历史建议 · 来源任务未记录（{{ unattributed.length }}）</summary>
        <p>无法确认属于当前正文，以下摘录仅供历史核对。</p>
        <p v-for="s in unattributed" :key="s.id">{{ s.title }} · {{ parseConsistency(s.contentJson).issue ?? parseConsistency(s.contentJson).explanation }}
          <span v-if="parseConsistency(s.contentJson).excerpt"> · 模型摘录 {{ parseConsistency(s.contentJson).excerpt }}</span>
          <AppButton size="sm" variant="ghost" @click="locateExcerpt(parseConsistency(s.contentJson).excerpt ?? parseConsistency(s.contentJson).conflictSnippet)">定位原文</AppButton>
        </p>
      </details>
      <!-- 一致性审查结果卡片 -->
      <AppCard v-if="consistencySuggestions.length" class="section-card">
        <div class="section-header">
          <h2 class="section-title">
            <i class="i-lucide-shield-alert" /> 当前草稿一致性建议 · {{ chapter?.lastDraftTaskId?.slice(0, 8) }}
            <span class="count-badge">{{ visibleConsistency.length }}/{{ consistencySuggestions.length }}</span>
          </h2>
          <label v-if="dismissedCount" class="dismissed-toggle">
            <input v-model="showDismissed" type="checkbox" /> 显示已处理（{{ dismissedCount }}）
          </label>
        </div>
        <div class="consistency-list">
          <div
            v-for="s in visibleConsistency"
            :key="s.id"
            class="consistency-item"
          >
            <div class="consistency-head">
              <span class="consistency-title">{{ s.title }}</span>
              <AppBadge
                v-if="parseConsistency(s.contentJson).severity"
                size="sm"
                :variant="(severityVariant(parseConsistency(s.contentJson).severity) as any)"
              >
                {{ severityLabel(parseConsistency(s.contentJson).severity) }}
              </AppBadge>
              <AppBadge size="sm" variant="muted">{{ s.status }}</AppBadge>
              <AppBadge v-if="dismissedChecks[s.id]" size="sm" variant="success">
                {{ dismissedChecks[s.id] === 'ignored' ? '已忽略' : '已确认' }}
              </AppBadge>
              <span class="consistency-actions">
                <AppButton
                  size="sm" variant="ghost"
                  @click="locateExcerpt(parseConsistency(s.contentJson).excerpt ?? parseConsistency(s.contentJson).conflictSnippet)"
                >定位原文</AppButton>
                <template v-if="!dismissedChecks[s.id]">
                  <AppButton size="sm" variant="ghost" @click="setCheckState(s.id, 'confirmed')">确认</AppButton>
                  <AppButton size="sm" variant="ghost" @click="setCheckState(s.id, 'ignored')">忽略</AppButton>
                </template>
                <AppButton v-else size="sm" variant="ghost" @click="setCheckState(s.id, null)">恢复</AppButton>
              </span>
            </div>
            <div
              v-if="parseConsistency(s.contentJson).excerpt || parseConsistency(s.contentJson).conflictSnippet"
              class="consistency-excerpt"
            >
              {{ chapter?.draftText?.includes(parseConsistency(s.contentJson).excerpt || parseConsistency(s.contentJson).conflictSnippet || '') ? '原文可定位' : '模型摘录未定位' }}
              · {{ parseConsistency(s.contentJson).excerpt ?? parseConsistency(s.contentJson).conflictSnippet }}
            </div>
            <div
              v-if="parseConsistency(s.contentJson).issue || parseConsistency(s.contentJson).explanation"
              class="consistency-issue"
            >
              <span class="field-label">问题</span>
              <p class="field-value">
                {{ parseConsistency(s.contentJson).issue ?? parseConsistency(s.contentJson).explanation }}
              </p>
            </div>
            <div v-if="parseConsistency(s.contentJson).suggestion" class="consistency-suggestion">
              <span class="field-label">建议</span>
              <p class="field-value">{{ parseConsistency(s.contentJson).suggestion }}</p>
            </div>
          </div>
        </div>
      </AppCard>

      <!-- 定稿文本卡片 -->
      <AppCard class="section-card">
        <div class="section-header">
          <h2 class="section-title">
            <i class="i-lucide-book-open" /> 定稿
          </h2>
          <AppButton v-if="!firstCaseNative && !rolePrototype && !chapter.protectedDraftWithheld &&
              !['published', 'savedUnpublished'].includes(chapter.managedPublicationState ?? '') && editingSection !== 'final'" variant="ghost" size="sm" aria-label="手动编辑定稿" @click="startEdit('final')">
            <i class="i-lucide-pencil" /> 手动编辑定稿
          </AppButton>
        </div>

        <template v-if="editingSection !== 'final'">
          <p v-if="chapter.managedPublicationState === 'published' && chapter.finalText" class="field-label">
            已采用定稿。原请求状态见上方。
          </p>
          <div v-if="chapter.finalText" id="final-text-content" :class="['text-content', 'final-text', { 'text-content--collapsed': !finalExpanded }]">{{ chapter.finalText }}</div>
          <details v-if="chapter.finalText" @toggle="loadFinalVersions">
            <summary>定稿版本历史（采纳新草稿替换时旧定稿归档于此）</summary>
            <p v-if="!finalVersions.length" class="empty-hint">暂无被替换的旧定稿。</p>
            <div v-for="v in finalVersions" :key="v.id">
              <p class="empty-hint">{{ new Date(v.archivedAt).toLocaleString() }} · {{ v.finalText.length }} 字</p>
              <div class="text-content">{{ v.finalText }}</div>
            </div>
          </details>
          <button v-if="chapter.finalText" class="expand-toggle" @click="finalExpanded = !finalExpanded">
            <i :class="finalExpanded ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'" />
            {{ finalExpanded ? '收起' : '展开全文' }}
          </button>
          <div v-else class="empty-hint">暂无定稿内容</div>
          <p class="empty-hint">手工编辑定稿保存后，系统会自动抽取事件/事实/伏笔候选到「建议」页，确认后才落表。</p>
        </template>

        <div v-else class="edit-form">
          <AppTextarea v-model="finalForm.finalText" label="" placeholder="在这里编写定稿..." :rows="16" />
          <div class="edit-actions">
            <AppButton variant="secondary" size="sm" @click="cancelEdit">取消</AppButton>
            <AppButton size="sm" :loading="saving" @click="saveEdit">保存</AppButton>
          </div>
        </div>
      </AppCard>
    </template>

    <AppModal v-if="roleContinuation" v-model="rolePlaceVisible" title="放置下一章" :closable="!rolePlaceBusy">
      <p>前章选稿证据与版本已绑定；请按已批准材料原字填写下一章内容，不擅自删改。系统继承角色 ID，但不会自动继承前章必须执行的动作。</p>
      <div class="role-place-fields">
        <label>下一章标题 <input v-model="rolePlaceForm.title" maxlength="500" :disabled="rolePlaceBusy" /></label>
        <label>下一章目标 <textarea v-model="rolePlaceForm.goal" rows="4" maxlength="8000" :disabled="rolePlaceBusy" /></label>
        <label>下一章概要 <textarea v-model="rolePlaceForm.summary" rows="4" maxlength="16000" :disabled="rolePlaceBusy" /></label>
      </div>
      <p v-if="rolePlaceMessage" role="alert">{{ rolePlaceMessage }}</p>
      <template #footer>
        <AppButton variant="secondary" :disabled="rolePlaceBusy" @click="rolePlaceVisible = false">取消</AppButton>
        <AppButton :loading="rolePlaceBusy" :disabled="!roleCanPlaceNext" @click="placeRoleSuccessor">确认放置下一章</AppButton>
      </template>
    </AppModal>

    <ChapterExportDialog
      v-if="chapter && !rolePrototype"
      v-model="exportModalOpen"
      :project-id="chapter.storyProjectId"
      :outline-id="chapter.storyOutlineId"
      :outline-name="outline?.name"
      :chapter-id="chapter.id"
      :chapters="[chapter]"
    />

    <!-- Module D 正典事实层 / 章节事件面板 -->
    <ChapterEventsPanel
      v-if="chapter"
      :project-id="(route.params.id as string)"
      :key="chapter.id"
      :chapter-id="chapter.id"
      :current-id="chapter.lastDraftTaskId"
      :current-hash="chapter.draftTextHash"
      :final-text="chapter.finalText"
      :draft-text="chapter.draftText"
      :pending="draftTask?.postProcessingPending"
    />

    <!-- 采用草稿为定稿：覆盖二次确认 -->
    <AppConfirm
      :model-value="adoptDraftConfirmVisible"
      title="覆盖现有定稿？"
      :message="adoptDraftConfirmInfo
        ? `当前定稿已有 ${adoptDraftConfirmInfo.previousFinalLength} 字，将被草稿（${adoptDraftConfirmInfo.draftLength} 字）覆盖。此操作不会清空草稿，但会替换定稿全文。`
        : '当前定稿已有内容，将被草稿覆盖。'"
      confirm-text="确认覆盖"
      variant="danger"
      :loading="adoptDraftLoading"
      @update:model-value="(v: boolean) => { if (!v) cancelAdoptDraft() }"
      @confirm="confirmAdoptDraftOverride"
    />

    <!-- 草稿修改弹框 -->
    <AppModal
      v-if="!firstCaseNative && !rolePrototype"
      v-model="showRevisionModal"
      title="AI改稿"
      width="540px"
    >
      <div class="revision-modal-body">
        <div class="revision-field">
          <label class="revision-label">修改说明 <span class="required">*</span></label>
          <textarea
            v-model="revisionForm.instruction"
            class="revision-textarea"
            rows="4"
            placeholder="例：把第3段一句话带过的送别场景扩展成完整描写，加入角色的心理活动和对话"
          />
        </div>
        <div class="revision-field">
          <label class="revision-label">焦点段落（可选）</label>
          <textarea
            v-model="revisionForm.selectedPassage"
            class="revision-textarea"
            rows="4"
            placeholder="粘贴原文中需要重点修改的段落，Agent 会优先针对此段落进行处理"
          />
        </div>
      </div>
      <template #footer>
        <AppButton variant="secondary" size="sm" @click="showRevisionModal = false">取消</AppButton>
        <AppButton
          size="sm"
          :loading="revisionLoading"
          :disabled="!revisionForm.instruction.trim()"
          @click="triggerRevision"
        >
          <i class="i-lucide-wand-2" /> 开始修改
        </AppButton>
      </template>
    </AppModal>
  </div>
</template>

<style scoped>
.draft-result {
  margin-block: 12px;
  padding: 12px;
  border: 1px solid var(--color-border);
  border-radius: 8px;
  overflow-wrap: anywhere;
}

.draft-error,
.draft-candidate {
  white-space: pre-wrap;
}

.draft-candidate {
  max-height: 24rem;
  overflow: auto;
  font-family: inherit;
}
.chapter-detail {
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.detail-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
  position: sticky;
  top: 0;
  z-index: 10;
  background: var(--color-bg-base);
  padding-bottom: 8px;
  margin-bottom: 4px;
}

.back-btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 6px 0;
  background: none;
  border: none;
  cursor: pointer;
  font-size: 13px;
  color: var(--color-text-muted);
  transition: color 0.15s;
}

.back-btn:hover {
  color: var(--color-primary);
}

.skeleton-wrap {
  padding: 4px 0;
}

.section-card {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.section-header {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
}

.chapter-title-row {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
}

.chapter-number {
  font-size: 13px;
  color: var(--color-text-muted);
  font-weight: 500;
}

.chapter-title {
  font-size: 18px;
  font-weight: 700;
  color: var(--color-text-primary);
  margin: 0;
}

.section-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 15px;
  font-weight: 600;
  color: var(--color-text-primary);
  margin: 0;
}

.field-block {
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.field-label {
  font-size: 12px;
  font-weight: 600;
  color: var(--color-text-muted);
  text-transform: uppercase;
  letter-spacing: 0.4px;
}

.field-value {
  font-size: 14px;
  color: var(--color-text-primary);
  line-height: 1.6;
  margin: 0;
}

.empty-hint {
  font-size: 13px;
  color: var(--color-text-muted);
  font-style: italic;
}

.plan-empty-hint,
.draft-ready-hint {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  font-style: normal;
  line-height: 1.6;
}

.plan-empty-hint i,
.draft-ready-hint i {
  font-size: 15px;
  flex-shrink: 0;
  margin-top: 1px;
}

.plan-empty-hint i {
  color: var(--color-warning, #f59e0b);
}

.draft-ready-hint {
  color: var(--color-text-secondary);
  background: color-mix(in srgb, var(--color-accent) 6%, transparent);
  border: 1px solid color-mix(in srgb, var(--color-accent) 20%, transparent);
  border-radius: 8px;
  padding: 10px 14px;
  font-style: normal;
}

.draft-ready-hint i {
  color: var(--color-accent);
}

.reference-panel {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 12px;
  border: 1px solid var(--color-border);
  border-radius: 8px;
  background: color-mix(in srgb, var(--color-primary) 4%, transparent);
}

.reference-panel__head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  flex-wrap: wrap;
}

.reference-panel__hint {
  font-size: 12px;
  color: var(--color-text-muted);
}

.reference-panel__controls {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}

.plan-empty-hint em,
.draft-ready-hint em {
  color: var(--color-text-muted);
  font-style: italic;
  font-size: 12px;
}

.text-content {
  font-size: 14px;
  line-height: 1.85;
  color: var(--color-text-primary);
  white-space: pre-wrap;
}

.text-content--collapsed {
  max-height: calc(1.85em * 5);
  overflow: hidden;
  position: relative;
}

.text-content--collapsed::after {
  content: '';
  position: absolute;
  bottom: 0;
  left: 0;
  right: 0;
  height: 2em;
  background: linear-gradient(transparent, var(--color-bg-surface));
  pointer-events: none;
}

.expand-toggle {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 4px 0;
  border: none;
  background: none;
  cursor: pointer;
  font-size: 12px;
  color: var(--color-primary);
  font-weight: 500;
}

.expand-toggle:hover {
  text-decoration: underline;
}

.final-text {
  font-family: 'Georgia', 'Noto Serif SC', serif;
}

.edit-form {
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.edit-actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

.status-options {
  display: flex;
  gap: 8px;
  flex-wrap: wrap;
}

.status-option {
  padding: 4px 14px;
  border-radius: 99px;
  border: 1px solid var(--color-border);
  background: var(--color-bg-elevated);
  cursor: pointer;
  font-size: 12px;
  color: var(--color-text-muted);
  transition: all 0.15s;
}

.status-option--active {
  border-color: var(--color-primary);
  background: color-mix(in srgb, var(--color-primary) 15%, transparent);
  color: var(--color-primary);
  font-weight: 500;
}

.header-actions {
  display: flex;
  gap: 8px;
  align-items: center;
}

.tag-list {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.tag {
  padding: 3px 10px;
  border-radius: 99px;
  background: color-mix(in srgb, var(--color-primary) 12%, transparent);
  color: var(--color-primary);
  font-size: 12px;
  font-weight: 500;
}

.tag-toggle {
  padding: 4px 12px;
  border-radius: 99px;
  border: 1px solid var(--color-border);
  background: var(--color-bg-elevated);
  cursor: pointer;
  font-size: 12px;
  color: var(--color-text-muted);
  transition: all 0.15s;
}

.tag-toggle.active {
  border-color: var(--color-primary);
  background: color-mix(in srgb, var(--color-primary) 15%, transparent);
  color: var(--color-primary);
  font-weight: 500;
}

.point-list {
  margin: 0;
  padding-left: 20px;
  font-size: 14px;
  line-height: 1.7;
  color: var(--color-text-primary);
}

.point-edit-list {
  list-style: none;
  margin: 0 0 8px;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.point-edit-list li {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 10px;
  background: var(--color-bg-elevated);
  border-radius: 6px;
}

.point-text {
  flex: 1;
  font-size: 13px;
  color: var(--color-text-primary);
}

.point-remove {
  background: none;
  border: none;
  cursor: pointer;
  color: var(--color-text-muted);
  display: flex;
  align-items: center;
}

.point-remove:hover {
  color: var(--color-danger, #e54848);
}

.point-add {
  display: flex;
  gap: 8px;
  align-items: flex-end;
}

.point-add :deep(.app-input) {
  flex: 1;
}

.count-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 22px;
  height: 22px;
  padding: 0 6px;
  border-radius: 11px;
  background: color-mix(in srgb, var(--color-primary) 18%, transparent);
  color: var(--color-primary);
  font-size: 12px;
  font-weight: 600;
}

.consistency-list {
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.consistency-item {
  border: 1px solid var(--color-border);
  border-radius: 8px;
  padding: 12px 14px;
  display: flex;
  flex-direction: column;
  gap: 6px;
  background: var(--color-bg-elevated);
}

.consistency-head {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}

.consistency-title {
  flex: 1;
  font-weight: 600;
  font-size: 14px;
  color: var(--color-text-primary);
}

.consistency-excerpt {
  font-size: 13px;
  color: var(--color-text-secondary);
  font-style: italic;
  background: color-mix(in srgb, var(--color-warning, #f0a020) 10%, transparent);
  padding: 6px 10px;
  border-radius: 4px;
  border-left: 3px solid var(--color-warning, #f0a020);
}

.consistency-issue,
.consistency-suggestion {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

/* ── Module E：创作模式面板 ──────────────────────────────── */
.mode-panel {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 12px;
  border: 1px solid var(--color-border);
  border-radius: 8px;
  background: color-mix(in srgb, var(--color-accent) 4%, transparent);
}

.mode-panel__head {
  display: flex;
  align-items: center;
  gap: 8px;
}

.mode-panel__summary {
  display: flex;
  flex-direction: column;
  gap: 4px;
  font-size: 13px;
  color: var(--color-text-secondary);
  line-height: 1.5;
}

.mode-panel__head strong {
  color: var(--color-text-primary);
}

.mode-panel__row {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
}

.mode-panel__field {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 140px;
}

.mode-panel__field--wide {
  flex: 1;
  min-width: 220px;
}

.mode-label {
  font-size: 11px;
  font-weight: 600;
  color: var(--color-text-muted);
  text-transform: uppercase;
  letter-spacing: 0.4px;
}

.mode-select {
  height: 32px;
  padding: 0 8px;
  border: 1px solid var(--color-border);
  border-radius: 6px;
  background: var(--color-bg-elevated);
  color: var(--color-text-primary);
  font-size: 13px;
  cursor: pointer;
  outline: none;
  transition: border-color 0.15s;
}

.mode-select:focus {
  border-color: var(--color-primary);
}

.mode-input {
  height: 32px;
  padding: 0 8px;
  border: 1px solid var(--color-border);
  border-radius: 6px;
  background: var(--color-bg-elevated);
  color: var(--color-text-primary);
  font-size: 13px;
  outline: none;
  transition: border-color 0.15s;
  width: 100%;
  box-sizing: border-box;
}

.mode-input:focus {
  border-color: var(--color-primary);
}

.mode-input--sm {
  width: 90px;
}

.revision-modal-body {
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.revision-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.revision-label {
  font-size: 13px;
  font-weight: 500;
  color: var(--color-text-secondary);
}

.revision-label .required {
  color: var(--color-danger, #e53935);
  margin-left: 2px;
}

.revision-textarea {
  width: 100%;
  padding: 8px 12px;
  border: 1px solid var(--color-border);
  border-radius: 6px;
  background: var(--color-bg-elevated);
  color: var(--color-text-primary);
  font-size: 14px;
  line-height: 1.6;
  resize: vertical;
  font-family: inherit;
  transition: border-color 0.15s;
  box-sizing: border-box;
}

.revision-textarea:focus {
  outline: none;
  border-color: var(--color-primary);
}
.role-place-fields { display: grid; gap: 12px; margin: 12px 0; }
.role-place-fields label { display: grid; gap: 5px; font-size: 13px; font-weight: 500; }
.role-place-fields input, .role-place-fields textarea {
  width: 100%; box-sizing: border-box; border: 1px solid var(--color-border); border-radius: 8px;
  padding: 8px 10px; color: var(--color-text-primary); background: var(--color-bg-surface); font: inherit;
}
.word-target { font-size: 12px; color: var(--color-text-muted); margin: 4px 0; }
.word-target .is-deviation { color: var(--color-danger, #dc2626); font-weight: 700; }
.dismissed-toggle { font-size: 12px; color: var(--color-text-muted); display: inline-flex; gap: 4px; align-items: center; }
.consistency-actions { margin-left: auto; display: inline-flex; gap: 2px; }
.text-content--flash { outline: 2px solid var(--color-accent, #d97706); outline-offset: 4px; transition: outline-color 0.3s; }
</style>
