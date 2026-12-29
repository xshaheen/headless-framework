import { act } from '@testing-library/react'
import type { DashboardStream, StreamChange, StreamEventMap, StreamEventName, StreamStatus } from '../stream/types.ts'

/** A stream a test drives by hand: it pushes events and sets the status, and reads the topics views subscribed. */
export interface FakeStream extends DashboardStream {
  push<K extends StreamEventName>(type: K, data: StreamEventMap[K]): void
  setStatus(status: StreamStatus): void
  setPaused(paused: boolean): void
  /** The topics the mounted views hold now. */
  topics(): string[]
}

const heldEvents: ReadonlySet<StreamEventName> = new Set(['change', 'attention.changed', 'reset', 'subscribed', 'node.reset'])

export function createFakeStream(): FakeStream {
  const topics = new Map<string, number>()
  const handlers = new Map<StreamEventName, Set<(data: never) => void>>()
  const statusListeners = new Set<() => void>()
  const pauseListeners = new Set<() => void>()
  const queue: [StreamEventName, unknown][] = []
  const nodeStale = new Map<string, StreamEventMap['node.stale']>()
  let status: StreamStatus = 'live'
  let staleSince: number | null = null
  let paused = false

  function nodeKey(moduleId: string, node: string) {
    return `${moduleId}\0${node}`
  }

  function parseNodeTopic(topic: string): { module: string; node: string } | null {
    const dot = topic.indexOf('.')
    const at = topic.indexOf('@')

    if (dot <= 0 || at <= dot + 1 || at === topic.length - 1) {
      return null
    }

    return { module: topic.slice(0, dot), node: topic.slice(at + 1) }
  }

  function watchesNode(moduleId: string, node: string) {
    const prefix = `${moduleId}.`
    const suffix = `@${node}`

    for (const topic of topics.keys()) {
      if (topic.startsWith(prefix) && topic.endsWith(suffix)) {
        return true
      }
    }

    return false
  }

  function dispatch(type: StreamEventName, data: unknown) {
    for (const handler of [...(handlers.get(type) ?? [])]) {
      ;(handler as (value: unknown) => void)(data)
    }
  }

  return {
    subscribe(list) {
      const replay: StreamEventMap['node.stale'][] = []
      const replayed = new Set<string>()

      for (const topic of list) {
        const parsed = parseNodeTopic(topic)
        const wasWatching = parsed ? watchesNode(parsed.module, parsed.node) : true
        topics.set(topic, (topics.get(topic) ?? 0) + 1)

        if (parsed && !wasWatching) {
          const key = nodeKey(parsed.module, parsed.node)
          const pending = nodeStale.get(key)

          if (pending && !replayed.has(key)) {
            replayed.add(key)
            replay.push(pending)
          }
        }
      }

      for (const event of replay) {
        dispatch('node.stale', event)
      }

      return () =>
        list.forEach((topic) => {
          const count = (topics.get(topic) ?? 1) - 1

          if (count > 0) {
            topics.set(topic, count)
          } else {
            topics.delete(topic)
          }
        })
    },
    on(type, handler) {
      const set = handlers.get(type) ?? new Set()
      handlers.set(type, set)
      set.add(handler as (data: never) => void)

      return () => {
        set.delete(handler as (data: never) => void)
      }
    },
    getStatus: () => status,
    getStaleSince: () => staleSince,
    onStatusChange(listener) {
      statusListeners.add(listener)

      return () => {
        statusListeners.delete(listener)
      }
    },
    reconnect() {},
    isPaused: () => paused,
    onPauseChange(listener) {
      pauseListeners.add(listener)

      return () => {
        pauseListeners.delete(listener)
      }
    },
    push(type, data) {
      if (type === 'change' && !topics.has((data as StreamChange).topic)) {
        return
      }

      if (type === 'node.stale') {
        const event = data as StreamEventMap['node.stale']
        const key = nodeKey(event.module, event.node)

        if (event.stale) {
          nodeStale.set(key, event)
        } else {
          nodeStale.delete(key)
        }

        if (!watchesNode(event.module, event.node)) {
          return
        }
      }

      if (type === 'node.reset') {
        const event = data as { module: string; node: string }

        if (!watchesNode(event.module, event.node)) {
          return
        }
      }

      if (paused && heldEvents.has(type)) {
        queue.push([type, data])
        return
      }

      act(() => {
        dispatch(type, data)
      })
    },
    setStatus(next) {
      act(() => {
        status = next
        staleSince = next === 'stale' ? Date.now() : null
        statusListeners.forEach((listener) => listener())
      })
    },
    setPaused(next) {
      if (paused === next) {
        return
      }

      act(() => {
        paused = next
        pauseListeners.forEach((listener) => listener())

        if (!paused && queue.length > 0) {
          const waiting = queue.splice(0)

          for (let index = 0; index < waiting.length; index += 1) {
            if (paused) {
              queue.unshift(...waiting.slice(index))
              break
            }

            const [type, data] = waiting[index]!
            dispatch(type, data)
          }
        }
      })
    },
    topics: () => [...topics.keys()].sort(),
  }
}
