import type { ChapterIdentityPolicy, ChapterIdentityRoleAction, ChapterResponse, UpdateChapterRequest } from '@/types/models'

export interface IdentityScope {
  ownerId: string
  projectId: string
  chapterId: string
  chapterVersion: number
  epoch: number
}

export interface IdentityForm {
  version: 1 | 2
  characters: { id?: string; name: string; aliases: string; forbiddenNames: string; required: boolean }[]
  roleActions: ChapterIdentityRoleAction[]
  requiredActions: string
  deferredOrOptionalActions: string
}

export function newIdentityForm(policy?: ChapterIdentityPolicy | null): IdentityForm {
  return {
    version: policy?.version === 2 ? 2 : 1,
    characters: policy?.characters.map(c => ({
      ...(policy.version === 2 ? { id: c.id } : {}),
      name: c.name, aliases: c.aliases.join('\n'),
      forbiddenNames: c.forbiddenNames.join('\n'), required: c.required,
    })) ?? [],
    roleActions: policy?.version === 2 ? policy.roleActions.map(action => ({ ...action })) : [],
    requiredActions: policy?.requiredActions.join('\n') ?? '',
    deferredOrOptionalActions: policy?.deferredOrOptionalActions.join('\n') ?? '',
  }
}

const lines = (value: string) => value.split(/\r?\n/).filter(line => line.trim().length > 0)

type IdPrefix = 'r' | 'a'
export function mintIdentityId(prefix: IdPrefix): string {
  const bytes = globalThis.crypto.getRandomValues(new Uint8Array(16))
  return `${prefix}_${Array.from(bytes, n => n.toString(16).padStart(2, '0')).join('')}`
}

/** Only an explicit author opt-in assigns IDs; v1 remains unchanged on read/save. */
export function enableRoleIdentityPrototype(form: IdentityForm, mint = mintIdentityId): void {
  if (form.version === 2) return
  form.version = 2
  for (const character of form.characters) character.id = mint('r')
}

export function roleIdentityPrototypeEligible(record: ChapterResponse): boolean {
  if (record.rolePrototypeConfigurable !== true || !identityEditable(record)) return false
  // Native setup is independently scoped by the server; ordinary role mode cannot authorize this lane.
  if (record.firstCaseNativeDraft === true) {
    return record.firstCaseNativeRoleEvidence === true && (record.number === 1 ||
      (record.identityPolicy?.version === 2 && Number.isInteger(record.number) &&
        record.number >= 2 && record.number <= 8))
  }
  return record.number === 1 ||
    (record.roleContinuationEnabled === true && record.identityPolicy?.version === 2 &&
      Number.isInteger(record.number) && record.number >= 2 && record.number <= 8)
}

function validLiteral(value: string, length: number, allowReplacement = false): boolean {
  return value.length > 0 && value.length <= length && value.trim() === value &&
    !/[\u0000-\u001f\u007f-\u009f]/.test(value) && (allowReplacement || !value.includes('\ufffd'))
}

function validRoleName(value: string): boolean {
  return validLiteral(value, 80) && !/(?:r|a)_[0-9A-Fa-f]{32}/.test(value) &&
    !/\{\{role|<role/i.test(value) && !value.includes('role_id')
}

export function roleIdentityFormError(form: IdentityForm): string | undefined {
  if (form.version !== 2) return undefined
  if (form.characters.length === 0) return '角色 ID 原型至少需要一名作者确认角色。'
  if (form.characters.length > 64 || form.roleActions.length > 32 || lines(form.requiredActions).length > 32 || lines(form.deferredOrOptionalActions).length > 32) {
    return '本章最多确认 64 个角色；通用必需、通用可选、角色绑定动作各最多 32 项。'
  }
  const roles = new Map<string, boolean>()
  const names = new Map<string, string>()
  const forbidden = new Set<string>()
  for (const character of form.characters) {
    const id = character.id
    if (!id || !/^r_[0-9a-f]{32}$/.test(id) || roles.has(id)) return '角色 ID 缺失、格式错误或重复，请重新编辑。'
    if (lines(character.aliases).length > 12 || lines(character.forbiddenNames).length > 12) return '每个角色最多确认 12 个允许别名及 12 个禁用姓名。'
    roles.set(id, character.required)
    for (const name of [character.name, ...lines(character.aliases)]) {
      if (!validRoleName(name) || names.has(name)) return '原字姓名和允许别名必须准确、唯一，不能含多余空格、控制字符或协议标记。'
      for (const [existing, actor] of names) {
        if (actor !== id && (existing.includes(name) || name.includes(existing))) return '不同角色的原字姓名或允许别名不得互相包含，以免渲染时产生身份歧义。'
      }
      names.set(name, id)
    }
    for (const name of lines(character.forbiddenNames)) {
      if (!validRoleName(name) || forbidden.has(name)) return '禁用姓名必须准确、唯一，不能含多余空格、控制字符或协议标记。'
      forbidden.add(name)
    }
  }
  for (const name of names.keys()) {
    for (const wrong of forbidden) {
      if (name.includes(wrong) || wrong.includes(name)) return '确认的姓名或别名与禁用姓名冲突。'
    }
  }
  const actionIds = new Set<string>()
  const descriptions = new Set<string>()
  for (const action of [...lines(form.requiredActions), ...lines(form.deferredOrOptionalActions)]) {
    if (!validLiteral(action, 500, true) || descriptions.has(action)) return '动作描述必须准确、独立，不可跨类别或重复填写。'
    descriptions.add(action)
  }
  for (const action of form.roleActions) {
    if (!/^a_[0-9a-f]{32}$/.test(action.id) || actionIds.has(action.id)) return '角色动作 ID 缺失或重复。'
    if (!roles.has(action.actorId)) return '角色动作引用了尚未配置或已移除的角色，请明确选择实际执行者。'
    if (action.required && !roles.get(action.actorId)) return '必需动作的执行者必须是本章必出角色。'
    if (!validLiteral(action.description, 500, true) || descriptions.has(action.description)) return '角色动作描述必须准确、独立，不可重复或跨类别。'
    actionIds.add(action.id)
    descriptions.add(action.description)
  }
  return undefined
}

export function identityPolicyFromForm(form: IdentityForm): ChapterIdentityPolicy | undefined {
  if (form.characters.some(c => !c.name.trim() || /[\r\n]/.test(c.name))) return undefined
  const characters = form.characters.map(c => ({
    name: c.name, aliases: lines(c.aliases), forbiddenNames: lines(c.forbiddenNames), required: c.required,
  }))
  const actions = {
    requiredActions: lines(form.requiredActions),
    deferredOrOptionalActions: lines(form.deferredOrOptionalActions),
  }
  if (form.version === 2) {
    if (roleIdentityFormError(form)) return undefined
    return { version: 2, characters: characters.map((c, i) => ({ ...c, id: form.characters[i]!.id! })),
      ...actions, roleActions: form.roleActions.map(action => ({ ...action })) }
  }
  return { version: 1, characters, ...actions }
}

export function sameIdentityScope(a?: IdentityScope, b?: IdentityScope): boolean {
  return !!a && !!b && a.ownerId === b.ownerId && a.projectId === b.projectId &&
    a.chapterId === b.chapterId && a.chapterVersion === b.chapterVersion && a.epoch === b.epoch
}

export function identityEditable(record: ChapterResponse): boolean {
  return record.status === 0 && !record.draftText?.trim() && !record.finalText?.trim() &&
    !record.lastDraftTaskId && !record.privateRecoveryParentTaskId
}

export function identityUpdate(expected: IdentityScope, current: IdentityScope | undefined,
  policy: ChapterIdentityPolicy): UpdateChapterRequest | undefined {
  if (!sameIdentityScope(expected, current)) return undefined
  return { identityPolicy: policy, identityPolicyExpectedChapterVersion: expected.chapterVersion }
}

function sameTextList(a: string[], b: string[]): boolean {
  return a.length === b.length && a.every((value, i) => value === b[i])
}

export function sameIdentityPolicy(a: ChapterIdentityPolicy | null | undefined, b: ChapterIdentityPolicy): boolean {
  if (!a || a.version !== b.version || a.characters.length !== b.characters.length ||
    !a.characters.every((value, i) => {
      const expected = b.characters[i]
      return !!expected && value.name === expected.name && value.required === expected.required &&
        value.id === expected.id &&
        sameTextList(value.aliases, expected.aliases) && sameTextList(value.forbiddenNames, expected.forbiddenNames)
    }) || !sameTextList(a.requiredActions, b.requiredActions) ||
    !sameTextList(a.deferredOrOptionalActions, b.deferredOrOptionalActions)) return false
  if (a.version === 2 && b.version === 2) {
    return Array.isArray(a.roleActions) && a.roleActions.length === b.roleActions.length &&
      a.roleActions.every((action, i) => {
        const expected = b.roleActions[i]
        return !!expected && action.id === expected.id && action.actorId === expected.actorId &&
          action.description === expected.description && action.required === expected.required
      })
  }
  return a.roleActions === undefined && b.roleActions === undefined
}

export function isIdentityReceipt(record: ChapterResponse, scope: IdentityScope, policy?: ChapterIdentityPolicy): boolean {
  return record.id === scope.chapterId && record.storyProjectId === scope.projectId &&
    (record.identityPolicy?.version === 1 || record.identityPolicy?.version === 2) &&
    (record.identityPolicy?.version !== 2 || (record.rolePrototypeConfigurable === true &&
      (record.firstCaseNativeDraft !== true || record.firstCaseNativeRoleEvidence === true))) &&
    record.identityPolicyStale === false && (!policy || sameIdentityPolicy(record.identityPolicy, policy)) &&
    typeof record.adoptionVersion === 'number' &&
    Number.isInteger(record.adoptionVersion) && record.adoptionVersion >= 0 && record.adoptionVersion <= 0xffffffff &&
    record.adoptionVersion !== scope.chapterVersion && /^[a-f\d]{64}$/i.test(record.identityPolicySha256 ?? '')
}
