import request from './http'

export type MixedContinuationPreview = {
  native: { source: 'native'; selectionId: string }
  collaboration: { source: 'author-collaboration'; pin: { selectionId: string } }
  writerPreflight: { fitsBudget: boolean }
}

export async function readMixedContinuationPreview(projectId: string, chapterId: string, signal: AbortSignal) {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if (base !== '/api' && base !== '/api/') throw Error('Mixed continuation route unavailable')
  return request.get<MixedContinuationPreview>(
    `/projects/${projectId}/chapters/${chapterId}/prepared-continuation-materials-v1/mixed-preview`,
    { readonlyPanel: true, silent: true, signal, headers: { 'Cache-Control': 'no-cache, no-store' } },
  )
}
