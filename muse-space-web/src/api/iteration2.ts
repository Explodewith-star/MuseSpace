import request from './http'

/** round2（2026-12-30）：知识台账/因果/盲读评审/伏笔预警/脑暴/上下文/段落重写/版本库。 */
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
export interface CausalityWarning {
  eventId: string
  chapter: number
  eventText: string
  reason: string
  level: 'structural' | 'unregistered' | string
}
export interface ChapterEventItem {
  id: string
  chapter: number
  eventText: string
  importance: string
  isIrreversible: boolean
  causeEventId: string | null
  causeText: string | null
  effectText: string | null
}
export interface Iteration2Overview {
  knowledge: KnowledgeItem[]
  evolution: { factKey: string; versions: KnowledgeItem[] }[]
  causalityWarnings: CausalityWarning[]
  events: ChapterEventItem[]
  eventCount: number
  foreshadowWarnings: { threadId: string; title: string; level: string; detail: string }[]
  latestFinalChapter: number
  reviews: {
    id: string
    chapterId: string
    chapter: number
    reviewer: string
    score: number
    issues: string | null
    threshold: number
    passed: boolean
  }[]
  versionCount: number
}
export interface ContextPreview {
  chapter: number
  contextText: string
  triggeredKnowledge: { matchedKeyword: string; entry: KnowledgeItem }[]
  writerVisibleRules: { title: string; isLocked: boolean }[]
  note: string
}
export interface VersionItem {
  id: string
  chapterId: string
  source: string
  label: string
  length: number
  hash: string
  createdAt: string
}
export interface VersionDiff {
  a: VersionItem
  b: VersionItem
  added: number
  removed: number
  lines: { kind: string; oldIndex: number | null; newIndex: number | null; text: string }[]
}

export function getIteration2Overview(projectId: string): Promise<Iteration2Overview> {
  return request.get(`/projects/${projectId}/iteration2/overview`)
}
export function addKnowledge(
  projectId: string,
  data: {
    characterName: string
    factKey: string
    fact: string
    keywords?: string
    validFromChapter: number
    validToChapter?: number | null
    writerVisible: boolean
  },
) {
  return request.post(`/projects/${projectId}/iteration2/knowledge`, data) as Promise<KnowledgeItem>
}
export function decideKnowledge(projectId: string, id: string, confirm: boolean) {
  return request.post(`/projects/${projectId}/iteration2/knowledge/${id}/decide`, { confirm })
}
export function setCausality(
  projectId: string,
  eventId: string,
  data: { causeEventId?: string | null; causeText?: string; effectText?: string },
) {
  return request.post(`/projects/${projectId}/iteration2/events/${eventId}/causality`, data)
}
export function addReview(
  projectId: string,
  data: { chapterId: string; reviewer: string; score: number; issues?: string; threshold?: number },
) {
  return request.post(`/projects/${projectId}/iteration2/reviews`, data) as Promise<{
    id: string
    chapter: number
    score: number
    passed: boolean
  }>
}
export function evaluateRewrite(projectId: string, oldScore: number, newScore: number) {
  return request.post(`/projects/${projectId}/iteration2/reviews/evaluate-rewrite`, {
    oldScore,
    newScore,
  }) as Promise<{ adopt: boolean; reason: string }>
}
export function writebackChapter(projectId: string, chapterId: string) {
  return request.post(
    `/projects/${projectId}/iteration2/chapters/${chapterId}/writeback`,
  ) as Promise<{
    chapter: number
    appeared: string[]
    pendingAdded: number
    candidatesFound: number
    message: string
    note: string
  }>
}
export function getContextPreview(projectId: string, chapterId: string, extraText?: string) {
  return request.get(`/projects/${projectId}/iteration2/chapters/${chapterId}/context-preview`, {
    params: extraText ? { extraText } : undefined,
  }) as Promise<ContextPreview>
}
export function rewriteParagraph(
  projectId: string,
  chapterId: string,
  paragraphIndex: number,
  replacement: string,
) {
  return request.post(
    `/projects/${projectId}/iteration2/chapters/${chapterId}/paragraph-rewrite`,
    { paragraphIndex, replacement },
  ) as Promise<{
    snapshotId: string
    paragraphIndex: number
    oldParagraph: string
    newParagraph: string
    note: string
  }>
}
export function createVersion(
  projectId: string,
  chapterId: string,
  source: 'Draft' | 'Final',
  label: string,
) {
  return request.post(`/projects/${projectId}/iteration2/chapters/${chapterId}/versions`, {
    source,
    label,
  }) as Promise<VersionItem>
}
export function listVersions(projectId: string, chapterId: string) {
  return request.get(
    `/projects/${projectId}/iteration2/chapters/${chapterId}/versions`,
  ) as Promise<VersionItem[]>
}
export function diffVersions(projectId: string, a: string, b: string) {
  return request.get(`/projects/${projectId}/iteration2/versions/diff`, {
    params: { a, b },
  }) as Promise<VersionDiff>
}
export function rollbackVersion(
  projectId: string,
  versionId: string,
  target: 'Draft' | 'Final',
  confirmFinal = false,
) {
  return request.post(`/projects/${projectId}/iteration2/versions/${versionId}/rollback`, {
    target,
    confirmFinal,
  }) as Promise<{ chapter: number; target: string; backupId: string | null; note: string }>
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
