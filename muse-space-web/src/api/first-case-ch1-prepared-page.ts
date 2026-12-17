import request from './http'
import type { ProtectedCh1PageFrame } from './first-case-ch1-material-status'

export interface PreparedPageClues {
  pageKey: string
  localEpoch: number
  viewName: string
  routeProjectId?: string
  routeChapterId?: string
  viewerId?: string
  projectId?: string
  projectOwnerId?: string | null
  projectType?: string
  chapterProjectId?: string
  chapterId?: string
  chapterNumber?: number
  chapterOutlineId?: string
  outlineId?: string
  outlineProjectId?: string
  outlineBranchId?: string | null
  outlineIndex?: number
  outlineMode?: string
  outlineIsDefault?: boolean
  outlineParentId?: string | null
  paused: boolean
}

const uuid = /^(?!00000000-0000-0000-0000-000000000000)[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/
function validId(value: unknown): value is string { return typeof value === 'string' && uuid.test(value) }
function validVersion(value: unknown): value is number {
  return typeof value === 'number' && Number.isInteger(value) && value >= 1 && value <= 4294967295
}

export function preparedPageRequest(clues: PreparedPageClues) {
  // Ordinary page fields are ONLY a cheap prefilter. They do not establish prepared first-case scope.
  if (!clues.pageKey || !Number.isSafeInteger(clues.localEpoch) || clues.paused || clues.viewName !== 'ChapterDetail' ||
      !validId(clues.viewerId) || clues.viewerId !== clues.projectOwnerId || clues.projectType !== '原创主线' ||
      !validId(clues.projectId) || clues.projectId !== clues.routeProjectId ||
      clues.chapterProjectId !== clues.projectId || clues.outlineProjectId !== clues.projectId ||
      !validId(clues.chapterId) || clues.chapterId !== clues.routeChapterId || clues.chapterNumber !== 1 ||
      !validId(clues.outlineId) || clues.chapterOutlineId !== clues.outlineId ||
      !validId(clues.outlineBranchId) || clues.outlineIndex !== 1 || clues.outlineMode !== 'Original' ||
      clues.outlineIsDefault !== true || clues.outlineParentId != null) return
  return { pageKey: clues.pageKey, localEpoch: clues.localEpoch, projectId: clues.projectId, chapterId: clues.chapterId,
    outlineId: clues.outlineId, branchId: clues.outlineBranchId, viewerId: clues.viewerId }
}

export type PreparedPageRequest = NonNullable<ReturnType<typeof preparedPageRequest>>

export function samePreparedPageRequest(a: PreparedPageRequest, b: PreparedPageRequest): boolean {
  return a.pageKey === b.pageKey && a.localEpoch === b.localEpoch && a.projectId === b.projectId &&
    a.chapterId === b.chapterId && a.outlineId === b.outlineId && a.branchId === b.branchId && a.viewerId === b.viewerId
}

function record(value: unknown, keys: readonly string[]): Record<string, unknown> | undefined {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return
  const object = value as Record<string, unknown>
  if (Object.keys(object).length !== keys.length || !keys.every(k => Object.prototype.hasOwnProperty.call(object, k))) return
  return object
}

export function frameFromPreparedPage(data: unknown, expected: PreparedPageRequest): ProtectedCh1PageFrame | undefined {
  const envelope = record(data, ['contractVersion', 'page', 'prepared'])
  if (envelope?.contractVersion !== 1) return
  const page = record(envelope.page, ['projectId', 'outlineId', 'chapterId', 'chapterNumber', 'chapterVersion'])
  const scope = record(envelope.prepared, ['evidence', 'ownerId', 'projectId', 'branchId', 'outlineId', 'chapterId', 'chapterVersion'])
  if (!page || !scope || page.chapterNumber !== 1 || page.projectId !== expected.projectId ||
      page.outlineId !== expected.outlineId || page.chapterId !== expected.chapterId || !validVersion(page.chapterVersion) ||
      scope.evidence !== 'OwnerPreparedOriginalCh1V1' || scope.ownerId !== expected.viewerId ||
      scope.projectId !== page.projectId || scope.outlineId !== page.outlineId || scope.chapterId !== page.chapterId ||
      scope.chapterVersion !== page.chapterVersion || scope.branchId !== expected.branchId) return

  // The only version represented here comes from the consistent bridge header; no editor or history field was read.
  return {
    pageKey: expected.pageKey, view: 'ChapterDetail', accountId: expected.viewerId,
    projectId: expected.projectId, outlineId: expected.outlineId, chapterId: expected.chapterId, chapterNumber: 1,
    prepared: {
      evidence: 'OwnerPreparedOriginalCh1V1', ownerId: expected.viewerId, projectId: expected.projectId,
      branchId: expected.branchId, outlineId: expected.outlineId, chapterId: expected.chapterId,
      chapterVersion: page.chapterVersion,
    },
  }
}

export async function getPreparedChapterOnePage(target: PreparedPageRequest, signal: AbortSignal): Promise<unknown> {
  return request.get(
    `/projects/${target.projectId}/chapters/${target.chapterId}/prepared-first-case-page-v1`, {
      silent: true, readonlyPanel: true, signal, headers: { 'Cache-Control': 'no-cache, no-store', Pragma: 'no-cache' },
    },
  )
}
