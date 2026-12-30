import request from './http'
import type { ChapterResponse, CreateChapterRequest, UpdateChapterRequest } from '@/types/models'

export function getChapters(
  projectId: string,
  storyOutlineId?: string,
): Promise<ChapterResponse[]> {
  return request.get(`/projects/${projectId}/chapters`, {
    params: storyOutlineId ? { storyOutlineId } : undefined,
  })
}

export function getChapter(projectId: string, chapterId: string): Promise<ChapterResponse> {
  return request.get(`/projects/${projectId}/chapters/${chapterId}`)
}

export function createChapter(
  projectId: string,
  data: CreateChapterRequest,
): Promise<ChapterResponse> {
  return request.post(`/projects/${projectId}/chapters`, data)
}

export function updateChapter(
  projectId: string,
  chapterId: string,
  data: UpdateChapterRequest,
): Promise<ChapterResponse> {
  return request.put(`/projects/${projectId}/chapters/${chapterId}`, data)
}

export function deleteChapter(projectId: string, chapterId: string): Promise<void> {
  return request.delete(`/projects/${projectId}/chapters/${chapterId}`)
}

/** 批量删除章节（级联删除 Scene / 草稿 / 定稿） */
export function batchDeleteChapters(projectId: string, chapterIds: string[]): Promise<number> {
  return request.post(`/projects/${projectId}/chapters/batch-delete`, { chapterIds })
}

/**
 * 批量重排章节编号。chapterIds 顺序即为目标编号（首项 → startNumber，默认 1）。
 * 用于消除"删除章节后编号空洞"。返回实际更新数量。
 */
export function batchReorderChapters(
  projectId: string,
  chapterIds: string[],
  startNumber = 1,
  storyOutlineId?: string,
): Promise<number> {
  return request.post(`/projects/${projectId}/chapters/batch-reorder`, {
    storyOutlineId,
    chapterIds,
    startNumber,
  })
}

/** 触发章节自动规划（写回 conflict/emotionCurve/keyCharacterIds/mustIncludePoints） */
export function autoPlanChapter(projectId: string, chapterId: string): Promise<string> {
  return request.post(`/projects/${projectId}/chapters/${chapterId}/auto-plan`)
}

/** 为单个章节补充缺失的计划字段（conflict / emotionCurve / mustIncludePoints） */
export function enrichChapterPlan(projectId: string, chapterId: string): Promise<string> {
  return request.post(`/projects/${projectId}/chapters/${chapterId}/enrich-plan`)
}

/** 触发章节草稿生成 */
export interface GenerateChapterDraftRequest {
  disclosures?: { actor: string; knowledge: string; expression: string; readerLimit: string }[]
  requestId?: string
  referenceText?: string
  referenceFocus?: string
  referenceStrength?: string
  includeNovelContext?: boolean
  // Module E：续写/外传模式
  generationMode?: 'Original' | 'ContinueFromOriginal' | 'SideStoryFromOriginal' | 'ExpandOrRewrite'
  sourceNovelId?: string
  continuationStartChapterNumber?: number
  originalRangeStart?: number
  originalRangeEnd?: number
  relatedCharacterIds?: string[]
  branchTopic?: string
  divergencePolicy?: 'StrictCanon' | 'SoftCanon' | 'AlternateTimeline'
}

export interface ChapterDraftTask {
  id: string
  requestId?: string
  recoveryAttemptId?: string
  chapterId: string
  status: 'Pending' | 'Running' | 'Completed' | 'Failed'
  stage?: string
  errorMessage?: string
  failureCode?: string
  receiptState?: 'missing' | 'unconfirmed' | 'received' | 'saved' | 'expired' | 'rejected'
  costState?: 'notStarted' | 'usageRecorded' | 'unknown'
  canSubmitNewRequest?: boolean
  postProcessingWarning?: string
  traceWarning?: string
  postProcessingPending: boolean
  createdAt: string
  startedAt?: string
  finishedAt?: string
  durationMs?: number
  provider?: string
  model?: string
  reviewTaskId?: string
  candidateText?: string
  candidateLength: number
  validation: { dimension: string; evidence: string }[]
}

export function generateChapterDraft(
  projectId: string,
  chapterId: string,
  data?: GenerateChapterDraftRequest,
): Promise<ChapterDraftTask> {
  return request.post(`/projects/${projectId}/chapters/${chapterId}/generate-draft`, data ?? {}, { silent: true })
}

export function getChapterDraftTask(projectId: string, chapterId: string, taskId?: string) {
  return request.get<ChapterDraftTask | null>(`/projects/${projectId}/chapters/${chapterId}/generate-draft`, {
    params: taskId ? { taskId } : undefined,
    silent: true,
  })
}

export function getChapterDraftRequest(projectId: string, chapterId: string, requestId: string) {
  return request.get<ChapterDraftTask>(`/projects/${projectId}/chapters/${chapterId}/generate-draft`, {
    params: { requestId },
    silent: true,
  })
}

export function abandonChapterDraftTask(projectId: string, chapterId: string, taskId: string) {
  return request.post<ChapterDraftTask>(
    `/projects/${projectId}/chapters/${chapterId}/generate-draft/tasks/${taskId}/abandon`, {}, { silent: true })
}

export interface TaskRecovery {
  taskId: string; newTaskId?: string; state: string; stateLabel: string
  attemptNumber: number; rowVersion: number; idempotencyKey?: string; hasSavedResult: boolean
  canRecheck: boolean; canSafeRetry: boolean; canRestoreSaved: boolean; canConfirmFailedRegenerate: boolean
  message: string; traceJson?: string
}
const recoveryBase = (p: string, c: string, t: string) => `/projects/${p}/chapters/${c}/generate-draft/tasks/${t}/recovery`
export function recheckTaskRecovery(p: string, c: string, t: string) {
  return request.get<TaskRecovery>(recoveryBase(p, c, t), { silent: true })
}
export function taskRecoveryAction(p: string, c: string, t: string, action: 'safe-retry' | 'restore-saved' | 'confirm-failed-regenerate', rowVersion?: number) {
  return request.post<TaskRecovery>(`${recoveryBase(p, c, t)}/${action}`,
    { expectedRowVersion: rowVersion, confirm: action === 'confirm-failed-regenerate' }, { silent: true })
}

export interface ChapterFinalVersion { id: string; finalText: string; archivedAt: string }

export function listChapterFinalVersions(projectId: string, chapterId: string) {
  return request.get<ChapterFinalVersion[]>(`/projects/${projectId}/chapters/${chapterId}/final-versions`, { silent: true })
}

export interface DraftRecoveryRequest {
  requestId: string
  expectedFailedTaskId: string
  expectedChapterVersion: number
  instruction: string
}

export function createDraftRecoveryAttempt(projectId: string, chapterId: string, data: DraftRecoveryRequest) {
  return request.post<ChapterDraftTask>(`/projects/${projectId}/chapters/${chapterId}/draft-recovery-attempts`, data, { silent: true })
}

export function getDraftRecoveryAttempt(projectId: string, chapterId: string, requestId: string) {
  return request.get<ChapterDraftTask>(`/projects/${projectId}/chapters/${chapterId}/draft-recovery-attempts/${requestId}`, { silent: true })
}

export type ChapterDraftRun = Pick<ChapterDraftTask,
  'id' | 'status' | 'stage' | 'failureCode' | 'errorMessage' | 'createdAt' | 'provider' | 'model'
  | 'postProcessingPending' | 'postProcessingWarning' | 'traceWarning'>

export interface ChapterDraftTrace {
  buildVersion: string
  chapterVersion?: number
  contract?: {
    sceneGoal?: string
    conflict?: string
    emotionCurve?: string
    planSummary?: string
    boundaryInstruction?: string
    mustIncludePoints: string[]
    continuationSource?: { number: number; title?: string; isFinal: boolean; textHash: string }
  }
  writerInput?: {
    template: string
    templateVersion: string
    templateHash: string
    systemPrompt: string
    userPrompt: string
    fields: { key: string; hasValue: boolean; inTemplate: boolean }[]
    estimatedTokens: number
    tokenBudget?: number
  }
  writerRequested: boolean
  writerResponded: boolean
  writerInputTokens: number
  writerOutputTokens: number
  originalDraft?: string
  savedTextHash?: string
  savedSummary?: string
  selectedSourceEvidence?: {
    policyVersion: number
    state: 'PASS' | 'HOLD'
    reason: string
    pin?: { sourceChapterId: string; sourceNumber: number; sourceFinalSha256: string }
    coverage?: { index: number; start: number; length: number; kind: string; claims: {
      candidateStart: number; candidateLength: number; sourceStart: number; sourceLength: number; mode: string
    }[] }[]
  } | null
  postProcessing?: {
    step: string; chapterId: string; taskId: string; textHash: string; archived: boolean
    items: { title: string; detail?: string; targetId?: string; excerpt?: string }[]
  }[]
  steps: { step: string; status: string; durationMs?: number }[]
  materials: { id: string; kind: string; label: string; reason: string; promptField?: string }[]
  materialNotes: string[]
  paragraphAudits?: Array<{
    round: number
    textHash: string
    total: number
    reviewed: number
    calls: number
    complete: boolean
    issues: Array<{ paragraph: number; kind: string; point: number; quote: string; reason: string }>
  }>
  structuralIssues: string[]
  reviews: {
    round: number
    attempt?: number
    textHash?: string
    ruleVersion?: string
    reviewModel?: string
    modelEvidence?: string
    programChecks?: string[]
    recheckedIndexes?: number[]
    status: string
    overallScore?: number
    scores: { dimension: string; score: number; blocking: boolean; evidence?: string }[]
    mustInclude: { index: number; met: boolean | null; evidenceFound: boolean; evidence?: string; evidenceExcerpts?: string[]; requirement?: string; literalMatched?: boolean; finding?: string; reason?: string; modelFinding?: string; modelReason?: string; quotesRestored?: boolean }[]
    evidence?: string
    repairInstruction?: string
    systemPrompt: string
    userPrompt: string
  }[]
  repairs: { round: number; instruction?: string; output?: string; userPrompt?: string; systemPrompt?: string; sourceTextHash?: string; error?: string }[]
}

export interface ChapterDraftTraceDetails {
  task: ChapterDraftRun
  trace: ChapterDraftTrace | null
  candidateText?: string
}

export function getChapterDraftRuns(projectId: string, chapterId: string, offset: number, status = '') {
  return request.get<{ apiRevision?: string; runs: ChapterDraftRun[]; newerOffset: number | null; olderOffset: number | null }>(
    `/projects/${projectId}/chapters/${chapterId}/generate-draft/runs`, {
    params: { offset, status: status || undefined },
    silent: true,
  })
}

export function getChapterDraftTrace(projectId: string, chapterId: string, taskId: string) {
  return request.get<ChapterDraftTraceDetails>(
    `/projects/${projectId}/chapters/${chapterId}/generate-draft/runs/${taskId}`,
    { silent: true },
  )
}

/** 一键采用为定稿的响应体 */
export interface AdoptDraftResponse {
  adopted: boolean
  finalLength: number
  status?: number
  previousFinalLength: number
  draftLength: number
}

/**
 * 一键将草稿采用为定稿。
 * - 草稿为空 → 抛错（toast 提示）。
 * - 定稿已有内容且未传 overrideExisting=true → 后端返回 409，调用方应捕获并弹二次确认。
 *   409 时 axios 会进入 reject 分支，需通过 silent + 自行解析 error.response.data 处理。
 */
export function adoptChapterDraft(
  projectId: string,
  chapterId: string,
  overrideExisting = false,
  expected?: { expectedTaskId: string; expectedDraftHash: string; expectedChapterVersion: number },
): Promise<AdoptDraftResponse> {
  return request.post(
    `/projects/${projectId}/chapters/${chapterId}/adopt-draft`,
    { overrideExisting, ...expected },
    // 静默模式：让调用方自行处理 409，不要走全局 toast
    { silent: true },
  )
}

/** Managed adoption binds the exact authenticated session at dispatch; never re-read a changed account token. */
export async function adoptManagedChapterDraft(
  projectId: string, chapterId: string, authorization: string,
  expected: { expectedTaskId: string; expectedDraftHash: string; expectedChapterVersion: number },
): Promise<AdoptDraftResponse> {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if ((base !== '/api' && base !== '/api/') || !authorization) throw Error('Managed adoption session unavailable')
  const res = await fetch(`/api/projects/${projectId}/chapters/${chapterId}/adopt-draft`, {
    method: 'POST', mode: 'same-origin', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
    signal: AbortSignal.timeout(120_000),
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${authorization}` },
    body: JSON.stringify({ overrideExisting: false, ...expected }),
  })
  if (res.status !== 200) throw Error('Managed adoption unconfirmed')
  const raw = await res.json()
  if (raw?.success !== true || raw.data?.adopted !== true || typeof raw.data.finalLength !== 'number')
    throw Error('Managed adoption unconfirmed')
  return raw.data as AdoptDraftResponse
}

/** Role-continuation placement is a separate server-scoped path, never generic chapter creation. */
export async function placeNextRoleChapter(
  projectId: string, chapterId: string, authorization: string,
  input: { expectedTaskId: string; expectedDraftHash: string; expectedChapterVersion: number;
    expectedSelectionId: string; title: string; goal: string; summary: string },
): Promise<ChapterResponse> {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if ((base !== '/api' && base !== '/api/') || !authorization) throw Error('Role placement session unavailable')
  const res = await fetch(`/api/projects/${projectId}/chapters/${chapterId}/place-next-role-chapter`, {
    method: 'POST', mode: 'same-origin', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
    signal: AbortSignal.timeout(120_000),
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${authorization}` },
    body: JSON.stringify(input),
  })
  if (res.status !== 200 && res.status !== 201) throw Error('Role placement unconfirmed')
  const raw = await res.json()
  if (raw?.success !== true || !raw.data || typeof raw.data.id !== 'string')
    throw Error('Role placement unconfirmed')
  return raw.data as ChapterResponse
}

/** 触发草稿修改（基于用户指令对已有草稿进行重写） */
export interface ReviseDraftRequest {
  instruction: string
  selectedPassage?: string
}

export function reviseDraft(
  projectId: string,
  chapterId: string,
  data: ReviseDraftRequest,
): Promise<string> {
  return request.post(`/projects/${projectId}/chapters/${chapterId}/revise-draft`, data)
}

// ─── A3 批量章节草稿生成 ───────────────────────────────────────────────────

/// <summary>批量生成草稿请求体。</summary>
export interface BatchGenerateDraftRequest {
  storyOutlineId?: string
  fromNumber: number
  toNumber: number
  /** 是否跳过已有草稿的章节，默认 false（覆盖原草稿）。 */
  skipChaptersWithDraft?: boolean
  /** 是否在生成草稿前自动填充写作计划，默认 true。 */
  autoFillPlan?: boolean
}

/** 批量生成任务内单章项。 */
export interface ChapterBatchDraftRunItemResponse {
  id: string
  chapterId: string
  chapterNumber: number
  status:
    | 'Pending'
    | 'Planning'
    | 'Drafting'
    | 'PostProcessing'
    | 'Completed'
    | 'Failed'
    | 'Skipped'
  startedAt?: string | null
  finishedAt?: string | null
  errorMessage?: string | null
}

/** 批量生成任务的运行状态。 */
export interface ChapterBatchDraftRunResponse {
  id: string
  storyProjectId: string
  storyOutlineId: string
  fromNumber: number
  toNumber: number
  totalCount: number
  completedCount: number
  failedCount: number
  skippedCount: number
  failedChapterIds: string[]
  currentChapterId?: string | null
  status:
    | 'Pending'
    | 'Running'
    | 'Recovering'
    | 'Completed'
    | 'PartiallyFailed'
    | 'Cancelled'
    | 'Failed'
  cancelRequested: boolean
  createdAt: string
  startedAt?: string | null
  finishedAt?: string | null
  errorMessage?: string | null
  currentStage?: string | null
  lastHeartbeatAt?: string | null
  isHeartbeatStale?: boolean
  recoveryCount?: number
  items?: ChapterBatchDraftRunItemResponse[]
}

/** 默认上限。 */
export const DEFAULT_BATCH_DRAFT_SIZE = 5

/** 硬上限。 */
export const HARD_MAX_BATCH_DRAFT_SIZE = 10

/** 提交批量生成任务。 */
export function batchGenerateDrafts(
  projectId: string,
  payload: BatchGenerateDraftRequest,
): Promise<ChapterBatchDraftRunResponse> {
  return request.post(
    `/projects/${projectId}/chapters/batch-generate-draft`,
    payload,
  )
}

/** 查询单个批次状态。 */
export function getChapterBatchRun(
  projectId: string,
  runId: string,
): Promise<ChapterBatchDraftRunResponse> {
  return request.get(`/projects/${projectId}/chapter-batch-runs/${runId}`)
}

/** 列出最近批次（默认 10 条）。 */
export function listChapterBatchRuns(
  projectId: string,
  take = 10,
  storyOutlineId?: string,
): Promise<ChapterBatchDraftRunResponse[]> {
  return request.get(`/projects/${projectId}/chapter-batch-runs`, {
    params: storyOutlineId ? { take, storyOutlineId } : { take },
  })
}

/** 请求中止：当前章节完成后停止后续。 */
export function cancelChapterBatchRun(
  projectId: string,
  runId: string,
): Promise<boolean> {
  return request.post(
    `/projects/${projectId}/chapter-batch-runs/${runId}/cancel`,
  )
}
