import request from './http'
import type { CreativeSessionResponse } from '@/types/models'

const BASE = (projectId: string) => `/projects/${projectId}/creative-sessions`

export function startCreativeSession(
  projectId: string,
  storyOutlineId?: string,
): Promise<CreativeSessionResponse> {
  return request.post(BASE(projectId), { storyOutlineId })
}

export function getCreativeSession(
  projectId: string,
  sessionId: string,
): Promise<CreativeSessionResponse> {
  return request.get(`${BASE(projectId)}/${sessionId}`)
}

export function confirmCreativeSession(
  projectId: string,
  sessionId: string,
): Promise<{ jobEnqueued: boolean; message: string }> {
  return request.post(`${BASE(projectId)}/${sessionId}/confirm`)
}

export function cancelCreativeSession(projectId: string, sessionId: string): Promise<void> {
  return request.delete(`${BASE(projectId)}/${sessionId}`)
}

/**
 * 以 SSE 流方式发送消息。
 * @param onToken   每收到一个 token 调用（追加到当前消息）
 * @param onDone    流结束时调用，ready=true 表示 Agent 已准备好确认
 * @param onError   出错时调用
 */
export async function sendCreativeMessage(
  projectId: string,
  sessionId: string,
  content: string,
  onToken: (token: string) => void,
  onDone: (messageId: string, ready: boolean) => void,
  onError?: (msg: string) => void,
): Promise<void> {
  const token = localStorage.getItem('musespace_token')
  const baseUrl = import.meta.env.VITE_APP_BASE_API || '/api'
  const url = `${baseUrl}/projects/${projectId}/creative-sessions/${sessionId}/messages`

  const resp = await fetch(url, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    body: JSON.stringify({ content }),
  })

  if (!resp.ok || !resp.body) {
    onError?.(`请求失败 (${resp.status})`)
    return
  }

  const reader = resp.body.getReader()
  const decoder = new TextDecoder('utf-8')
  let buffer = ''

  while (true) {
    const { done, value } = await reader.read()
    if (done) break
    buffer += decoder.decode(value, { stream: true })

    // 按 SSE 格式分割：每个事件以 "\n\n" 结尾
    const parts = buffer.split('\n\n')
    buffer = parts.pop() ?? ''

    for (const part of parts) {
      const line = part.trim()
      if (!line.startsWith('data: ')) continue
      try {
        const payload = JSON.parse(line.slice(6))
        if (payload.type === 'token') {
          onToken(payload.content ?? '')
        } else if (payload.type === 'done') {
          onDone(payload.messageId ?? '', payload.ready === true)
        } else if (payload.type === 'error') {
          onError?.(payload.message ?? '生成失败')
        }
      } catch {
        // 忽略解析异常
      }
    }
  }
}
