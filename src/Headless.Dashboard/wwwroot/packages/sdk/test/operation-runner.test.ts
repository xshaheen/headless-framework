import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '../src/testing/timers.ts'
import type { CommandsApi, OperationChunk, OperationChunkCall, OperationScope } from '../src/commands/api.ts'
import { startOperation } from '../src/commands/operation-runner.ts'
import { DashboardApiError } from '../src/data/api.ts'

const scope: OperationScope = {
  operationId: 'op1',
  count: 5,
  confirmation: 'typed',
  sample: [],
  token: 'signed',
  expiresAt: '2026-11-05T11:00:00Z',
  chunkSize: 2,
}

function commandsAnswering(chunk: (call: OperationChunkCall) => Promise<OperationChunk>) {
  const calls: OperationChunkCall[] = []
  const commands: CommandsApi = {
    module: 'diag',
    list: vi.fn(),
    allowed: vi.fn(),
    run: vi.fn(),
    confirm: vi.fn(),
    chunk: (_id, call) => {
      calls.push(call)

      return chunk(call)
    },
  }

  return { commands, calls }
}

describe('operation runner', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(async () => {
    await restoreRealTimers()
  })

  it('sends chunks until no cursor is left and reports done, skipped, and failed counts', async () => {
    const answers: OperationChunk[] = [
      { operationId: 'op1', rows: [{ id: 'a', outcome: 'done' }, { id: 'b', outcome: 'done' }], nextCursor: 'b', done: false },
      { operationId: 'op1', rows: [{ id: 'c', outcome: 'skipped', reason: 'no longer failed' }, { id: 'd', outcome: 'done' }], nextCursor: 'd', done: false },
      { operationId: 'op1', rows: [{ id: 'e', outcome: 'failed', reason: 'store timeout' }], done: true },
    ]
    const { commands, calls } = commandsAnswering(async () => answers.shift()!)

    const run = startOperation({ commands, commandId: 'requeue', scope, chunkDelayMs: 100, unloadTarget: window })
    await vi.runAllTimersAsync()
    const state = await run.finished

    expect(calls.map((call) => call.cursor)).toEqual([undefined, 'b', 'd'])
    expect(calls.every((call) => call.token === 'signed' && call.confirmed && call.typedCount === 5)).toBe(true)
    expect(state).toMatchObject({ status: 'completed', total: 5, done: 3, skipped: 1, failed: 1 })
    expect(state.problems).toEqual([
      { id: 'c', outcome: 'skipped', reason: 'no longer failed' },
      { id: 'e', outcome: 'failed', reason: 'store timeout' },
    ])
  })

  it('sends nothing further after Stop between chunks', async () => {
    let release: (chunk: OperationChunk) => void = () => undefined
    const { commands, calls } = commandsAnswering(
      () => new Promise<OperationChunk>((resolve) => (release = resolve)),
    )

    const run = startOperation({ commands, commandId: 'requeue', scope, chunkDelayMs: 100, unloadTarget: window })
    run.stop()
    release({ operationId: 'op1', rows: [{ id: 'a', outcome: 'done' }], nextCursor: 'a', done: false })
    await vi.runAllTimersAsync()
    const state = await run.finished

    expect(calls).toHaveLength(1)
    expect(state).toMatchObject({ status: 'stopped', done: 1 })
  })

  it('ends as Failed with the reason when a chunk answers 403', async () => {
    const { commands } = commandsAnswering(async () => {
      throw new DashboardApiError(403, 'Needs the jobs.requeue capability')
    })

    const run = startOperation({ commands, commandId: 'requeue', scope, unloadTarget: window })
    const state = await run.finished

    expect(state).toMatchObject({ status: 'failed', error: 'Needs the jobs.requeue capability', done: 0 })
  })

  it('warns before the tab closes while it runs, and not after', async () => {
    let release: (chunk: OperationChunk) => void = () => undefined
    const { commands } = commandsAnswering(() => new Promise<OperationChunk>((resolve) => (release = resolve)))
    const run = startOperation({ commands, commandId: 'requeue', scope, unloadTarget: window })

    const during = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(during)
    expect(during.defaultPrevented).toBe(true)

    release({ operationId: 'op1', rows: [], done: true })
    await run.finished

    const after = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(after)
    expect(after.defaultPrevented).toBe(false)
  })

  it('disarms the beforeunload warning when Stop is called with disarmUnload, and keeps it until settlement on plain Stop', async () => {
    let release: (chunk: OperationChunk) => void = () => undefined
    const { commands } = commandsAnswering(() => new Promise<OperationChunk>((resolve) => (release = resolve)))
    const run = startOperation({ commands, commandId: 'requeue', scope, unloadTarget: window })

    run.stop()
    const afterPlainStop = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(afterPlainStop)
    expect(afterPlainStop.defaultPrevented).toBe(true)

    run.stop({ disarmUnload: true })
    const afterDisarm = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(afterDisarm)
    expect(afterDisarm.defaultPrevented).toBe(false)

    release({ operationId: 'op1', rows: [], done: true })
    await run.finished
  })

  it('reports a lost reply or 504 timeout as unknown outcome and resumes with the same token and cursor', async () => {
    let attempt = 0
    const { commands, calls } = commandsAnswering(async () => {
      attempt += 1

      if (attempt === 1) {
        return { operationId: 'op1', rows: [{ id: 'a', outcome: 'done' }], nextCursor: 'a', done: false }
      }

      if (attempt === 2) {
        throw new DashboardApiError(504, 'The dashboard answered 504. Try again.')
      }

      return { operationId: 'op1', rows: [{ id: 'b', outcome: 'done' }], done: true }
    })

    const run = startOperation({ commands, commandId: 'requeue', scope, chunkDelayMs: 50, unloadTarget: window })
    await vi.runAllTimersAsync()
    const paused = await run.finished

    expect(paused.status).toBe('unknown')
    if (paused.status === 'unknown') {
      expect(paused.error).toMatch(/may have changed/i)
    }

    run.resume?.()
    await vi.runAllTimersAsync()
    const done = await run.finished

    expect(done).toMatchObject({ status: 'completed', done: 2 })
    expect(calls.map((call) => [call.token, call.cursor])).toEqual([
      ['signed', undefined],
      ['signed', 'a'],
      ['signed', 'a'],
    ])
  })
})
