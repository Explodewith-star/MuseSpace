import type { ChapterResponse } from '@/types/models'
import type { ChapterDraftTask } from '@/api/chapters'
import type { AdoptionPin } from './managedAdoptionLatch'

export type RolePlacementPin = AdoptionPin & { expectedSelectionId: string }
export type RolePlacementMaterial = { title: string; goal: string; summary: string }

const guid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
export function validRoleGuid(value: unknown): value is string {
  return typeof value === 'string' && guid.test(value) && value !== '00000000-0000-0000-0000-000000000000'
}

export function nativeRoleEvidenceEnabled(record?: ChapterResponse | null): boolean {
  return !!record && record.firstCaseNativeDraft === true && record.firstCaseNativeRoleEvidence === true
}

/** Native protocol selection is explicit and never inferred from the presence of a v2 identity policy. */
export function nativeIdentityConfirmed(record?: ChapterResponse | null): boolean {
  return !!record && record.firstCaseNativeDraft === true && record.identityPolicyStale === false &&
    record.identityPolicy?.version === (nativeRoleEvidenceEnabled(record) ? 2 : 1) &&
    /^[a-f\d]{64}$/i.test(record.identityPolicySha256 ?? '')
}

export function roleContinuationEnabled(record?: ChapterResponse | null): boolean {
  return !!record && record.roleContinuationEnabled === true &&
    record.identityPolicy?.version === 2 &&
    (record.firstCaseNativeDraft !== true || nativeRoleEvidenceEnabled(record)) &&
    Number.isInteger(record.number) && record.number >= 1 && record.number <= 8
}

function candidatePin(record: ChapterResponse): AdoptionPin | undefined {
  const { lastDraftTaskId: task, draftTextHash: hash, adoptionVersion: version } = record
  return validRoleGuid(task) && typeof hash === 'string' && /^[a-f\d]{64}$/i.test(hash) &&
    Number.isInteger(version) && version != null && version > 0 && version <= 0xffffffff
    ? { expectedTaskId: task, expectedDraftHash: hash, expectedChapterVersion: version }
    : undefined
}

/** The server's explicit capability, candidate and real task receipt must all agree. */
export function roleAdoptionPin(record?: ChapterResponse | null, task?: ChapterDraftTask | null): AdoptionPin | undefined {
  if (!record || record.firstCaseNativeDraft === true || !roleContinuationEnabled(record) || record.identityPolicyStale !== false ||
    record.managedPublication !== true || record.managedPublicationCanAdopt !== true ||
    record.managedPublicationState !== 'ready' || !record.draftText?.trim() || !!record.finalText ||
    !task || task.status !== 'Completed' || task.postProcessingPending !== false || !!task.postProcessingWarning ||
    !!task.traceWarning || task.chapterId !== record.id || task.id !== record.lastDraftTaskId) return undefined
  return candidatePin(record)
}

/** Never substitute a legacy project create: this pin is derived only from the selected predecessor. */
export function rolePlacementPin(record?: ChapterResponse | null): RolePlacementPin | undefined {
  if (!record || !roleContinuationEnabled(record) || record.number >= 8 ||
    record.identityPolicyStale !== false || record.roleContinuationCanPlaceNext !== true ||
    record.managedPublication !== true || record.managedPublicationState !== 'published' ||
    !record.finalText?.trim() || record.finalText !== record.draftText ||
    !validRoleGuid(record.roleSelectionId) || !!record.roleContinuationNextChapterId) return undefined
  const pin = candidatePin(record)
  return pin ? { ...pin, expectedSelectionId: record.roleSelectionId } : undefined
}

export function sameRolePin(a?: AdoptionPin, b?: AdoptionPin): boolean {
  return !!a && !!b && a.expectedTaskId === b.expectedTaskId &&
    a.expectedDraftHash === b.expectedDraftHash && a.expectedChapterVersion === b.expectedChapterVersion &&
    (a as Partial<RolePlacementPin>).expectedSelectionId === (b as Partial<RolePlacementPin>).expectedSelectionId
}

export function rolePlacementMaterial(input: RolePlacementMaterial): RolePlacementMaterial | undefined {
  const { title, goal, summary } = input
  if ([title, goal, summary].some(v => typeof v !== 'string' || !v.trim() || v.includes('\u0000')) ||
    title.length > 500 || goal.length > 8000 || summary.length > 16000) return undefined
  return { title, goal, summary }
}
