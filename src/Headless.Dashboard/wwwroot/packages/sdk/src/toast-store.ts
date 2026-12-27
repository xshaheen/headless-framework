/** A toast: an outcome with no place on screen, or an inverse action such as Undo. Never the only home of an error. */
export interface Toast {
  id: number
  message: string
  action?: { label: string; onAction: () => void }
}

export interface ToastStore {
  show(toast: Omit<Toast, 'id'>): number
  dismiss(id: number): void
  pause?(id: number): void
  resume?(id: number): void
  getToasts(): readonly Toast[]
  subscribe(listener: () => void): () => void
}

/** Maximum number of live toasts kept at once; older toasts evict so notifications and Undo closures stay bounded. */
export const maxToasts = 5

const autoDismissMs = 5_000

export function createToastStore(): ToastStore {
  let toasts: readonly Toast[] = []
  let next = 1
  const listeners = new Set<() => void>()
  const timers = new Map<number, ReturnType<typeof setTimeout>>()

  function set(value: readonly Toast[]) {
    toasts = value
    listeners.forEach((listener) => listener())
  }

  function clearTimer(id: number) {
    const timer = timers.get(id)

    if (timer !== undefined) {
      clearTimeout(timer)
      timers.delete(id)
    }
  }

  function schedule(id: number) {
    clearTimer(id)
    timers.set(
      id,
      setTimeout(() => {
        timers.delete(id)
        dismiss(id)
      }, autoDismissMs),
    )
  }

  function dismiss(id: number) {
    clearTimer(id)
    set(toasts.filter((toast) => toast.id !== id))
  }

  return {
    show(toast) {
      const id = next++
      const updated = [...toasts, { ...toast, id }]

      if (updated.length > maxToasts) {
        const evicted = updated.splice(0, updated.length - maxToasts)
        evicted.forEach((item) => clearTimer(item.id))
      }

      set(updated)

      if (!toast.action) {
        schedule(id)
      }

      return id
    },
    dismiss,
    pause(id) {
      clearTimer(id)
    },
    resume(id) {
      const toast = toasts.find((item) => item.id === id)

      if (toast && !toast.action) {
        schedule(id)
      }
    },
    getToasts: () => toasts,
    subscribe(listener) {
      listeners.add(listener)

      return () => {
        listeners.delete(listener)
      }
    },
  }
}
