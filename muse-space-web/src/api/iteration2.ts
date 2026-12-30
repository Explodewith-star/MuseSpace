import request from './http'

/** round2（2026-12-30）：知识台账/因果/盲读评审/伏笔预警/脑暴/版本库。 */
export interface KnowledgeItem {
  id: string
  characterName: string
  factKey: string
  fact: string
  keywords: string | null
  validFromChapter: number
  validToChapter: number | null
  confidence: number
  status: string
  writerVisible: boolean
}
export interface Iteration2Overview {
  knowledge: KnowledgeItem[]
  evolution: { factKey: string; versions: KnowledgeItem[] }[]
  causalityWarnings: { eventId: string; chapter: number; eventText: string; reason: string }[]
  eventCount: number
  foreshadowWarnings: { threadId: string; title: string; level: string; detail: string }[]
  latestFinalChapter: number
  reviews: {
    id: string
    chapter: number
    reviewer: string
    score: number
    issues: string | null
    threshold: number
    passed: boolean
  }[]
  versionCount: number
}

export function getIteration2Overview(projectId: string): Promise<Iteration2Overview> {
  return request.get(`/projects/${projectId}/iteration2/overview`)
}
export function decideKnowledge(projectId: string, id: string, confirm: boolean) {
  return request.post(`/projects/${projectId}/iteration2/knowledge/${id}/decide`, { confirm })
}
export function evaluateRewrite(projectId: string, oldScore: number, newScore: number) {
  return request.post(`/projects/${projectId}/iteration2/reviews/evaluate-rewrite`, {
    oldScore,
    newScore,
  }) as Promise<{ adopt: boolean; reason: string }>
}
export function brainstormProject(braindump: string) {
  return request.post(`/projects/brainstorm`, { braindump }) as Promise<{
    projectId: string
    title: string
    genre: string
    protagonist: string
    chapterSeeds: string[]
  }>
}
