export interface CreateWorldRuleForm {
  title: string
  description: string
  category: string
  priority: number
  isHardConstraint: boolean
  writerVisible: boolean
  ruleKind: string
  boundary: string
  exceptions: string
  isLocked: boolean
  forbiddenPhrases: string
}
