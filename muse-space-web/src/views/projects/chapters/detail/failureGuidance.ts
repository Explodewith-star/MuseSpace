/** P1-4 AI 生成异常态：失败码 → 中文原因 + 自救路径。顶栏模型显示不动，只在任务区说清。 */
export interface FailureGuidance {
  cause: string
  remedy: string
}

const GUIDANCE: Record<string, FailureGuidance> = {
  DRAFT_RECEIPT_UNCONFIRMED: {
    cause: '模型结果或费用仍待核（常见于未配置模型 key、模型服务未响应或回执丢失）',
    remedy: '先点「核对原任务」；确认不再等待后点「放弃此任务并解锁」，再检查模型配置后重新生成。不要直接重复提交，以免重复计费。',
  },
  PROTECTED_MODEL_RECEIPT_UNCONFIRMED: {
    cause: '模型回执待核',
    remedy: '只核查原任务，不要重新提交或改用普通生成。',
  },
  DRAFT_RECEIPT_EXPIRED: {
    cause: '结果已超过接收时限',
    remedy: '解锁本章后重新生成；若反复出现，检查模型服务响应速度。',
  },
  MODEL_TIMEOUT: {
    cause: '模型响应超时',
    remedy: '核对原任务确认未计费后重试；可缩短章计划要点或换响应更快的模型。',
  },
  MODEL_BALANCE: {
    cause: '模型账户余额/额度不足',
    remedy: '到模型服务商处充值或更换可用模型配置后再生成。',
  },
  MODEL_EMPTY: {
    cause: '模型返回了空内容',
    remedy: '直接重新生成；若反复为空，检查章计划是否过空或模型配置是否正确。',
  },
  MODEL_FORMAT: {
    cause: '模型返回格式无法解析',
    remedy: '重新生成一次；反复出现时换模型或简化必中要点。',
  },
  MODEL_ERROR: {
    cause: '模型服务调用失败（可能未配置模型 key 或服务不可达）',
    remedy: '检查模型配置（key/地址）与服务状态，确认可用后解锁重试。',
  },
  VALIDATION_REJECTED: {
    cause: '草稿未通过评审校验',
    remedy: '看下方评审记录，调整章计划/资料锁定后重新生成，或手动编辑草稿。',
  },
  VALIDATION_UNAVAILABLE: {
    cause: '评审服务暂不可用',
    remedy: '稍后重试；草稿本身未丢失，可先手动查看。',
  },
  IDENTITY_POLICY_HOLD: {
    cause: '身份清单与正文冲突被拦截',
    remedy: '复核本章身份清单与人物身份表，修正后重新确认再生成。',
  },
  QUEUE_TIMEOUT: {
    cause: '任务排队超时，未向模型发出请求',
    remedy: '可直接重新提交，不会重复计费。',
  },
  ENQUEUE_INTERRUPTED: {
    cause: '任务入队被中断，未向模型发出请求',
    remedy: '可直接重新提交。',
  },
  INTERRUPTED: {
    cause: '生成过程被中断',
    remedy: '核对原任务后解锁重试。',
  },
  CHAPTER_CHANGED: {
    cause: '生成期间章节已被修改',
    remedy: '刷新页面确认最新内容后再生成。',
  },
  SAVE_FAILED: {
    cause: '草稿保存失败',
    remedy: '核对原任务记录；确认后解锁重试，手动编辑不受影响。',
  },
  PIPELINE_ERROR: {
    cause: '生成管线内部错误',
    remedy: '解锁后重试；反复出现请保留任务编号排查。',
  },
}

export function failureGuidance(failureCode?: string | null): FailureGuidance | null {
  if (!failureCode) return null
  return (
    GUIDANCE[failureCode] ?? {
      cause: `生成未完成（${failureCode}）`,
      remedy: '先核对原任务；确认不再等待后放弃此任务解锁本章，再重新生成。',
    }
  )
}
