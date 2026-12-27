import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { node, now, open, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

describe('jobs servers', () => {
  const nodes = [
    node({
      identity: 'node-a',
      role: 'api',
      claimedFunctions: ['billing.charge', 'billing.refund'],
      isLocal: true,
      maxConcurrency: 16,
      running: 2,
      lastHeartbeatAt: '2026-11-05T09:59:50Z',
      lastHostException: 'System.TimeoutException: The store did not answer\n   at Scheduler.Poll()',
      lastHostExceptionAt: '2026-11-05T09:58:00Z',
    }),
    node({
      identity: 'node-b',
      state: 'Suspected',
      claimedFunctions: null,
      maxConcurrency: null,
      running: 500,
      runningCapped: true,
      lastHeartbeatAt: null,
      schedulerState: 'Unknown',
      schedulerStateReason: 'Node forwarding is not configured.',
    }),
  ]

  it('reads the servers again on a stream reset, since no change carries them', async () => {
    const view = open({ nodes }, { path: 'nodes' })
    await screen.findByRole('grid', { name: 'Servers' })
    const reads = () => view.requests.filter((request) => request.path === 'jobs/nodes').length
    const before = reads()

    act(() => view.stream.push('reset', {}))

    await waitFor(() => expect(reads()).toBe(before + 1))
  })

  it('lists each server’s role, state, busy workers, last beat, and claimed functions', async () => {
    open({ nodes }, { path: 'nodes' })

    const row = await screen.findByRole('row', { name: /node-a/ })
    expect(screen.getAllByRole('columnheader').map((header) => header.textContent)).toEqual([
      'Server',
      'Role',
      'State',
      'Scheduler',
      'Workers',
      'Last beat',
      'Claimed functions',
    ])
    const cells = [...row.children].map((cell) => cell.textContent)
    expect(cells).toEqual([
      'node-aThis node',
      'api',
      'Alive',
      'Running',
      '2 of 16 busy',
      '10 sec. ago',
      'billing.chargebilling.refund',
    ])

    const peer = screen.getByRole('row', { name: /node-b/ })
    expect([...peer.children].map((cell) => cell.textContent)).toEqual([
      'node-b',
      '',
      'Suspected',
      'Unknown',
      '500+ busy · Not published',
      'Not tracked',
      'No run filter published',
    ])
  })

  it('meters a server’s busy workers against its max concurrency, and draws none for a server that published none', async () => {
    const capped = node({ identity: 'node-c', maxConcurrency: 14, running: 200, runningCapped: true })
    open({ nodes: [...nodes, capped] }, { path: 'nodes' })

    const meter = within(await screen.findByRole('row', { name: /node-a/ })).getByRole('meter', {
      name: 'Workers of node-a',
    })
    expect(meter.getAttribute('aria-valuenow')).toBe('2')
    expect(meter.getAttribute('aria-valuemax')).toBe('16')
    expect(meter.getAttribute('aria-valuetext')).toBe('2 of 16 busy')

    // A capped count keeps its plus, and a server with no published limit has no scale to draw.
    const busiest = within(screen.getByRole('row', { name: /node-c/ })).getByRole('meter', {
      name: 'Workers of node-c',
    })
    expect(busiest.getAttribute('aria-valuetext')).toBe('200+ of 14 busy')
    expect(within(screen.getByRole('row', { name: /node-b/ })).queryByRole('meter')).toBeNull()
  })

  it('alerts the serving node’s last host exception on the page', async () => {
    open({ nodes }, { path: 'nodes' })

    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toBe(
      "This node's scheduler last failed: System.TimeoutException: The store did not answer",
    )
  })

  it('shows no host-exception alert when the serving node reported none', async () => {
    open({ nodes: [node({ isLocal: true })] }, { path: 'nodes' })

    await screen.findByRole('row', { name: /node-a/ })
    expect(screen.queryByRole('alert')).toBeNull()
  })

  it('shows the serving node’s host exception in its panel, and a peer’s as known only on that node', async () => {
    const actor = user()
    open({ nodes }, { path: 'nodes' })

    await actor.click(await screen.findByRole('row', { name: /node-a/ }))
    const panel = await screen.findByRole('region', { name: 'Server node-a' })
    expect(panel.textContent).toContain('Serves this pageThis node')
    expect(panel.textContent).toContain('System.TimeoutException: The store did not answer')
    expect(within(panel).getByRole('link', { name: 'billing.charge' }).getAttribute('href')).toBe(
      '/jobs/functions/billing.charge',
    )
    expect(within(panel).getByRole('button', { name: 'Stop scheduler' })).toBeTruthy()
    expect(panel.textContent).toContain("Stopping a scheduler lasts until this node's process restarts")

    await actor.click(screen.getByRole('row', { name: /node-b/ }))
    const peer = await screen.findByRole('region', { name: 'Server node-b' })
    expect(within(peer).getByText('Known only on that node')).toBeTruthy()
    expect(peer.textContent).toContain('Node forwarding is not configured.')
    expect(peer.textContent).not.toContain('TimeoutException')
    expect(within(peer).getByRole('button', { name: 'Stop scheduler' }).getAttribute('aria-disabled')).toBe('true')
  })

  it('stops a running scheduler with confirmation and starts a stopped scheduler', async () => {
    const actor = user()
    const live = [node({ identity: 'node-a', isLocal: true, schedulerState: 'Running' })]
    const view = open(
      {
        nodes: live,
        extra: (request) => {
          if (request.path === 'jobs/commands/jobs.stop-scheduler') {
            live[0] = { ...live[0]!, schedulerState: 'Stopped' }
            return { rows: [{ id: 'node-a', outcome: 'done' }] }
          }
          if (request.path === 'jobs/commands/jobs.start-scheduler') {
            live[0] = { ...live[0]!, schedulerState: 'Running' }
            return { rows: [{ id: 'node-a', outcome: 'done' }] }
          }
          return undefined
        },
      },
      { path: 'nodes' },
    )

    await actor.click(await screen.findByRole('row', { name: /node-a/ }))
    const panel = await screen.findByRole('region', { name: 'Server node-a' })

    await actor.click(within(panel).getByRole('button', { name: 'Stop scheduler' }))
    const dialog = await screen.findByRole('alertdialog')
    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'maintenance window')
    await actor.click(within(dialog).getByRole('button', { name: /Stop scheduler/i }))

    await waitFor(() =>
      expect(view.requests.some((request) => request.path === 'jobs/commands/jobs.stop-scheduler')).toBe(true),
    )
    await waitFor(() => expect(within(panel).getByRole('button', { name: 'Start scheduler' })).toBeTruthy())

    await actor.click(within(panel).getByRole('button', { name: 'Start scheduler' }))
    const startDialog = await screen.findByRole('alertdialog')
    await actor.type(within(startDialog).getByRole('textbox', { name: /Reason/ }), 'maintenance complete')
    await actor.click(within(startDialog).getByRole('button', { name: /Start scheduler/i }))

    await waitFor(() =>
      expect(view.requests.some((request) => request.path === 'jobs/commands/jobs.start-scheduler')).toBe(true),
    )
    await waitFor(() => expect(within(panel).getByRole('button', { name: 'Stop scheduler' })).toBeTruthy())
  })

  it('shows a server refusal in place when stopping a scheduler fails', async () => {
    const actor = user()
    open(
      {
        nodes: [node({ identity: 'node-a', isLocal: true, schedulerState: 'Running' })],
        extra: (request) => {
          if (request.path === 'jobs/commands/jobs.stop-scheduler') {
            return { rows: [{ id: 'node-a', outcome: 'failed', reason: 'Node node-a did not answer.' }] }
          }
          return undefined
        },
      },
      { path: 'nodes' },
    )

    await actor.click(await screen.findByRole('row', { name: /node-a/ }))
    const panel = await screen.findByRole('region', { name: 'Server node-a' })

    await actor.click(within(panel).getByRole('button', { name: 'Stop scheduler' }))
    const dialog = await screen.findByRole('alertdialog')
    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'maintenance')
    await actor.click(within(dialog).getByRole('button', { name: /Stop scheduler/i }))

    await screen.findByText(/Node node-a did not answer/)
  })

  it('disables scheduler control for a viewer', async () => {
    const actor = user()
    open(
      { nodes: [node({ identity: 'node-a', isLocal: true, schedulerState: 'Running' })] },
      { path: 'nodes', permissions: { canOperate: false } },
    )

    await actor.click(await screen.findByRole('row', { name: /node-a/ }))
    const panel = await screen.findByRole('region', { name: 'Server node-a' })
    const button = within(panel).getByRole('button', { name: 'Stop scheduler' })
    expect(button.getAttribute('aria-disabled')).toBe('true')
  })

  it('shows fresh servers on a second visit, polls every 15 s while open, and stops polling while paused', async () => {
    const live = [node({ identity: 'node-a', isLocal: true, maxConcurrency: 16, running: 2 })]
    const view = open({ nodes: live }, { path: 'nodes' })
    const reads = () => view.requests.filter((request) => request.path === 'jobs/nodes').length

    expect((await screen.findByRole('row', { name: /node-a/ })).textContent).toContain('2 of 16 busy')

    await act(() => view.navigate('functions'))
    await screen.findByRole('heading', { level: 1, name: 'Functions' })

    live[0] = { ...live[0]!, running: 5 }
    await act(() => view.navigate('nodes'))
    await waitFor(() => expect(screen.getByRole('row', { name: /node-a/ }).textContent).toContain('5 of 16 busy'))

    live[0] = { ...live[0]!, running: 7 }
    await act(() => vi.advanceTimersByTimeAsync(15_000))
    await waitFor(() => expect(screen.getByRole('row', { name: /node-a/ }).textContent).toContain('7 of 16 busy'))

    const beforePause = reads()
    view.stream.setPaused(true)
    await act(() => vi.advanceTimersByTimeAsync(30_000))
    expect(reads()).toBe(beforePause)

    view.stream.setPaused(false)
    await act(() => vi.advanceTimersByTimeAsync(15_000))
    await waitFor(() => expect(reads()).toBeGreaterThan(beforePause))
  })
})
