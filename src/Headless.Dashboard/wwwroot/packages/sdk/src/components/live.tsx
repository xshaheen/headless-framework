// The React Compiler's memo caches cost the SDK more bytes than these renders save (the one effect here keys on a
// number, so no changed identity re-triggers it), and the shell's assets sit near their size budget.
'use no memo'

import { useEffect, useRef, useState, useSyncExternalStore, type ReactNode } from 'react'
import { ProgressBar as AriaProgressBar } from 'react-aria-components'
import { useDashboard } from '../context.tsx'
import { useNewRows } from '../data/hooks.ts'
import { useStreamStatus } from '../stream/hooks.ts'
import { CloseIcon } from '../icons/index.ts'
import type { Toast } from '../toast-store.ts'
import { Button } from './button.tsx'

/**
 * A visually hidden polite live region: what it holds is announced, never shown. The region stays in the page while
 * its text changes, because a screen reader may stay silent about a region added with its text already in it. A new
 * `id` replaces the text node, so the same words said again, such as a second `Copied`, are announced again.
 */
export function Announcer({ message, id }: { message: string; id?: string | number }) {
  return (
    <div role="status" aria-live="polite" className="sr-only">
      <span key={id}>{message}</span>
    </div>
  )
}

function useSecondsSince(since: number | null) {
  const [now, setNow] = useState(() => Date.now())

  useEffect(() => {
    if (since === null) {
      return undefined
    }

    const timer = setInterval(() => setNow(Date.now()), 1_000)

    return () => clearInterval(timer)
  }, [since])

  return since === null ? 0 : Math.max(0, Math.round((now - since) / 1_000))
}

/**
 * The top bar's live state: `Live`, `Stale — 40 s` with `Reconnect`, or `Paused · 3 updates` while the tab holds its
 * updates (`paused` is how many wait); a dropped stream wins over Paused. Each turn to Stale or Paused is announced
 * once through a live region; the ticking seconds and the waiting count are not.
 */
export function LiveIndicator({ paused }: { paused?: number | null }) {
  const { stream } = useDashboard()
  const { status, staleSince } = useStreamStatus()
  const seconds = useSecondsSince(staleSince)
  const stale = status === 'stale'
  const held = stale ? null : paused
  // Only a turn away from live is news; the steady state is not announced.
  const announcement = stale ? 'Live updates stopped. What you see may be out of date.' : held != null ? 'Live updates paused in this tab.' : ''

  return (
    <span className="inline-flex items-center gap-2 text-muted-foreground">
      <span className="inline-flex items-center gap-1.5 tabular-nums">
        {/* The dot carries the state; the clock beside it stays a text tone, since light --ok and --proc fail 4.5:1. A
            live stream's dot breathes, so a frozen page reads apart from a quiet one. */}
        <i
          aria-hidden="true"
          className={`size-2 rounded-full ${stale ? 'bg-proc' : held != null ? 'bg-off' : 'animate-[hd-pulse_2s_ease-in-out_infinite] bg-ok'}`}
        />
        {stale
          ? `Stale — ${seconds} s`
          : held != null
            ? `Paused · ${held} ${held === 1 ? 'update' : 'updates'}`
            : status === 'live'
              ? 'Live'
              : 'Connecting'}
      </span>
      {stale ? (
        <Button variant="ghost" onPress={() => stream.reconnect()}>
          Reconnect
        </Button>
      ) : null}
      <Announcer message={announcement} />
    </span>
  )
}

/** What a live list says once when rows arrive that it does not show yet; the button beside it carries the count. */
export const newRowsAnnouncement = 'New rows arrived. Show them with the new rows button.'

/**
 * `3 new` above a live list when rows arrived that the list does not show yet: the list keeps the operator's place
 * until they choose to see them. The count is announced through a live region.
 */
export function NewRowsNotice({ topic }: { topic: string }) {
  const { count, isCapped, show } = useNewRows(topic)
  const text = `${count}${isCapped ? '+' : ''} new`

  return (
    <>
      {count > 0 ? (
        <Button variant="ghost" className="self-center text-primary" onPress={() => void show()}>
          {text}
        </Button>
      ) : null}
      {/* The same words while the count climbs, so a busy list is announced once rather than on every arrival. */}
      <Announcer message={count > 0 ? newRowsAnnouncement : ''} />
    </>
  )
}

function ToastItem({ toast }: { toast: Toast }) {
  const { toasts } = useDashboard()
  const hovered = useRef(false)
  const focused = useRef(false)

  return (
    // A group named by its message, so Undo and Dismiss read as this toast's.
    <div
      role="group"
      aria-label={toast.message}
      className="pointer-events-auto flex max-w-full items-center gap-2.5 rounded-xl bg-foreground py-1.5 ps-3 pe-1.5 text-background shadow-lg [&_.hd-btn]:h-auto [&_.hd-btn]:px-1 [&_.hd-btn]:font-semibold [&_.hd-btn]:text-inherit"
      onMouseEnter={() => {
        hovered.current = true
        toasts.pause?.(toast.id)
      }}
      onMouseLeave={() => {
        hovered.current = false

        if (!focused.current) {
          toasts.resume?.(toast.id)
        }
      }}
      onFocus={() => {
        focused.current = true
        toasts.pause?.(toast.id)
      }}
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget as Node | null)) {
          focused.current = false

          if (!hovered.current) {
            toasts.resume?.(toast.id)
          }
        }
      }}
    >
      <span>{toast.message}</span>
      {toast.action ? (
        <Button
          variant="ghost"
          onPress={() => {
            toasts.dismiss(toast.id)
            toast.action?.onAction()
          }}
        >
          {toast.action.label}
        </Button>
      ) : null}
      <Button variant="ghost" icon={CloseIcon} className="opacity-60" aria-label="Dismiss" onPress={() => toasts.dismiss(toast.id)} />
    </div>
  )
}

/** Shows the toasts: outcomes with no place on screen, and Undo for an action that has an inverse. */
export function ToastRegion() {
  const { toasts } = useDashboard()
  const items = useSyncExternalStore(toasts.subscribe, toasts.getToasts)

  return (
    // The page frame sets the lift while the panel is docked below, so a toast never covers the panel; the newest toast
    // sits above the older ones.
    <section
      className="pointer-events-none fixed inset-x-4 bottom-[calc(var(--toast-lift,0px)+var(--sp-7))] z-(--z-toast) flex flex-col-reverse items-end gap-2"
      aria-label="Notifications"
      // The region is always in the page and announces each toast added to it: a toast that brought its own live region
      // with it could go unheard, since a screen reader may stay silent about a region added with its text in it.
      aria-live="polite"
    >
      {items.map((toast) => (
        <ToastItem key={toast.id} toast={toast} />
      ))}
    </section>
  )
}

/**
 * A progress bar with its label and value text, such as an Operation's `1,200 of 5,000 rows`. `inline` draws the bar,
 * `shortText` in place of the value text, and an optional `detail` (such as when the value was reported) on one line
 * that ends in an ellipsis, for a table cell or a row note that must not grow taller than its row. The bar gives up
 * width before the text does, since the value and its detail are what an operator reads. Assistive technology still
 * reads the full `valueText`. The text is in sans with tabular figures, because it carries a message as well as the
 * number, and a finished value shown as plain hint text then reads in the same face.
 */
export function ProgressBar({
  label,
  value,
  max,
  valueText,
  inline = false,
  shortText,
  detail,
}: {
  label: string
  value: number
  max: number
  valueText: string
  inline?: boolean
  shortText?: string
  detail?: ReactNode
}) {
  const percent = max > 0 ? Math.min(100, (value / max) * 100) : 0

  if (inline) {
    return (
      <AriaProgressBar
        className="inline-flex max-w-full min-w-0 items-center gap-2 align-middle"
        aria-label={label}
        value={value}
        maxValue={Math.max(max, 1)}
        valueLabel={valueText}
      >
        <span className="block h-1 w-12 min-w-6 shrink overflow-hidden rounded-xs bg-muted" aria-hidden="true">
          <i className="block h-full rounded-xs bg-proc" style={{ inlineSize: `${percent}%` }} />
        </span>
        <span className="min-w-0 truncate type-small text-faint tabular-nums">
          {shortText ?? valueText}
          {detail ? <> · {detail}</> : null}
        </span>
      </AriaProgressBar>
    )
  }

  return (
    <AriaProgressBar className="flex flex-col gap-1" aria-label={label} value={value} maxValue={Math.max(max, 1)} valueLabel={valueText}>
      <span className="order-1 type-small text-faint tabular-nums">{valueText}</span>
      <span className="block h-1 max-w-(--bar-max) overflow-hidden rounded-xs bg-muted" aria-hidden="true">
        <i className="block h-full rounded-xs bg-proc" style={{ inlineSize: `${percent}%` }} />
      </span>
    </AriaProgressBar>
  )
}
