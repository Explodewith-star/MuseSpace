import request from './http'

export interface FirstCaseChapterOneMaterialStatus {
  contractVersion: 2 | 3
  projectId: string
  chapterId: string
  materials: 'AwaitingMaterials' | 'NeedsVerification' | 'MaterialsMatch'
  chapterVersion: number
  taskEvidence: 'NoVerifiedSameRunTask'
}

export interface ProtectedCh1PageFrame {
  pageKey: string
  view: 'ChapterDetail' | 'Other'
  accountId?: string
  projectId: string
  outlineId: string
  chapterId: string
  chapterNumber: number
  // Must come from the SAME owner-guarded chapter-view response as the displayed metadata.
  // Ordinary ChapterResponse, "Original", local history, labels or user input cannot construct this.
  prepared?: {
    evidence: 'OwnerPreparedOriginalCh1V1'
    ownerId: string
    projectId: string
    branchId: string
    outlineId: string
    chapterId: string
    chapterVersion: number
  }
}

const uuid = /^(?!00000000-0000-0000-0000-000000000000)[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/
function validId(id: unknown): id is string { return typeof id === 'string' && uuid.test(id) }
function validVersion(v: unknown): v is number {
  return typeof v === 'number' && Number.isInteger(v) && v > 0 && v <= 4294967295
}

export function chapterOneStatusEnabled(): boolean {
  return import.meta.env.VITE_FIRST_CASE_CH1_MATERIAL_STATUS === 'true'
}

export function bindPreparedCh1Page(frame: ProtectedCh1PageFrame) {
  const a = frame.prepared
  if (!a || a.evidence !== 'OwnerPreparedOriginalCh1V1' || typeof frame.pageKey !== 'string' ||
      !frame.pageKey || frame.view !== 'ChapterDetail' || frame.chapterNumber !== 1 ||
      !validId(frame.accountId) || a.ownerId !== frame.accountId ||
      !validId(frame.projectId) || a.projectId !== frame.projectId ||
      !validId(a.branchId) || !validId(frame.outlineId) || a.outlineId !== frame.outlineId ||
      !validId(frame.chapterId) || a.chapterId !== frame.chapterId || !validVersion(a.chapterVersion)) return
  return { pageKey: frame.pageKey, ownerId: frame.accountId, projectId: a.projectId, branchId: a.branchId,
    outlineId: a.outlineId, chapterId: a.chapterId, chapterVersion: a.chapterVersion }
}

export type BoundPreparedCh1 = NonNullable<ReturnType<typeof bindPreparedCh1Page>>

export function sameProtectedCh1Page(a: BoundPreparedCh1, b: BoundPreparedCh1): boolean {
  return a.pageKey === b.pageKey && a.ownerId === b.ownerId && a.projectId === b.projectId &&
    a.branchId === b.branchId && a.outlineId === b.outlineId && a.chapterId === b.chapterId &&
    a.chapterVersion === b.chapterVersion
}

export function matchChapterOneMaterialStatus(
  value: unknown, expected: BoundPreparedCh1, version: 2 | 3 = 2,
): FirstCaseChapterOneMaterialStatus | undefined {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return
  const response = value as Record<string, unknown>
  if (Object.keys(response).length !== 6 || response.contractVersion !== version ||
      response.projectId !== expected.projectId || response.chapterId !== expected.chapterId ||
      response.chapterVersion !== expected.chapterVersion || response.taskEvidence !== 'NoVerifiedSameRunTask' ||
      (response.materials !== 'AwaitingMaterials' && response.materials !== 'NeedsVerification' &&
        response.materials !== 'MaterialsMatch')) return
  return {
    contractVersion: version, projectId: expected.projectId, chapterId: expected.chapterId,
    chapterVersion: expected.chapterVersion, taskEvidence: 'NoVerifiedSameRunTask',
    materials: response.materials,
  }
}

export async function getFirstCaseChapterOneMaterialStatus(
  target: BoundPreparedCh1, signal: AbortSignal, version: 2 | 3 = 2,
): Promise<unknown> {
  // A pilot must not treat a legacy pin result as evidence of the original-only writer pin.
  // Both GETs accept only resource identity and return Cache-Control: no-store.
  const endpoint = version === 3 ? 'first-case-original-draft-material-status-v3' : 'first-case-material-status-v2'
  return request.get(
    `/projects/${target.projectId}/chapters/${target.chapterId}/${endpoint}`, {
      silent: true, readonlyPanel: true, signal, headers: { 'Cache-Control': 'no-cache, no-store', Pragma: 'no-cache' },
    },
  )
}
