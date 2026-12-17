import request from './http'

export interface FirstCasePreparationReceipt {
  contractVersion: 1
  requestId: string
  projectId: string
  branchId: string
  outlineId: string
  outcome: 'Created' | 'Existing'
  generationDispatched: false
}

const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
function normalize(value: unknown): string | undefined {
  if (typeof value !== 'string' || !uuid.test(value) || value === '00000000-0000-0000-0000-000000000000') return
  return value.toLowerCase()
}

export async function prepareFirstCaseProject(requestId: string, name: string): Promise<FirstCasePreparationReceipt> {
  const id = normalize(requestId)
  if (!id || !name.trim() || name.trim().length > 500) throw new Error('请填写有效的新项目名称。')
  const receipt = await request.post<FirstCasePreparationReceipt>('/projects/prepare-first-case-v1', { requestId: id, name: name.trim() })
  const scope = [receipt?.projectId, receipt?.branchId, receipt?.outlineId].map(normalize)
  if (receipt?.contractVersion !== 1 || normalize(receipt?.requestId) !== id ||
      (receipt?.outcome !== 'Created' && receipt?.outcome !== 'Existing') || receipt?.generationDispatched !== false ||
      scope.some(value => !value || value === id) || new Set(scope).size !== 3)
    throw new Error('未收到本次空白首案准备的匹配回执。请核实，不要切换到普通创建或生成。')
  return receipt
}
