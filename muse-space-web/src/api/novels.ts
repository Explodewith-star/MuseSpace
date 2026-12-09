import request from './http'
import type { NovelResponse } from '@/types/models'

export const NOVEL_MAX_FILE_BYTES = 50 * 1024 * 1024
export const NOVEL_FILE_TOO_LARGE = '原著文件过大，单文件上限为 50 MiB。'

export interface NovelUploadProgress {
  loaded: number
  total?: number
}

export function getNovels(projectId: string): Promise<NovelResponse[]> {
  return request.get(`/projects/${projectId}/novels`)
}

export function uploadNovel(
  projectId: string,
  file: File,
  title?: string,
  onProgress?: (progress: NovelUploadProgress) => void,
): Promise<NovelResponse> {
  const form = new FormData()
  form.append('file', file)
  const url = title
    ? `/projects/${projectId}/novels?title=${encodeURIComponent(title)}`
    : `/projects/${projectId}/novels`
  return request.post(url, form, {
    silent: true,
    headers: { 'Content-Type': 'multipart/form-data' },
    onUploadProgress: (event) => {
      onProgress?.({
        loaded: event.loaded,
        total: event.total ?? undefined,
      })
    },
  })
}

export function getNovelStatus(projectId: string, novelId: string): Promise<NovelResponse> {
  return request.get(`/projects/${projectId}/novels/${novelId}/status`)
}

export function deleteNovel(projectId: string, novelId: string): Promise<void> {
  return request.delete(`/projects/${projectId}/novels/${novelId}`)
}
