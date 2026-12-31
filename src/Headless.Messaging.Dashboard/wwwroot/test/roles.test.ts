import { act, renderHook } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import {
  canScope,
  circuitTones,
  nodeMark,
  operationScope,
  parseFailureGroup,
  failureGroupPath,
  readFilter,
  rowMark,
  usePending,
} from '../src/messages.ts'
import messaging from '../src/module.ts'
import { consumerRowId, findOpenConsumer, lastMinuteRate } from '../src/parts.tsx'
import { spanSeconds } from '../src/messages.ts'
import { parseUnknownLane } from '../src/views/unknown-lanes.tsx'

describe('messaging pending labels', () => {
  it('reads pending until the row’s version moves past the mark, and not again once a refetch drops the version', () => {
    const { result } = renderHook(() => usePending())

    act(() =>
      result.current.mark(
        ['patched', 'listed'],
        new Map([
          ['patched', '7'],
          ['listed', ''],
        ]),
        'Re-executing…',
      ),
    )

    // A row a live change patched carries the change's version; one only read from the list carries none.
    expect(result.current.labelOf({ id: 'patched', version: '7' })).toBe('Re-executing…')
    expect(result.current.labelOf({ id: 'patched', version: '8' })).toBeUndefined()
    expect(result.current.labelOf({ id: 'patched' })).toBeUndefined()
    expect(result.current.labelOf({ id: 'listed' })).toBe('Re-executing…')
    expect(result.current.labelOf({ id: 'listed', version: '1' })).toBeUndefined()
  })

  it('keeps a row settled for good after a newer version arrives, even when a later refetch drops its version', () => {
    const { result } = renderHook(() => usePending())

    act(() => result.current.mark(['listed'], new Map([['listed', '']]), 'Holding…'))
    expect(result.current.labelOf({ id: 'listed' })).toBe('Holding…')

    act(() => result.current.settle([{ id: 'listed', version: '1' }]))
    expect(result.current.labelOf({ id: 'listed', version: '1' })).toBeUndefined()
    expect(result.current.labelOf({ id: 'listed' })).toBeUndefined()
  })

  it('settles a version-less mark only on a list fetch started after the mark, never on an older answer', () => {
    const { result } = renderHook(() => usePending())

    const olderFetch = result.current.beginFetch()
    act(() =>
      result.current.mark(
        ['listed', 'patched'],
        new Map([
          ['listed', ''],
          ['patched', '7'],
        ]),
        'Holding…',
      ),
    )

    // An older list fetch and an older stream version must both leave the pending label intact.
    act(() => result.current.finishFetch(olderFetch, [{ id: 'listed' }]))
    act(() => result.current.settle([{ id: 'patched', version: '6' }]))
    expect(result.current.labelOf({ id: 'listed' })).toBe('Holding…')
    expect(result.current.labelOf({ id: 'patched', version: '7' })).toBe('Holding…')

    // A list fetch started after the command finished settles the version-less row without a stream.
    const newerFetch = result.current.beginFetch()
    act(() => result.current.finishFetch(newerFetch, [{ id: 'listed' }]))
    expect(result.current.labelOf({ id: 'listed' })).toBeUndefined()
  })

  it('settles an entry marked with a version when a later fetch returns the row without a version', () => {
    const { result } = renderHook(() => usePending())

    act(() => result.current.mark(['patched'], new Map([['patched', '7']]), 'Holding…'))
    expect(result.current.labelOf({ id: 'patched', version: '7' })).toBe('Holding…')

    const laterFetch = result.current.beginFetch()
    act(() => result.current.finishFetch(laterFetch, [{ id: 'patched' }]))

    expect(result.current.labelOf({ id: 'patched', version: '7' })).toBeUndefined()
  })
})

describe('messaging roles', () => {
  it('marks a row by its state: held over status, a failure with a retry pending as retrying', () => {
    expect(rowMark({ status: 'Failed', terminal: true })).toEqual({ tone: 'fail', label: 'Failed' })
    expect(rowMark({ status: 'Failed', terminal: false })).toEqual({ tone: 'proc', label: 'Retrying' })
    expect(rowMark({ status: 'Failed', terminal: true, isHeld: true })).toEqual({ tone: 'off', label: 'Held' })
    expect(rowMark({ status: 'Succeeded', terminal: false })).toEqual({ tone: 'ok', label: 'Succeeded' })
    expect(rowMark({ status: 'Scheduled', terminal: false })).toEqual({ tone: 'sched', label: 'Scheduled' })
    expect(rowMark({ status: 'Queued', terminal: false })).toEqual({ tone: 'enq', label: 'Queued' })
    expect(rowMark({ terminal: false })).toEqual({ tone: 'off', label: 'Unknown' })
    expect(rowMark({ status: 'Failed', terminal: true }, 'Re-executing…')).toEqual({
      tone: 'fail',
      label: 'Re-executing…',
    })
  })

  it('names a node’s state as the last forwarded call found it', () => {
    expect(nodeMark({ isLocal: true })).toEqual({ tone: 'ok', label: 'This node' })
    expect(nodeMark({ isLocal: false })).toEqual({ tone: 'sched', label: 'Not called yet' })
    expect(nodeMark({ isLocal: false, state: 'not-answering' })).toEqual({ tone: 'fail', label: 'Not answering' })
    expect(nodeMark({ isLocal: false, state: 'key-rejected' }).label).toBe('Key rejected')
    expect(nodeMark({ isLocal: false, state: 'policy-denied' }).label).toBe('Policy denied')
    expect(nodeMark({ isLocal: false, state: 'view-only' })).toEqual({ tone: 'proc', label: 'View only' })
    expect(nodeMark({ isLocal: false, state: 'insecure-peer' }).label).toBe('Insecure peer')
    expect(nodeMark({ isLocal: false, state: 'wrong-node' })).toEqual({ tone: 'fail', label: 'Wrong node name' })
  })

  it('tones each circuit state', () => {
    expect(circuitTones).toEqual({ Closed: 'ok', Open: 'fail', HalfOpen: 'proc' })
  })

  it('reads a .NET time span in seconds, and nothing else as one', () => {
    expect(spanSeconds('00:00:45')).toBe(45)
    expect(spanSeconds('01:02:03.5')).toBe(3_723.5)
    expect(spanSeconds('2.00:00:00')).toBe(172_800)
    expect(spanSeconds('soon')).toBeUndefined()
  })

  it('reads an unknown-lane report’s node, store, and kind, the node holding a colon', () => {
    expect(parseUnknownLane('unknown-lane:primary:received')).toEqual({ node: '', store: 'primary', kind: 'received' })
    expect(parseUnknownLane('host:8080:unknown-lane:orders:published')).toEqual({
      node: 'host:8080',
      store: 'orders',
      kind: 'published',
    })
    expect(parseUnknownLane('failed:received:v1:x:primary')).toBeUndefined()
  })

  it('reads a failure group, its fingerprint and consumer holding colons, and opens its failed rows on its node', () => {
    const group = parseFailureGroup('node-b:failed:received:v1:9f2c41:orders:billing-handler:primary')

    expect(group).toEqual({
      node: 'node-b',
      kind: 'received',
      fingerprint: 'v1:9f2c41',
      consumer: 'orders:billing-handler',
      store: 'primary',
    })
    expect(failureGroupPath(group!)).toBe(
      'received?status=Failed&terminal=true&fingerprint=v1%3A9f2c41&consumer=orders%3Abilling-handler&node=node-b',
    )
    expect(parseFailureGroup('failed:published:v1:expired::orders')).toEqual({
      node: '',
      kind: 'published',
      fingerprint: 'v1:expired',
      consumer: '',
      store: 'orders',
    })
    expect(parseFailureGroup('failed:queued:v1:x:y:z')).toBeUndefined()
    expect(parseFailureGroup('failed:received:9f2c41:Billing:primary')).toBeUndefined()
  })

  it('reads failure groups whose node name holds a colon or is named failed', () => {
    expect(parseFailureGroup('host:8080:failed:received:v1:9f2c41:orders:primary')).toEqual({
      node: 'host:8080',
      kind: 'received',
      fingerprint: 'v1:9f2c41',
      consumer: 'orders',
      store: 'primary',
    })
    expect(parseFailureGroup('failed:8080:failed:received:v1:9f2c41:orders:primary')).toEqual({
      node: 'failed:8080',
      kind: 'received',
      fingerprint: 'v1:9f2c41',
      consumer: 'orders',
      store: 'primary',
    })
    expect(parseFailureGroup('failed:failed:published:v1:expired::orders')).toEqual({
      node: 'failed',
      kind: 'published',
      fingerprint: 'v1:expired',
      consumer: '',
      store: 'orders',
    })
  })

  it('reads only measured seconds of the last minute as a rate, and none as no rate', () => {
    expect(lastMinuteRate([])).toBeUndefined()
    expect(lastMinuteRate([null, null])).toBeUndefined()
    expect(lastMinuteRate([...Array.from({ length: 60 }, () => 100), 2, null, 4])).toBeCloseTo((57 * 100 + 6) / 59)
  })

  it('keeps retrying and held out of an Operation’s scope, which cannot say them', () => {
    const retrying = readFilter(new URLSearchParams('retrying=true&status=Failed'), 'received')

    expect(retrying.status).toBe('')
    expect(canScope(retrying, 'received')).toBe(false)
    expect(canScope(readFilter(new URLSearchParams('held=true'), 'received'), 'received')).toBe(false)
    // An Operation runs on one store, so a published list over every store cannot select all its matches.
    expect(canScope(readFilter(new URLSearchParams('status=failed'), 'published'), 'published')).toBe(false)
    expect(canScope(readFilter(new URLSearchParams('status=failed&store=orders'), 'published'), 'published')).toBe(true)
    expect(
      operationScope(
        readFilter(new URLSearchParams('status=failed&terminal=true&store=orders'), 'published'),
        'node-b',
      ),
    ).toEqual({
      node: 'node-b',
      store: 'orders',
      status: 'Failed',
      terminalOnly: true,
    })
  })

  it('registers every sidebar entry with the count key its list counts', () => {
    const entries: readonly { id: string; label: string; route: string; countKey?: string }[] =
      messaging.sidebar.flatMap(
        (section): readonly { id: string; label: string; route: string; countKey?: string }[] => section.entries,
      )

    expect(entries.map((entry) => entry.label)).toEqual([
      'Dashboard',
      'All published',
      'Succeeded',
      'Failed',
      'Retrying',
      'Delayed',
      'Scheduled',
      'Queued',
      'Scheduled deliveries',
      'All received',
      'Succeeded',
      'Failed',
      'Retrying',
      'Held',
      'Parked keys',
      'Consumers',
      'Contracts',
      'Nodes',
      'Unknown lanes',
      'Operator log',
    ])
    expect(entries.find((entry) => entry.id === 'messaging.nav.received-failed')).toMatchObject({
      route: 'received?status=Failed&terminal=true',
      countKey: 'received.failed',
    })
  })

  it('includes the node query parameter on consumer object links', () => {
    expect(messaging.objectKinds!.consumer!.route('node-b~Billing.PeerConsumer')).toBe(
      'consumers?open=node-b~Billing.PeerConsumer&node=node-b',
    )
  })

  it('resolves open consumers by row id, circuit id and lane, node-scoped id, and bare identity', () => {
    const bus = {
      id: consumerRowId({ lane: 'bus', identity: 'billing~charge' }),
      lane: 'bus',
      identity: 'billing~charge',
    }
    const queue = {
      id: consumerRowId({ lane: 'queue', identity: 'billing~charge' }),
      lane: 'queue',
      identity: 'billing~charge',
    }
    const circuits = [
      {
        id: 'node-a~0:billing~charge',
        consumer: 'billing~charge',
        lane: 'Bus' as const,
        state: 'Open' as const,
        consecutiveFailures: 3,
        failureThreshold: 3,
      },
      {
        id: 'node-a~1:billing~charge',
        consumer: 'billing~charge',
        lane: 'Queue' as const,
        state: 'Open' as const,
        consecutiveFailures: 3,
        failureThreshold: 3,
      },
    ]

    expect(findOpenConsumer([bus, queue], circuits, 'queue:billing~charge')).toBe(queue)
    expect(findOpenConsumer([bus, queue], circuits, 'node-a~1:billing~charge')).toBe(queue)
    expect(findOpenConsumer([bus, queue], circuits, 'node-b~billing~charge')).toBe(bus)
    expect(findOpenConsumer([bus, queue], circuits, 'billing~charge')).toBe(bus)
    expect(findOpenConsumer([bus, queue], circuits, undefined)).toBeUndefined()
  })
})
