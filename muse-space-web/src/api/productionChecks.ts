import request from './http'

/** 2026-12-30 生产检查（建议级）：规则预埋 / 解释对白 / 神秘压迫感，复用 repetition 只读接口。 */
export interface RulePreembeddingItem {
  ruleTitle: string
  anchors: string[]
  revealChapter: number
  revealSentence: string
  planted: boolean
  plantedChapter: number | null
  plantedSentence: string | null
  detail: string
}

export interface ExpositoryDialogueItem {
  chapter: number
  dialogueCount: number
  dialogueChars: number
  flaggedCount: number
  flaggedChars: number
  density: number
  needsAttention: boolean
  flags: { snippet: string; length: number; reasons: string[] }[]
}

export interface MysteryPressureItem {
  chapter: number
  passed: number
  total: number
  items: { key: string; label: string; passed: boolean; evidence: string; advice: string }[]
}

export interface ProductionChecksResponse {
  chapterCount: number
  rulePreembedding?: RulePreembeddingItem[]
  expositoryDialogue?: ExpositoryDialogueItem[]
  mysteryPressure?: MysteryPressureItem[]
}

export function getProductionChecks(projectId: string): Promise<ProductionChecksResponse> {
  return request.get(`/projects/${projectId}/repetition`)
}
