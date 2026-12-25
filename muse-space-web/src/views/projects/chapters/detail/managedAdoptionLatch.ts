export type AdoptionPin = {
  expectedTaskId: string; expectedDraftHash: string; expectedChapterVersion: number
}
type StoragePort = Pick<globalThis.Storage, 'getItem' | 'setItem'>
type LockPort = <T>(key: string, body: () => Promise<T>) => Promise<T>

/** A managed adoption may have physically committed even if its acknowledgement was lost. */
export async function submitManagedAdoptionOnce<T>(
  key: string, lock: LockPort, storage: StoragePort, stillCurrent: () => boolean, submit: () => Promise<T>,
): Promise<T> {
  return lock(key, async () => {
    if (!stillCurrent()) throw Error('adoption page or candidate changed')
    if (storage.getItem(key) !== null) throw Error('read original adoption only')
    storage.setItem(key, 'submitted-or-unknown')
    if (storage.getItem(key) !== 'submitted-or-unknown' || !stillCurrent()) throw Error('adoption page or marker changed')
    return submit()
  })
}
