import { createFakeStream } from '@headless/dashboard-sdk/testing'
import { describe, expect, it } from 'vitest'
import { maxHeld, pausable } from '../src/pause.ts'

const change = (id: string) => ({ module: 'jobs', kind: 'run', id, topic: 'jobs.run', version: '1' })

function subscribedStream() {
  const stream = createFakeStream()
  stream.subscribe(['jobs.run', 'messaging.received@node-b'])

  return stream
}

describe('pause', () => {
  it('holds data changes while paused and replays them in arrival order on resume', () => {
    const stream = subscribedStream()
    const live = pausable(stream)
    const seen: string[] = []
    live.on('change', (data) => seen.push(`change ${data.id}`))
    live.on('attention.changed', (data) => seen.push(`attention ${data.module}`))

    live.setPaused(true)
    stream.push('change', change('r1'))
    stream.push('attention.changed', { module: 'jobs' })
    stream.push('change', change('r2'))

    expect(seen).toEqual([])
    expect(live.getPending()).toBe(3)

    live.setPaused(false)

    expect(seen).toEqual(['change r1', 'attention jobs', 'change r2'])
    expect(live.getPending()).toBeNull()
  })

  it('holds a node reset while paused and applies it on resume, in arrival order', () => {
    const stream = subscribedStream()
    const live = pausable(stream)
    const seen: string[] = []
    live.on('change', (data) => seen.push(`change ${data.id}`))
    live.on('node.reset', (data) => seen.push(`node.reset ${data.node}`))

    live.setPaused(true)
    stream.push('change', change('r1'))
    stream.push('node.reset', { module: 'messaging', node: 'node-b' })

    expect(seen).toEqual([])
    expect(live.getPending()).toBe(2)

    live.setPaused(false)

    expect(seen).toEqual(['change r1', 'node.reset node-b'])
  })

  it('replays one reset instead of the held changes once a pause outlasts the cap, keeping the count exact', () => {
    const stream = subscribedStream()
    const live = pausable(stream)
    const seen: string[] = []
    live.on('change', (data) => seen.push(`change ${data.id}`))
    live.on('reset', () => seen.push('reset'))

    live.setPaused(true)

    for (let index = 0; index <= maxHeld; index++) {
      stream.push('change', change(`r${index}`))
    }

    stream.push('change', change('late'))

    expect(live.getPending()).toBe(maxHeld + 2)

    live.setPaused(false)

    // Every view reads again, so no change the server never resends is lost; the one after the reset still applies.
    expect(seen).toEqual(['reset', 'change late'])
  })

  it('passes a module going stale through while paused, since it is not data', () => {
    const stream = subscribedStream()
    const live = pausable(stream)
    const seen: boolean[] = []
    live.on('module.stale', (data) => seen.push(data.stale))

    live.setPaused(true)
    stream.push('module.stale', { module: 'jobs', stale: true })

    expect(seen).toEqual([true])
    expect(live.getPending()).toBe(0)
  })

  it('isolates a throwing handler during resume so remaining listeners, queued events, and pause notifications still run', () => {
    const stream = subscribedStream()
    const live = pausable(stream)
    const seen: string[] = []
    let pauseNotified = 0

    live.on('change', (data) => {
      if (data.id === 'r1') {
        throw new Error('listener boom')
      }

      seen.push(`first ${data.id}`)
    })
    live.on('change', (data) => seen.push(`second ${data.id}`))
    live.onPauseChange(() => {
      pauseNotified += 1
    })

    live.setPaused(true)
    stream.push('change', change('r1'))
    stream.push('change', change('r2'))
    pauseNotified = 0

    expect(() => live.setPaused(false)).not.toThrow()
    expect(seen).toEqual(['second r1', 'first r2', 'second r2'])
    expect(live.getPending()).toBeNull()
    expect(pauseNotified).toBeGreaterThan(0)
  })

  it('preserves event order for synchronous arrivals and re-queues remaining events when a replayed handler pauses again', () => {
    const stream = subscribedStream()
    const live = pausable(stream)
    const seen: string[] = []

    live.on('change', (data) => {
      seen.push(data.id)

      if (data.id === 'r1') {
        stream.push('change', change('r3'))
      }
    })

    live.setPaused(true)
    stream.push('change', change('r1'))
    stream.push('change', change('r2'))
    live.setPaused(false)

    expect(seen).toEqual(['r1', 'r2', 'r3'])

    const seen2: string[] = []
    const stream2 = subscribedStream()
    const live2 = pausable(stream2)

    live2.on('change', (data) => {
      seen2.push(data.id)

      if (data.id === 'a1') {
        live2.setPaused(true)
      }
    })

    live2.setPaused(true)
    stream2.push('change', change('a1'))
    stream2.push('change', change('a2'))
    live2.setPaused(false)

    expect(seen2).toEqual(['a1'])
    expect(live2.getPending()).toBe(1)

    live2.setPaused(false)
    expect(seen2).toEqual(['a1', 'a2'])
    expect(live2.getPending()).toBeNull()
  })
})
