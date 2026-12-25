import request from './http'
import type { NativePage, NativePin } from './first-case-native-draft-contract'

const pathFor = (page: NativePage) => `/projects/${page.projectId}/chapters/${page.chapterId}/first-case-native-draft-v1`
function requireSameOrigin() {
  const base = import.meta.env.VITE_APP_BASE_API || '/api'
  if (base !== '/api' && base !== '/api/') throw Error('Native route unavailable')
}
export function readFirstCaseNativeDraft(page: NativePage, requestId?: string, signal?: AbortSignal) {
  requireSameOrigin()
  return request.get(pathFor(page), {
    readonlyPanel: true, silent: true, signal, params: requestId ? { requestId } : undefined,
    headers: { 'Cache-Control': 'no-cache, no-store', Pragma: 'no-cache' },
  })
}
export async function submitFirstCaseNativeDraft(page: NativePage, pin: NativePin): Promise<unknown> {
  requireSameOrigin()
  const token = localStorage.getItem('musespace_token')
  if (!token) throw Error('Native session unavailable')
  const res = await fetch('/api' + pathFor(page), {
    method: 'POST', mode: 'same-origin', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
    signal: AbortSignal.timeout(120_000), headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` },
    body: JSON.stringify({ runId: pin.runId, requestId: pin.requestId, taskId: pin.taskId,
      approvedChapterVersion: pin.approvedChapterVersion, approvalSha256: pin.approvalSha256 }),
  })
  if (res.status !== 202) throw Error('Native submission unconfirmed')
  const data: unknown = await res.json()
  if (!data || typeof data !== 'object' || !('success' in data) || data.success !== true || !('data' in data))
    throw Error('Native submission unconfirmed')
  return data.data
}
