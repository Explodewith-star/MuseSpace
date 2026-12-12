import request from './http'
import type {
  AgentSuggestionResponse,
  ConsistencyCheckRequest,
  BatchResolveSuggestionsRequest,
  OutlinePlanRequest,
  ImportOutlineRequest,
  RegenerateOutlineVolumeRequest,
  SuggestionStatus,
} from '@/types/models'

export function getSuggestions(
  projectId: string,
  params?: { category?: string; status?: SuggestionStatus; targetEntityId?: string },
): Promise<AgentSuggestionResponse[]> {
  return request.get(`/projects/${projectId}/suggestions`, { params })
}

export function getSuggestionById(
  projectId: string,
  id: string,
): Promise<AgentSuggestionResponse> {
  return request.get(`/projects/${projectId}/suggestions/${id}`)
}

export function acceptSuggestion(
  projectId: string,
  id: string,
): Promise<AgentSuggestionResponse> {
  return request.post(`/projects/${projectId}/suggestions/${id}/accept`)
}

export function applySuggestion(
  projectId: string,
  id: string,
): Promise<AgentSuggestionResponse> {
  return request.post(`/projects/${projectId}/suggestions/${id}/apply`)
}

export function ignoreSuggestion(
  projectId: string,
  id: string,
): Promise<boolean> {
  return request.post(`/projects/${projectId}/suggestions/${id}/ignore`)
}

export function reApplySuggestion(
  projectId: string,
  id: string,
): Promise<AgentSuggestionResponse> {
  return request.post(`/projects/${projectId}/suggestions/${id}/re-apply`)
}

export function deleteSuggestion(
  projectId: string,
  id: string,
): Promise<boolean> {
  return request.delete(`/projects/${projectId}/suggestions/${id}`)
}

export function batchResolveSuggestions(
  projectId: string,
  data: BatchResolveSuggestionsRequest,
): Promise<number> {
  return request.post(`/projects/${projectId}/suggestions/batch-resolve`, data)
}

export function triggerConsistencyCheck(
  projectId: string,
  data: ConsistencyCheckRequest,
): Promise<string> {
  return request.post(`/projects/${projectId}/suggestions/consistency-check`, data)
}

export function triggerCharacterConsistencyCheck(
  projectId: string,
  data: ConsistencyCheckRequest,
): Promise<string> {
  return request.post(`/projects/${projectId}/suggestions/character-consistency-check`, data)
}

export function triggerOutlinePlan(
  projectId: string,
  data: OutlinePlanRequest,
): Promise<string> {
  return request.post(`/projects/${projectId}/suggestions/outline-plan`, data)
}

export function importOutline(
  projectId: string,
  data: ImportOutlineRequest,
): Promise<number> {
  return request.post(`/projects/${projectId}/suggestions/outline-import`, data)
}

/** 对大纲建议中的指定卷重做。 */
export function regenerateOutlineVolume(
  projectId: string,
  suggestionId: string,
  volumeNumber: number,
  data?: RegenerateOutlineVolumeRequest,
): Promise<string> {
  return request.post(
    `/projects/${projectId}/suggestions/${suggestionId}/volumes/${volumeNumber}/regenerate`,
    data ?? {},
  )
}

/** 更新建议正文 JSON（用于大纲编辑后保存，允许任意状态）。 */
export function updateSuggestionContent(
  projectId: string,
  id: string,
  contentJson: string,
): Promise<import('@/types/models').AgentSuggestionResponse> {
  return request.patch(`/projects/${projectId}/suggestions/${id}/content`, { contentJson })
}

export function getChapterChecks(projectId: string, chapterId: string) {
  return request.get<AgentSuggestionResponse[]>('/projects/' + projectId + '/chapters/' + chapterId + '/generate-draft/checks')
}
