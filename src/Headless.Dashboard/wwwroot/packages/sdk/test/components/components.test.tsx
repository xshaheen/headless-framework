import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { useState, type ReactNode } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '../../src/testing/timers.ts'
import { Button } from '../../src/components/button.tsx'
import { Dialog } from '../../src/components/dialog.tsx'
import { LiveIndicator, ToastRegion } from '../../src/components/live.tsx'
import { FailureReason, splitFailure, StatusMark } from '../../src/components/marks.tsx'
import { CommandPalette } from '../../src/components/palette/command-palette.tsx'
import { DashboardProvider, useDashboard } from '../../src/context.tsx'
import { createDashboardClient } from '../../src/data/client.tsx'
import { createFakeStream, type FakeStream } from '../../src/testing/fake-stream.ts'
import { createToastStore } from '../../src/toast-store.ts'

function withDashboard(children: ReactNode, stream: FakeStream = createFakeStream()) {
  return (
    <DashboardProvider
      client={createDashboardClient()}
      environment={{
        basePath: '/headless',
        apiBase: '/headless/api',
        session: { authenticated: true },
        permissions: {},
        stream,
        api: { request: vi.fn() },
      }}
    >
      {children}
    </DashboardProvider>
  )
}

describe('overlays', () => {
  function Opener() {
    const [open, setOpen] = useState(false)

    return (
      <>
        <Button onPress={() => setOpen(true)}>Open details</Button>
        <Dialog isOpen={open} onOpenChange={setOpen} title="Run details">
          <Button onPress={() => setOpen(false)}>Close details</Button>
        </Dialog>
      </>
    )
  }

  it('returns focus to the control that opened the dialog', async () => {
    const user = userEvent.setup()
    render(<Opener />)
    const opener = screen.getByRole('button', { name: 'Open details' })

    await user.click(opener)
    expect(screen.getByRole('dialog', { name: 'Run details' })).toBeTruthy()

    await user.click(screen.getByRole('button', { name: 'Close details' }))

    expect(screen.queryByRole('dialog')).toBeNull()
    await waitFor(() => expect(document.activeElement).toBe(opener))
  })

  it('closes on Esc and returns focus', async () => {
    const user = userEvent.setup()
    render(<Opener />)
    const opener = screen.getByRole('button', { name: 'Open details' })

    await user.click(opener)
    await user.keyboard('{Escape}')

    expect(screen.queryByRole('dialog')).toBeNull()
    await waitFor(() => expect(document.activeElement).toBe(opener))
  })
})

describe('live indicator', () => {
  afterEach(async () => {
    await restoreRealTimers()
  })

  it('announces Stale through a live region and offers Reconnect', () => {
    vi.useFakeTimers()
    const stream = createFakeStream()
    const reconnect = vi.spyOn(stream, 'reconnect')
    render(withDashboard(<LiveIndicator />, stream))

    expect(screen.getByText('Live')).toBeTruthy()

    stream.setStatus('stale')
    act(() => {
      vi.advanceTimersByTime(40_000)
    })

    expect(screen.getByText('Stale — 40 s')).toBeTruthy()
    expect(screen.getByRole('status').textContent).toBe('Live updates stopped. What you see may be out of date.')

    act(() => screen.getByRole('button', { name: 'Reconnect' }).click())
    expect(reconnect).toHaveBeenCalled()
  })
})

describe('toasts and buttons', () => {
  it('shows a toast with its action, which dismisses it', async () => {
    const user = userEvent.setup()
    const undo = vi.fn()

    function Show() {
      const { toasts } = useDashboard()

      return <Button onPress={() => toasts.show({ message: 'Held 3 generations', action: { label: 'Undo', onAction: undo } })}>Hold</Button>
    }

    render(withDashboard(<><Show /><ToastRegion /></>))
    await user.click(screen.getByRole('button', { name: 'Hold' }))
    await user.click(screen.getByRole('button', { name: 'Undo' }))

    expect(undo).toHaveBeenCalledTimes(1)
    expect(screen.queryByText('Held 3 generations')).toBeNull()
  })

  it('caps the toast queue and auto-dismisses non-action toasts', async () => {
    vi.useFakeTimers()

    try {
      const store = createToastStore()

      for (let index = 1; index <= 8; index++) {
        store.show({ message: `Toast ${index}` })
      }

      expect(store.getToasts().map((toast) => toast.message)).toEqual([
        'Toast 4',
        'Toast 5',
        'Toast 6',
        'Toast 7',
        'Toast 8',
      ])

      await vi.advanceTimersByTimeAsync(10_000)
      expect(store.getToasts()).toEqual([])
    } finally {
      await restoreRealTimers()
    }
  })

  it('keeps a toast alive while either keyboard focus or hover holds, and auto-dismisses once both clear', async () => {
    vi.useFakeTimers()

    try {
      let showToast!: (message: string) => void

      function Trigger() {
        const { toasts } = useDashboard()
        showToast = (message) => toasts.show({ message })
        return null
      }

      render(
        withDashboard(
          <>
            <Trigger />
            <ToastRegion />
          </>,
        ),
      )

      act(() => {
        showToast('Saved changes')
      })

      const group = screen.getByRole('group', { name: 'Saved changes' })
      const dismiss = screen.getByRole('button', { name: 'Dismiss' })

      // Focus Dismiss, then hover and unhover the toast: focus alone must still keep auto-dismiss paused.
      fireEvent.focus(dismiss)
      fireEvent.mouseEnter(group)
      fireEvent.mouseLeave(group)

      await act(async () => {
        await vi.advanceTimersByTimeAsync(10_000)
      })
      expect(screen.queryByText('Saved changes')).toBeTruthy()

      // Moving focus out resumes auto-dismiss.
      fireEvent.blur(dismiss, { relatedTarget: document.body })
      await act(async () => {
        await vi.advanceTimersByTimeAsync(6_000)
      })
      expect(screen.queryByText('Saved changes')).toBeNull()
    } finally {
      await restoreRealTimers()
    }
  })

  it('keeps a disabled action focusable, explains why, and ignores presses', async () => {
    const user = userEvent.setup()
    const onPress = vi.fn()
    render(<Button onPress={onPress} disabledReason="Running - cancel instead">Requeue</Button>)
    const button = screen.getByRole('button', { name: 'Requeue' })

    await user.tab()
    expect(document.activeElement).toBe(button)
    expect(button.getAttribute('aria-disabled')).toBe('true')
    expect(button.hasAttribute('disabled')).toBe(false)
    expect(document.getElementById(button.getAttribute('aria-describedby')!)?.textContent).toBe('Running - cancel instead')

    await user.click(button)
    expect(onPress).not.toHaveBeenCalled()
  })

  it.each(['sched', 'enq', 'proc', 'ok', 'fail', 'off'] as const)('marks the %s role with its class and keeps the label outside the dot', (role) => {
    render(<StatusMark tone={role} label="State" />)

    const status = screen.getByText('State')
    const mark = status.querySelector('.hd-mark')!

    expect(status.classList).toContain(`hd-tone-${role}`)
    expect(mark.getAttribute('aria-hidden')).toBe('true')
    expect(mark.textContent).toBe('')
  })
})

describe('command palette', () => {
  it('filters items as the operator types and runs the chosen one', async () => {
    const user = userEvent.setup()
    const openRuns = vi.fn()
    const onOpenChange = vi.fn()
    render(
      <CommandPalette
        isOpen
        onOpenChange={onOpenChange}
        items={[
          { id: 'runs', label: 'Go to runs', kind: 'View', onAction: openRuns },
          { id: 'needs', label: 'Go to Needs you', kind: 'View', onAction: vi.fn() },
        ]}
      />,
    )

    await user.keyboard('runs')
    expect(screen.queryByRole('menuitem', { name: /Needs you/ })).toBeNull()

    await user.keyboard('{Enter}')
    expect(openRuns).toHaveBeenCalledTimes(1)
    expect(onOpenChange).toHaveBeenCalledWith(false)
  })
})

describe('failure reason', () => {
  it('leads with the type without its namespace and keeps the whole text as the title', () => {
    render(<FailureReason type="System.TimeoutException" message="The consumer did not acknowledge." />)

    const reason = screen.getByTitle('System.TimeoutException: The consumer did not acknowledge.')
    expect(reason.textContent).toBe('TimeoutException: The consumer did not acknowledge.')
  })

  it('reads a generic type by its own name, not by the last dot of its arguments', () => {
    render(<FailureReason type="Billing.Refused`1[[System.String, System.Private.CoreLib]]" message="No." />)

    expect(screen.getByText('Refused`1')).toBeTruthy()
  })

  it('reads a plain reason as its message alone, and draws nothing without either part', () => {
    const { container, rerender } = render(<FailureReason message="The lease lapsed." />)
    expect(screen.getByTitle('The lease lapsed.').textContent).toBe('The lease lapsed.')

    rerender(<FailureReason type={null} message="" />)
    expect(container.textContent).toBe('')
  })

  it('splits a stored line at its type, and keeps a line that opens with no type whole', () => {
    expect(splitFailure('IOException: The disk is full: /var')).toEqual({
      type: 'IOException',
      message: 'The disk is full: /var',
    })
    expect(splitFailure('Billing.CardError: declined')).toEqual({ type: 'Billing.CardError', message: 'declined' })
    expect(splitFailure('Lease lapsed: the node is not alive')).toEqual({
      message: 'Lease lapsed: the node is not alive',
    })
  })
})
