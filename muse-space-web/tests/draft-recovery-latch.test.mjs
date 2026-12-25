import assert from 'node:assert/strict'
import { test } from 'node:test'
import { attemptKey, parseRecoveryMarker, submitRecoveryOnce } from '../src/views/projects/chapters/detail/recoveryAttemptLatch.ts'

const id = n => `10000000-0000-4000-8000-${n.toString().padStart(12, '0')}`
const key = attemptKey(id(1), id(2), id(3))
const marker = { requestId: id(4), failedTaskId: id(5), version: 1088 }
function memory() {
  const values = new Map()
  return { getItem: k => values.get(k) ?? null, setItem: (k, v) => values.set(k, v) }
}
function sharedLocks() {
  let pending = Promise.resolve()
  return (_name, body) => {
    const result = pending.then(body)
    pending = result.catch(() => {})
    return result
  }
}
test('two tabs persist one marker, then perform one POST', async () => {
  const storage = memory(), lock = sharedLocks()
  let count = 0
  const send = async () => {
    assert.equal(parseRecoveryMarker(storage.getItem(key)).requestId, marker.requestId)
    return ++count
  }
  const res = await Promise.all([
    submitRecoveryOnce(key, lock, storage, () => true, marker, send),
    submitRecoveryOnce(key, lock, storage, () => true, { ...marker, requestId: id(9) }, send),
  ])
  assert.equal(count, 1)
  assert.deepEqual(res, [{ existing: false, value: 1 }, { existing: true }])
})
test('unknown ACK preserves original request and prevents any later POST', async () => {
  const storage = memory(), lock = sharedLocks()
  await assert.rejects(submitRecoveryOnce(key, lock, storage, () => true, marker, async () => { throw Error('transport') }))
  const reopened = parseRecoveryMarker(storage.getItem(key))
  assert.equal(reopened.requestId, marker.requestId)
  assert.deepEqual(await submitRecoveryOnce(key, lock, storage, () => true, { ...marker, requestId: id(9) },
    async () => assert.fail('second post')), { existing: true })
})
test('malformed records, stale scope, storage failure and absent residue do not submit', async () => {
  const storage = memory(), lock = sharedLocks()
  const shouldNotSend = async () => assert.fail('POST should not be called')
  await assert.rejects(submitRecoveryOnce(key, lock, storage, () => false, marker, shouldNotSend))
  await assert.rejects(submitRecoveryOnce(key, lock, { getItem: () => null, setItem() {} }, () => true, marker, shouldNotSend))
  await assert.rejects(submitRecoveryOnce(key, lock, { getItem: () => null, setItem() { throw Error('disabled') } }, () => true, marker, shouldNotSend))
  storage.setItem(key, '!bad!')
  assert.throws(() => parseRecoveryMarker(storage.getItem(key)))
  assert.deepEqual(await submitRecoveryOnce(key, lock, storage, () => true, marker, shouldNotSend), { existing: true })
})
test('malformed or unbound ids and non-physical versions are rejected', () => {
  assert.equal(attemptKey('invalid', id(2), id(3)), undefined)
  assert.notEqual(attemptKey(id(1), id(2), id(3)), attemptKey(id(6), id(2), id(3)))
  assert.throws(() => parseRecoveryMarker(JSON.stringify({ ...marker, version: 0 })))
  assert.throws(() => parseRecoveryMarker(JSON.stringify({ ...marker, instruction: 'do not store manuscript' })))
})
