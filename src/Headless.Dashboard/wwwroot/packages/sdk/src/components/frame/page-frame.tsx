// The React Compiler's memo caches cost the SDK more bytes than this frame's renders save, and the shell's assets sit
// near their size budget.
'use no memo'

import {
  createContext,
  useContext,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type KeyboardEvent,
  type PointerEvent,
  type ReactNode,
  type RefObject,
} from 'react'
import { useSearchParams } from '../../router/index.ts'
import { below, remember, useBelow } from '../breakpoints.ts'
import { useViewKeys } from '../keymap.tsx'

export interface PageFrameOptions<T extends { id: string }> {
  /**
   * The view's stable id, such as `jobs.failed`. The panel's height is remembered per view under it, and the side
   * placement per product under its first segment.
   */
  viewId: string
  /** The rows in the list, in order; `J`/`K` walk them. */
  rows: readonly T[]
  /** Whether a row still matches the list's filter; an open row that stops matching stays open with a note. */
  matches?: (row: T) => boolean
  /** Keeps checked ids when live updates remove rows, so a filter-wide selection mode is not cancelled mid-stream. */
  preserveChecked?: boolean
}

/** A list view's open row, row cursor, and checked rows, as `usePageFrame` returns them for `PageFrame`. */
export interface PageFrameState {
  viewId: string
  /** The open row's id, from `?open=`; `null` when the panel is closed. */
  openId: string | null
  /**
   * Opens a row in the panel and adds a history entry, or replaces the open row's entry with `replace` (the panel
   * following the focus, as `J`/`K` do); focus stays where it is.
   */
  open: (id: string, replace?: boolean) => void
  /** Closes the panel, adding a history entry so Back reopens it; focus returns to the row that was open. */
  close: () => void
  /** The row `J`/`K` and `X` act on. */
  cursorId: string | null
  setCursor: (id: string) => void
  /** The bulk selection: view state that survives live updates but not a reload. */
  checked: ReadonlySet<string>
  setChecked: (ids: ReadonlySet<string>) => void
  /**
   * The checked rows the last bulk action refused, each with its reason; the list tags each in its row. A change to
   * the checked rows clears them, because they answered for the old set.
   */
  refused: ReadonlyMap<string, string>
  setRefused: (reasons: ReadonlyMap<string, string>) => void
  /** How many times `View` asked to see the refused rows; above 0 the list highlights them and scrolls to the first. */
  revealed: number
  reveal: () => void
  /** The open row no longer matches the list's filter. */
  stale: boolean
  /** The list region; `PageFrame` attaches it, and rows inside carry `data-row-id` so the frame can focus them. */
  listRef: RefObject<HTMLDivElement | null>
}

const none: ReadonlySet<string> = new Set()

const frameFocusers = new WeakMap<RefObject<HTMLDivElement | null>, Set<(id: string) => boolean>>()

/** Lets a virtualized list inside a `PageFrame` scroll an offscreen row into view before focusing it. */
export function registerFrameFocuser(
  listRef: RefObject<HTMLDivElement | null>,
  focusRow: (id: string) => boolean,
): () => void {
  const focusers = frameFocusers.get(listRef) ?? new Set<(id: string) => boolean>()
  focusers.add(focusRow)
  frameFocusers.set(listRef, focusers)

  return () => {
    focusers.delete(focusRow)

    if (focusers.size === 0) {
      frameFocusers.delete(listRef)
    }
  }
}

/**
 * The open row and the checked rows of a list view, for `PageFrame`. Only the open row is in the URL (`?open=<id>`).
 * `J`/`K` move the cursor and an open panel follows it, replacing the history entry; `X` checks the cursor row
 * without opening it; `Esc` closes, in order, a popover or menu (which handles it first), the panel, then the checked
 * rows. Rows in the list carry `data-row-id`; `Enter` on one opens it.
 */
export function usePageFrame<T extends { id: string }>({
  viewId,
  rows,
  matches,
  preserveChecked = false,
}: PageFrameOptions<T>): PageFrameState {
  const [params, setParams] = useSearchParams()
  const openId = params.get('open')
  const [cursor, setCursor] = useState<string | null>(null)
  const [checked, setCheckedState] = useState(none)
  const [refused, setRefusedState] = useState<ReadonlyMap<string, string>>(new Map())
  const [revealed, setRevealed] = useState(0)
  const listRef = useRef<HTMLDivElement>(null)
  const shown = useRef(openId)
  const cursorId = cursor ?? openId
  const openRow = rows.find((row) => row.id === openId)

  // Drop checked ids that left `rows` (deleted or replaced by a new query) so no invisible ghost id stays checked.
  // Keep refusal tags for rows that remain on screen, and leave checked ids intact while a filter-wide selection holds.
  const rowIds = !preserveChecked && checked.size > 0 ? new Set(rows.map((row) => row.id)) : undefined
  const activeChecked =
    rowIds === undefined || [...checked].every((id) => rowIds.has(id))
      ? checked
      : new Set([...checked].filter((id) => rowIds.has(id)))

  if (activeChecked !== checked) {
    setCheckedState(activeChecked.size === 0 ? none : activeChecked)

    if (refused.size > 0 && rowIds !== undefined) {
      const keptRefused = new Map([...refused].filter(([id]) => rowIds.has(id)))

      if (keptRefused.size !== refused.size) {
        setRefusedState(keptRefused)
      }
    }
  }

  const shownRows = matches ? rows.filter((row) => row.id === openId || activeChecked.has(row.id) || matches(row)) : rows

  function show(id: string | null, replace?: boolean) {
    setParams(
      (next) => {
        if (id) {
          next.set('open', id)
        } else {
          next.delete('open')
        }

        return next
      },
      { replace },
    )
  }

  function focusRow(id: string) {
    const registered = frameFocusers.get(listRef)

    if (registered) {
      for (const focus of registered) {
        if (focus(id)) {
          return
        }
      }
    }

    listRef.current?.querySelector<HTMLElement>(`[data-row-id="${CSS.escape(id)}"]`)?.focus()
  }

  function setChecked(ids: ReadonlySet<string>) {
    setCheckedState(ids)
    setRefused(new Map())
  }

  function setRefused(reasons: ReadonlyMap<string, string>) {
    setRefusedState(reasons)
    setRevealed(0)
  }

  function move(step: number) {
    const index = shownRows.findIndex((row) => row.id === cursorId)
    const row = shownRows[index === -1 ? 0 : index + step]

    if (!row) {
      return
    }

    setCursor(row.id)
    focusRow(row.id)

    if (openId) {
      show(row.id, true)
    }
  }

  const state: PageFrameState = {
    viewId,
    openId,
    open: (id, replace) => {
      setCursor(id)

      if (id !== openId) {
        show(id, replace)
      }
    },
    close: () => show(null),
    cursorId,
    setCursor,
    checked: activeChecked,
    setChecked,
    refused,
    setRefused,
    revealed,
    reveal: () => setRevealed((count) => count + 1),
    stale: Boolean(openRow && matches && !matches(openRow)),
    listRef,
  }

  // Taken over from the list's own keys, so the open panel follows the cursor and X checks rather than opens.
  useViewKeys({
    next: () => move(1),
    previous: () => move(-1),
    toggle: () => {
      if (cursorId && shownRows.some((row) => row.id === cursorId)) {
        const next = new Set(activeChecked)

        if (!next.delete(cursorId)) {
          next.add(cursorId)
        }

        setChecked(next)
      }
    },
  })

  const escape = useRef<() => boolean>(() => false)
  escape.current = () => {
    if (openId) {
      show(null)
    } else if (activeChecked.size > 0) {
      setChecked(none)
    } else {
      return false
    }

    return true
  }

  useEffect(() => {
    function onKeyDown(event: globalThis.KeyboardEvent) {
      // A popover, menu, or dialog handles its own Esc first; one still open when the key reaches here keeps it, so
      // one press never closes it and the panel together.
      if (
        event.key !== 'Escape' ||
        event.defaultPrevented ||
        document.querySelector('[role="dialog"]:not(.hd-panel), [role="alertdialog"], [role="menu"]')
      ) {
        return
      }

      if (escape.current()) {
        event.preventDefault()
      }
    }

    document.addEventListener('keydown', onKeyDown)

    return () => document.removeEventListener('keydown', onKeyDown)
  }, [])

  // Closing removes the panel and whatever had focus in it, so focus goes back to the row that was open; a close
  // from the list (Esc there) leaves focus where it is.
  useEffect(() => {
    const was = shown.current
    shown.current = openId
    const focused = document.activeElement

    if (was && !openId && (!focused || focused === document.body)) {
      focusRow(was)
    }
  })

  return state
}

interface FrameContext {
  close: () => void
  stale: boolean
  /** The panel holds a form, whose title reads in the sans face rather than as an object's mono name. */
  form: boolean
  /** Below 768 px the panel is a full-screen modal. */
  modal: boolean
  /** At 1280 px and wider the panel can sit beside the list; `null` below. */
  side: boolean | null
  setSide: (side: boolean) => void
}

const Frame = createContext<FrameContext | null>(null)

/** The frame a `DetailPanel` sits in; `null` outside a `PageFrame`, where the panel is its object's own page. */
export function useFrame() {
  return useContext(Frame)
}

/** The panel's shortest height, and the least the list keeps above it. */
const minPanel = 200
const minList = 160

export interface PageFrameProps {
  frame: PageFrameState
  /** A view switch shared across sibling views (such as Fenced leases / Distributed locks), pinned above `stats` so
   * switching views never shifts it vertically. */
  switcher?: ReactNode
  /** The stat strip, when the view has one. */
  stats?: ReactNode
  /** The page header: title, count, filters, selection cluster, primary action. */
  header?: ReactNode
  /** The list, usually a `DataTable`; it scrolls in its own region. */
  children: ReactNode
  /** The `DetailPanel` for the open row, or the add form; the panel region exists only while this is set. */
  panel?: ReactNode
  /** The panel holds a form: it opens taller, its handle reads `Resize form`, and its title reads in the sans face. */
  form?: boolean
}

/**
 * A list-and-detail screen: the stat strip, the page header, the list in its own scroll region, and the detail panel
 * docked under the list behind a resize handle. The handle drags, or moves 16 px per arrow key (64 with Shift),
 * jumps to its limits on Home and End, and resets on double-click; the height is remembered per view. At 1280 px and
 * wider the panel can move to the side; below 768 px it opens full screen.
 */
export function PageFrame({ frame, switcher, stats, header, children, panel, form }: PageFrameProps) {
  // Below 1280 px: 1 (docked below only), below 768 px: 2 (modal), else 0.
  const phone = useBelow(below.phone)
  const wide = useBelow(below.wide)
  const width = phone ? 2 : wide ? 1 : 0
  const key = `hd-panel:${frame.viewId}`
  const sideKey = `hd-panel-side:${frame.viewId.split('.')[0]}`
  const initial = form ? 400 : 340
  const [height, setHeight] = useState(() => Number(remember(key)) || initial)
  const [side, setSideState] = useState(() => remember(sideKey) === '1')
  const [room, setRoom] = useState(0)
  const list = frame.listRef
  const box = useRef<HTMLDivElement>(null)
  const drag = useRef<{ y: number; height: number } | null>(null)
  const beside = side && width === 0
  const open = panel != null
  const max = Math.max(minPanel, room - minList)
  const value = Math.min(max, Math.max(minPanel, height))

  // The list and the panel share what is left under the header; measured again as the window resizes, so a
  // remembered height never squeezes the list below its minimum.
  useLayoutEffect(() => {
    function measure() {
      const shared = (list.current?.offsetHeight ?? 0) + (box.current?.offsetHeight ?? 0)

      if (shared > 0) {
        setRoom(shared)
      }
    }

    measure()
    window.addEventListener('resize', measure)

    return () => window.removeEventListener('resize', measure)
  }, [open, beside, list])

  const lift = open && !beside && width !== 2 ? value : 0

  // The toasts sit outside the frame, so the docked panel's height reaches them through the root: a toast floats
  // above the panel instead of covering it.
  useEffect(() => {
    const root = document.documentElement.style
    root.setProperty('--toast-lift', `${lift}px`)

    return () => {
      root.removeProperty('--toast-lift')
    }
  }, [lift])

  function resize(next: number) {
    const clamped = Math.min(max, Math.max(minPanel, next))
    setHeight(clamped)
    remember(key, String(clamped))
  }

  function onKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    const step = event.shiftKey ? 64 : 16
    const next = { ArrowUp: value + step, ArrowDown: value - step, Home: minPanel, End: max }[event.key]

    if (next !== undefined) {
      event.preventDefault()
      resize(next)
    }
  }

  function onPointerMove(event: PointerEvent<HTMLDivElement>) {
    if (drag.current) {
      resize(drag.current.height + drag.current.y - event.clientY)
    }
  }

  function onListKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    const target = event.target as HTMLElement
    const id = target.closest<HTMLElement>('[data-row-id]')?.dataset.rowId

    if (event.key === 'Enter' && id && !event.defaultPrevented && !target.closest('button, a, input, select, textarea')) {
      frame.open(id)
    }
  }

  const context: FrameContext = {
    close: frame.close,
    stale: frame.stale,
    form: Boolean(form),
    modal: width === 2,
    side: width === 0 ? beside : null,
    setSide: (next) => {
      setSideState(next)
      remember(sideKey, next ? '1' : '')
    },
  }

  return (
    <Frame.Provider value={context}>
      {/* The list and the panel share the height under the header: below, the panel takes the height the handle set
          and the list the rest; beside, the panel runs the content column's full height. The `hd-frame` names are
          the shell's and the layout's hooks. */}
      <div className="hd-frame group/frame flex h-full min-h-0 min-w-0 flex-col data-side:flex-row" data-side={(open && beside) || undefined}>
        <div className="flex min-h-0 min-w-0 flex-1 flex-col">
          {switcher ? (
            <div className="flex flex-none flex-wrap items-center gap-2 border-b border-border bg-card px-4 py-2">
              {switcher}
            </div>
          ) : null}
          {stats}
          {header}
          <div
            ref={list}
            className="hd-frame-list min-h-0 flex-1 overflow-auto"
            onKeyDown={onListKeyDown}
            onFocus={(event) => {
              const id = (event.target as HTMLElement).closest<HTMLElement>('[data-row-id]')?.dataset.rowId

              if (id) {
                frame.setCursor(id)
              }
            }}
          >
            {children}
          </div>
        </div>
        {open && !beside && width !== 2 ? (
          <div
            role="separator"
            aria-orientation="horizontal"
            aria-label={form ? 'Resize form' : 'Resize details'}
            aria-valuenow={value}
            aria-valuemin={minPanel}
            aria-valuemax={max}
            tabIndex={0}
            className="flex h-(--resize-handle) flex-none cursor-row-resize touch-none items-center justify-center border-y border-border bg-deep before:h-(--grip-height) before:w-(--grip-width) before:rounded-xs before:bg-edge before:content-['']"
            onKeyDown={onKeyDown}
            onDoubleClick={() => resize(initial)}
            onPointerDown={(event) => {
              event.currentTarget.setPointerCapture?.(event.pointerId)
              drag.current = { y: event.clientY, height: value }
            }}
            onPointerMove={onPointerMove}
            onPointerUp={() => (drag.current = null)}
            onPointerCancel={() => (drag.current = null)}
            onLostPointerCapture={() => (drag.current = null)}
          />
        ) : null}
        {open ? (
          <div
            ref={box}
            className="hd-frame-panel flex min-h-0 flex-none group-data-side/frame:w-(--panel-side-width) group-data-side/frame:border-s group-data-side/frame:border-border max-md:fixed max-md:inset-0 max-md:z-(--z-dialog)"
            style={beside || width === 2 ? undefined : { blockSize: value }}
          >
            {panel}
          </div>
        ) : null}
      </div>
    </Frame.Provider>
  )
}
