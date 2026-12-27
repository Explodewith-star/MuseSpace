import request from './http'

export type ManuscriptOrigin = 'author' | 'agent-assisted'

export const reviewCriteria = {
  characters: '人物',
  causality: '因果',
  priorContext: '前情',
  suspense: '悬念',
  language: '语言',
  readingInterest: '阅读意愿',
  revisionBasis: '修订依据',
}

export type ReviewNotes = Record<keyof typeof reviewCriteria, string>
export type ReviewDecision = 'passed' | 'needs-revision'

type VersionBinding = {
  grantId: string
  versionId: string
  contentSha256: string
  basisSha256: string
}

export type AuthorReview = Omit<VersionBinding, 'grantId'> & {
  id: string
  requestId: string
  reviewerId: string
  decision: ReviewDecision
  notes: ReviewNotes
  createdAt: string
}

type AuthorAdoption = VersionBinding & {
  id: string
  reviewId: string
  requestId: string
  createdAt: string
}

export type SubmitAuthorReview = VersionBinding & { requestId: string; decision: ReviewDecision; notes: ReviewNotes }
export type AuthorReviewRequest = VersionBinding & { requestId: string; stage: 'prepared' | 'sent' }
export type AdoptAuthorManuscript = VersionBinding & { requestId: string; reviewId: string }

export type AuthorManuscript = {
  grantId: string
  version: {
    id: string
    grantId: string
    requestId: string
    revision: number
    parentId: string | null
    origin: ManuscriptOrigin
    content: string
    contentSha256: string
    basisSha256: string
    createdAt: string
  } | null
  review: AuthorReview | null
  adoption: AuthorAdoption | null
  canAdopt: boolean
  saveOnly?: boolean
  reviewEnabled?: boolean
  backupVerified?: boolean
}

export type SaveAuthorManuscript = {
  grantId: string
  requestId: string
  parentId: string | null
  origin: ManuscriptOrigin
  content: string
  revision?: {
    reviewId: string
    contentSha256: string
    basisSha256: string
    before: string
    original: string
    after: string
    replacement: string
  }
}

function pathFor(projectId: string, chapterId: string) {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if (base !== '/api' && base !== '/api/') throw Error('Author manuscript route unavailable')
  return `/projects/${projectId}/chapters/${chapterId}/protected-author-manuscript-v1`
}

export function bindAuthorVersion(version: NonNullable<AuthorManuscript['version']>): VersionBinding {
  return {
    grantId: version.grantId,
    versionId: version.id,
    contentSha256: version.contentSha256,
    basisSha256: version.basisSha256,
  }
}

export async function readAuthorManuscript(projectId: string, chapterId: string, signal: AbortSignal) {
  return request.get<AuthorManuscript>(pathFor(projectId, chapterId), {
    readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' },
  })
}

export async function readAuthorSaveRequest(projectId: string, chapterId: string, requestId: string, signal: AbortSignal) {
  return request.get<AuthorManuscript>(`${pathFor(projectId, chapterId)}/requests/${encodeURIComponent(requestId)}`, {
    readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' },
  })
}

export async function saveAuthorManuscript(
  projectId: string, chapterId: string, body: SaveAuthorManuscript, signal: AbortSignal,
) {
  return request.post<AuthorManuscript>(`${pathFor(projectId, chapterId)}/versions`, body, { silent: true, signal })
}

export async function readIndependentReview(projectId: string, chapterId: string, signal: AbortSignal) {
  return request.get<AuthorManuscript>(`${pathFor(projectId, chapterId)}/independent-review`, {
    readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' },
  })
}

export async function submitIndependentReview(
  projectId: string, chapterId: string, body: SubmitAuthorReview, signal: AbortSignal,
) {
  return request.post<AuthorManuscript>(`${pathFor(projectId, chapterId)}/independent-review`, body, { silent: true, signal })
}

export async function readIndependentReviewRequest(
  projectId: string, chapterId: string, marker: AuthorReviewRequest, signal: AbortSignal,
) {
  const { requestId, grantId, versionId, contentSha256, basisSha256 } = marker
  return request.get<AuthorManuscript>(
    `${pathFor(projectId, chapterId)}/independent-review/requests/${encodeURIComponent(requestId)}`, {
      params: { grantId, versionId, contentSha256, basisSha256 },
      readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' },
    },
  )
}

export async function adoptAuthorManuscript(
  projectId: string, chapterId: string, body: AdoptAuthorManuscript, signal: AbortSignal,
) {
  return request.post<AuthorManuscript>(`${pathFor(projectId, chapterId)}/adoptions`, body, { silent: true, signal })
}

export async function readAuthorAdoptionRequest(projectId: string, chapterId: string, requestId: string, signal: AbortSignal) {
  return request.get<AuthorManuscript>(`${pathFor(projectId, chapterId)}/adoptions/requests/${encodeURIComponent(requestId)}`, {
    readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' },
  })
}
