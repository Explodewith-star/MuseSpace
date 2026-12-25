const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
export function validRecoveryId(v: unknown): v is string {
  return typeof v === 'string' && uuid.test(v) && v !== '00000000-0000-0000-0000-000000000000'
}

export interface AttemptMarker {
  requestId: string
  failedTaskId: string
  version: number
}

type Storage = Pick<globalThis.Storage, 'getItem' | 'setItem'>
type AttemptLock = <T>(key: string, body: () => Promise<T>) => Promise<T>

export function attemptKey(owner: string, project: string, chapter: string) {
  if (![owner, project, chapter].every(validRecoveryId)) return undefined
  return `musespace.private.recovery.v1.${owner}.${project}.${chapter}`.toLowerCase()
}

export function parseRecoveryMarker(value: string): AttemptMarker {
  const m = JSON.parse(value)
  if (!m || Object.keys(m).sort().join(',') !== 'failedTaskId,requestId,version' ||
      !validRecoveryId(m.requestId) || !validRecoveryId(m.failedTaskId) ||
      !Number.isInteger(m.version) || m.version < 1 || m.version > 0xffffffff)
    throw new Error('invalid recovery marker')
  return m
}

export async function submitRecoveryOnce<T>(
  key: string, lock: AttemptLock, storage: Storage, canSend: () => boolean, marker: AttemptMarker,
  post: () => Promise<T>,
): Promise<{ existing: true } | { existing: false; value: T }> {
  return lock(key, async () => {
    // Every non-null value, even a malformed marker, prohibits a new submission.
    if (storage.getItem(key) !== null) return { existing: true }
    if (!canSend()) throw new Error('recovery scope changed')
    const bytes = JSON.stringify(marker)
    parseRecoveryMarker(bytes)
    storage.setItem(key, bytes)
    if (storage.getItem(key) !== bytes) throw new Error('recovery marker not durable')
    return { existing: false, value: await post() }
  })
}
