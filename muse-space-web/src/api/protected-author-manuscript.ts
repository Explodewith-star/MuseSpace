import request from './http'

export type ManuscriptOrigin = 'author' | 'agent-assisted'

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
    createdAt: string
  } | null
}

export type SaveAuthorManuscript = {
  grantId: string
  requestId: string
  parentId: string | null
  origin: ManuscriptOrigin
  content: string
}

function pathFor(projectId: string, chapterId: string) {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if (base !== '/api' && base !== '/api/') throw Error('Author manuscript route unavailable')
  return `/projects/${projectId}/chapters/${chapterId}/protected-author-manuscript-v1`
}

export async function readAuthorManuscript(projectId: string, chapterId: string, signal: AbortSignal) {
  return request.get<AuthorManuscript>(pathFor(projectId, chapterId), {
    readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' },
  })
}

export async function saveAuthorManuscript(
  projectId: string, chapterId: string, body: SaveAuthorManuscript, signal: AbortSignal,
) {
  return request.post<AuthorManuscript>(`${pathFor(projectId, chapterId)}/versions`, body, { silent: true, signal })
}
