import request from './http'
import type { PreparedPageRequest } from './first-case-ch1-prepared-page'

export type OriginalDraftTrial = {
  policyVersion: 1
  state: 'ready' | 'waiting' | 'held' | 'saved'
  ownerId: string
  projectId: string
  branchId: string
  outlineId: string
  chapterId: string
  chapterVersion: number
  taskId: string
  requestId: string
}

const id = /^(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/
const marker = 'OriginalDraftOnlyV1'
// Leave margin over the dedicated proxy's 210s. This is not a retry or a GET timeout.
const submitTimeoutMs = 225_000
const reads = {
  silent: true, readonlyPanel: true, headers: { 'Cache-Control': 'no-cache, no-store', Pragma: 'no-cache' },
}
const trialPath = (p: PreparedPageRequest) =>
  `/projects/${p.projectId}/chapters/${p.chapterId}/first-case-original-draft-v1`

export function originalDraftTrialEnabled(): boolean {
  return import.meta.env.VITE_FIRST_CASE_ORIGINAL_DRAFT === 'true'
}

function record(value: unknown): Record<string, unknown> | undefined {
  return value != null && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : undefined
}

export function matchOriginalDraftTrial(value: unknown, page: PreparedPageRequest, frozen?: OriginalDraftTrial): OriginalDraftTrial | undefined {
  const r = record(value)
  if (!r || r.policyVersion !== 1 ||
      (r.state !== 'ready' && r.state !== 'waiting' && r.state !== 'held' && r.state !== 'saved') ||
      r.ownerId !== page.viewerId || r.projectId !== page.projectId || r.branchId !== page.branchId ||
      r.outlineId !== page.outlineId || r.chapterId !== page.chapterId ||
      typeof r.taskId !== 'string' || !id.test(r.taskId) ||
      typeof r.requestId !== 'string' || !id.test(r.requestId) ||
      typeof r.chapterVersion !== 'number' || !Number.isInteger(r.chapterVersion) ||
      r.chapterVersion < 1 || r.chapterVersion > 4294967295 ||
      (frozen && (r.taskId !== frozen.taskId || r.requestId !== frozen.requestId || r.chapterVersion !== frozen.chapterVersion)))
    return
  // Retain only the permitted IDs and state, never extra server fields.
  return {
    policyVersion: 1, state: r.state,
    ownerId: page.viewerId, projectId: page.projectId, branchId: page.branchId, outlineId: page.outlineId, chapterId: page.chapterId,
    chapterVersion: r.chapterVersion, taskId: r.taskId, requestId: r.requestId,
  }
}

function requireSameOriginApi() {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if (base !== '/api' && base !== '/api/') throw new Error('Original-only route unavailable')
}

export function readOriginalDraftTrial(page: PreparedPageRequest, taskId?: string) {
  requireSameOriginApi()
  // Undefined is a scope discovery only. Once bound, all reads use the original task ID.
  return request.get(trialPath(page), { ...reads, params: taskId ? { taskId } : undefined })
}

export async function submitOriginalDraftTrial(page: PreparedPageRequest, bound: OriginalDraftTrial): Promise<unknown> {
  // Deliberately same-origin. No global 401 handler can sign out a different session while this POST is pending.
  requireSameOriginApi()
  const token = localStorage.getItem('musespace_token')
  if (!token) throw new Error('Original-only session unavailable')
  const res = await fetch('/api' + trialPath(page), {
    method: 'POST', mode: 'same-origin', cache: 'no-store', redirect: 'error',
    credentials: 'same-origin', signal: AbortSignal.timeout(submitTimeoutMs),
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` },
    body: JSON.stringify({ taskId: bound.taskId, requestId: bound.requestId, chapterVersion: bound.chapterVersion }),
  })
  if (!res.ok) throw new Error('Original-only submission unconfirmed')
  const envelope = record(await res.json())
  if (envelope?.success !== true) throw new Error('Original-only submission unconfirmed')
  return envelope.data
}

export async function readTrialOriginalDraft(page: PreparedPageRequest, bound: OriginalDraftTrial): Promise<string | undefined> {
  if (bound.state !== 'saved') return
  requireSameOriginApi()
  // Reuse existing scoped task trace; this marker cannot be found in ordinary or full-approval tracks.
  const value = record(await request.get(
    `/projects/${page.projectId}/chapters/${page.chapterId}/generate-draft/runs/${bound.taskId}`, reads))
  const run = record(value?.task)
  const trace = record(value?.trace)
  if (!run || run.id !== bound.taskId || run.status !== 'Completed' || run.postProcessingPending !== false ||
      !trace || trace.chapterVersion !== bound.chapterVersion || trace.writerRequested !== true || trace.writerResponded !== true ||
      !Array.isArray(trace.steps) || trace.steps.length !== 1 || value?.candidateText != null) return
  const step = record(trace.steps[0])
  return step?.step === marker && step.status === 'Completed' &&
    typeof trace.originalDraft === 'string' && trace.originalDraft.trim().length > 0 ? trace.originalDraft : undefined
}

export function lockOriginalDraftTrialOnce(permit: OriginalDraftTrial): boolean {
  // UX only. The deployed server must claim the same persisted task and the meter must fence its sole physical send.
  const key = `musespace:original-draft-v1:${permit.ownerId}:${permit.projectId}:${permit.chapterId}:${permit.taskId}:${permit.requestId}`
  try {
    if (sessionStorage.getItem(key) != null) return false
    sessionStorage.setItem(key, 'started')
    return sessionStorage.getItem(key) === 'started'
  } catch { return false }
}

export function originalDraftTrialWasLocked(permit: OriginalDraftTrial): boolean {
  const key = `musespace:original-draft-v1:${permit.ownerId}:${permit.projectId}:${permit.chapterId}:${permit.taskId}:${permit.requestId}`
  try { return sessionStorage.getItem(key) != null } catch { return true }
}
