import type { DashboardStream, StreamEventName } from '@headless/dashboard-sdk/stream'

/** The stream every view reads, plus this tab's pause: data changes wait in order until Resume applies them. */
export interface PausableStream extends DashboardStream {
  setPaused(paused: boolean): void
  /** How many updates wait while paused; `null` while live. */
  getPending(): number | null
  onPauseChange(listener: () => void): () => void
}

// Data changes wait while paused, and so does a node's reset, which makes its views read again. A stale or session
// signal is not data, and the operator's own command results come back through the API, not the stream, so both
// still apply at once.
const held: ReadonlySet<StreamEventName> = new Set(['change', 'attention.changed', 'reset', 'subscribed', 'node.reset'])

/**
 * How many events a paused tab holds. Past it the held events give way to one `reset`, which makes every view read
 * again on Resume: dropping the oldest instead would lose changes the server never sends again.
 */
export const maxHeld = 500

/**
 * Wraps the shared stream so this tab can pause applying data changes. The connection stays open for the other tabs;
 * this tab only holds what arrives, and Resume replays it through the same handlers, in the order it came. A pause
 * that outlasts `maxHeld` events replays one `reset` instead, while the count of waiting updates stays exact.
 */
export function pausable(stream: DashboardStream): PausableStream {
  const handlers = new Map<StreamEventName, Set<(data: never) => void>>()
  const listeners = new Set<() => void>()
  let queue: [StreamEventName, unknown][] | null = null
  let replay: [StreamEventName, unknown][] | null = null
  let pending = 0

  function dispatch(type: StreamEventName, data: unknown) {
    // Isolate each listener so one failure cannot drop sibling listeners or remaining queued events on resume.
    for (const handler of [...(handlers.get(type) ?? [])]) {
      try {
        handler(data as never)
      } catch {
        // Keep replaying for the other views; a throwing handler never wedges Pause.
      }
    }
  }

  function notify() {
    for (const listener of [...listeners]) {
      try {
        listener()
      } catch {
        // Keep notifying remaining subscribers such as the top-bar indicator and count catch-up.
      }
    }
  }

  return {
    subscribe: (topics) => stream.subscribe(topics),
    getStatus: () => stream.getStatus(),
    getStaleSince: () => stream.getStaleSince(),
    onStatusChange: (listener) => stream.onStatusChange(listener),
    reconnect: () => stream.reconnect(),

    on(type, handler) {
      const own = handlers.get(type) ?? new Set<(data: never) => void>()

      if (!handlers.has(type)) {
        handlers.set(type, own)
        // One listener per event type on the shared stream, for the tab's lifetime; handlers come and go below it.
        stream.on(type, (data) => {
          if (queue && held.has(type)) {
            // A reopened stream's `subscribed` is bookkeeping, not an update the operator would count.
            pending += type === 'subscribed' ? 0 : 1

            if (queue.length < maxHeld) {
              queue.push([type, data])
            } else {
              queue = [['reset', {}]]
            }

            notify()
          } else if (replay && held.has(type)) {
            // Keep synchronous arrivals behind older events still draining from the replay queue.
            replay.push([type, data])
          } else {
            dispatch(type, data)
          }
        })
      }

      own.add(handler as (data: never) => void)

      return () => {
        own.delete(handler as (data: never) => void)
      }
    },

    setPaused(paused) {
      if (paused === (queue !== null)) {
        return
      }

      const waiting = queue
      queue = paused ? [] : null
      pending = 0

      if (!waiting || waiting.length === 0) {
        notify()
        return
      }

      if (replay) {
        replay.push(...waiting)
        notify()
        return
      }

      replay = [...waiting]

      try {
        while (replay.length > 0) {
          if (queue !== null) {
            // A replayed handler paused the stream again: keep the remaining older events ahead of any newer ones.
            const remaining = replay
            const combined = [...remaining, ...queue]
            pending += remaining.filter(([eventType]) => eventType !== 'subscribed').length
            queue = combined.length <= maxHeld ? combined : [['reset', {}]]
            break
          }

          const [type, data] = replay.shift()!
          dispatch(type, data)
        }
      } finally {
        replay = null
        notify()
      }
    },

    getPending: () => (queue ? pending : null),
    isPaused: () => queue !== null,

    onPauseChange(listener) {
      listeners.add(listener)

      return () => {
        listeners.delete(listener)
      }
    },
  }
}
