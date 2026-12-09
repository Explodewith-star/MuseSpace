import request from './http'

export interface BackgroundTaskResponse {
  id: string
  projectId?: string
  chapterId?: string
  taskType: string
  status: string
  progress: number
  title: string
  statusMessage?: string
  errorMessage?: string
  failureCode?: string
  durationMs?: number
  postProcessingWarning?: string
  createdAt: string
  updatedAt: string
}

export function getActiveTasks(): Promise<BackgroundTaskResponse[]> {
  return request.get('/tasks/active')
}

export function getRecentTasks(limit = 50): Promise<BackgroundTaskResponse[]> {
  return request.get('/tasks', { params: { limit }, silent: true })
}
