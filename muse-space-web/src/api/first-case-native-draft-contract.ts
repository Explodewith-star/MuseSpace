// The explicit first-case Native lane is separate from ordinary generation and the raw-only trial.
export const nativeStates = ['notReady', 'ready', 'pending', 'running', 'candidateReady', 'held', 'published', 'draftSaved'] as const
export type NativeState = typeof nativeStates[number]
export type NativePage = {
  pageKey: string; epoch: number; ownerId: string; projectId: string; branchId: string;
  outlineId: string; chapterId: string; chapterNumber: number; currentChapterVersion: number
}
export type NativePin = {
  runId: string; requestId: string; taskId: string; approvedChapterVersion: number; approvalSha256: string
}
export type NativeDraft = {
  state: NativeState; currentChapterVersion: number; pin?: NativePin
  receiptState?: string; costState?: string; syntheticRetryAvailable?: boolean
}
type StoragePort = Pick<globalThis.Storage, 'getItem' | 'setItem'>
type LockPort = <T>(name: string, body: () => Promise<T>) => Promise<T>
const pinKeys = ['runId', 'requestId', 'taskId', 'approvedChapterVersion', 'approvalSha256'] as const
const frameKeys = ['contractVersion', 'state', 'ownerId', 'projectId', 'branchId', 'outlineId', 'chapterId', 'chapterNumber', 'currentChapterVersion', ...pinKeys]
const receipts = ['missing', 'unconfirmed', 'received', 'saved', 'expired', 'rejected']
const costs = ['notStarted', 'usageRecorded', 'unknown']
export const validNativeUuid = (v: unknown): v is string => typeof v === 'string' &&
  /^(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(v)
export const validNativeVersion = (v: unknown): v is number => typeof v === 'number' &&
  Number.isInteger(v) && v >= 1 && v <= 0xffffffff
const validSha = (v: unknown): v is string => typeof v === 'string' && /^[0-9a-f]{64}$/.test(v)
function strictRecord(v: unknown, keys: readonly string[]): Record<string, unknown> | undefined {
  if (!v || typeof v !== 'object' || Array.isArray(v)) return
  const r = v as Record<string, unknown>
  return Object.keys(r).length === keys.length && keys.every(k => Object.prototype.hasOwnProperty.call(r, k)) ? r : undefined
}
function statusFrame(value: unknown) {
  const hint = !!value && typeof value === 'object' && 'syntheticRetryAvailable' in value
  if (hint && value.syntheticRetryAvailable !== true) return
  const keys = hint ? [...frameKeys, 'syntheticRetryAvailable'] : frameKeys
  const frame = strictRecord(value, [...keys, 'receiptState', 'costState'])
  if (frame && typeof frame.receiptState === 'string' && receipts.includes(frame.receiptState) &&
      typeof frame.costState === 'string' && costs.includes(frame.costState)) return frame
  return strictRecord(value, keys)
}
export function validNativePage(page: NativePage): boolean {
  return Boolean(page.pageKey) && Number.isSafeInteger(page.epoch) &&
    [page.ownerId, page.projectId, page.branchId, page.outlineId, page.chapterId].every(validNativeUuid) &&
    Number.isInteger(page.chapterNumber) && page.chapterNumber >= 1 && page.chapterNumber <= 8 && validNativeVersion(page.currentChapterVersion)
}
export function sameNativePage(a: NativePage, b: NativePage) {
  return a.pageKey === b.pageKey && a.epoch === b.epoch && a.ownerId === b.ownerId &&
    a.projectId === b.projectId && a.branchId === b.branchId && a.outlineId === b.outlineId &&
    a.chapterId === b.chapterId && a.chapterNumber === b.chapterNumber && a.currentChapterVersion === b.currentChapterVersion
}
export function parseNativePin(v: unknown): NativePin | undefined {
  const r = strictRecord(v, pinKeys)
  if (!r || !validNativeUuid(r.runId) || !validNativeUuid(r.requestId) || !validNativeUuid(r.taskId) ||
    !validNativeVersion(r.approvedChapterVersion) || !validSha(r.approvalSha256)) return
  return { runId: r.runId, requestId: r.requestId, taskId: r.taskId,
    approvedChapterVersion: r.approvedChapterVersion, approvalSha256: r.approvalSha256 }
}
export function sameNativePin(a: NativePin, b: NativePin) {
  return pinKeys.every(key => a[key] === b[key])
}
export function matchNativeDraft(value: unknown, page: NativePage, frozen?: NativePin): NativeDraft | undefined {
  const r = statusFrame(value)
  if (!validNativePage(page) || !r || r.contractVersion !== 1 ||
    !nativeStates.includes(r.state as NativeState) || r.ownerId !== page.ownerId || r.projectId !== page.projectId ||
    r.branchId !== page.branchId || r.outlineId !== page.outlineId || r.chapterId !== page.chapterId ||
    r.chapterNumber !== page.chapterNumber || !validNativeVersion(r.currentChapterVersion)) return
  const state = r.state as NativeState
  if ((state === 'ready' || state === 'candidateReady') && r.currentChapterVersion !== page.currentChapterVersion) return
  if ((state === 'notReady' || state === 'held' && r.syntheticRetryAvailable === true) &&
      !frozen && pinKeys.every(k => r[k] === null))
    return { state, currentChapterVersion: r.currentChapterVersion,
      ...(r.syntheticRetryAvailable === true ? { syntheticRetryAvailable: true } : {}) }
  const pin = parseNativePin(Object.fromEntries(pinKeys.map(k => [k, r[k]])))
  if (!pin || (frozen && !sameNativePin(pin, frozen)) ||
      (state === 'ready' && r.currentChapterVersion !== pin.approvedChapterVersion)) return
  return { state, currentChapterVersion: r.currentChapterVersion, pin,
    receiptState: r.receiptState as string | undefined, costState: r.costState as string | undefined,
    ...(r.syntheticRetryAvailable === true ? { syntheticRetryAvailable: true } : {}) }
}
// Used only to display a refresh-required state, never to authorize a write.
export function nativeReadbackNeedsRefresh(value: unknown, page: NativePage, frozen?: NativePin): boolean {
  const r = statusFrame(value)
  if (!r || !validNativeVersion(r.currentChapterVersion) || r.currentChapterVersion === page.currentChapterVersion ||
      (r.state !== 'ready' && r.state !== 'candidateReady')) return false
  return Boolean(matchNativeDraft(value, { ...page, currentChapterVersion: r.currentChapterVersion }, frozen))
}
export function nativeMarkerKey(page: NativePage): string {
  return `musespace.first-case.native.v1.${page.ownerId}.${page.projectId}.${page.branchId}.${page.outlineId}.${page.chapterId}`
}
export function readNativeMarker(storage: StoragePort, key: string): { blocked: boolean; pin?: NativePin } {
  try {
    const bytes = storage.getItem(key)
    if (bytes === null) return { blocked: false }
    return { blocked: true, pin: parseNativePin(JSON.parse(bytes)) }
  } catch { return { blocked: true } }
}
export async function submitNativeOnce<T>(page: NativePage, pin: NativePin, lock: LockPort, storage: StoragePort,
  canSend: () => boolean, post: (body: NativePin) => Promise<T>, key = nativeMarkerKey(page)): Promise<T | undefined> {
  if (!validNativePage(page) || !parseNativePin(pin) || page.currentChapterVersion !== pin.approvedChapterVersion) throw Error('invalid native scope')
  return lock(key, async () => {
    // Any previous marker, even malformed, blocks a second submission. It is never erased by this UI.
    if (storage.getItem(key) !== null) return
    if (!canSend()) throw Error('native page changed')
    const bytes = JSON.stringify(pin)
    storage.setItem(key, bytes)
    if (storage.getItem(key) !== bytes || !canSend()) throw Error('native marker or page changed')
    return post(pin)
  })
}
export function nativeCanStart(value: NativeDraft | undefined, blocked: boolean): boolean {
  return !blocked && value?.state === 'ready' && !!value.pin && value.currentChapterVersion === value.pin.approvedChapterVersion
}
