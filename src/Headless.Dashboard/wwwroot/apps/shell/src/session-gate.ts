export type SessionEndReason = 'signed-out' | 'session-ended' | 'forbidden'

export interface ActiveOperationsHandle {
  count: number
  stopAll: () => void
}

/**
 * Coordinates session expiry with mounted Operation panels so a 401 never triggers a conflicting beforeunload prompt
 * or discards an Operation's progress and per-row failure report before the operator can inspect it.
 */
export interface SessionGate {
  setOperations(handle: ActiveOperationsHandle): void
  end(reason: SessionEndReason): boolean
  continueToSignIn(): void
  isHeld(): boolean
  subscribe(listener: () => void): () => void
}

export function createSessionGate(redirect: (reason: SessionEndReason) => void): SessionGate {
  const listeners = new Set<() => void>()
  let operations: ActiveOperationsHandle = { count: 0, stopAll: () => undefined }
  let held = false

  function notify() {
    listeners.forEach((listener) => listener())
  }

  return {
    setOperations(handle) {
      operations = handle
    },

    end(reason) {
      // Stop running Operations and disarm beforeunload before either holding in-page or navigating away.
      operations.stopAll()

      if (reason === 'session-ended' && operations.count > 0) {
        if (!held) {
          held = true
          notify()
        }

        return true
      }

      redirect(reason)
      return true
    },

    continueToSignIn() {
      operations.stopAll()

      if (held) {
        held = false
        notify()
      }

      redirect('session-ended')
    },

    isHeld: () => held,

    subscribe(listener) {
      listeners.add(listener)

      return () => {
        listeners.delete(listener)
      }
    },
  }
}
