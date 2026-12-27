import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { duty, node, nodeChange, now, open, summary, user, type FakeServer } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

const nodes = [
  node({ id: 'orders-api-0@14', role: 'api', isLocal: true, metadata: { 'app.version': '4.2.1' } }),
  node({ id: 'orders-api-1@2', role: 'api', metadata: { 'app.version': '4.2.1' } }),
  node({ id: 'orders-worker-0@7', metadata: { 'app.version': '4.2.1' } }),
  node({ id: 'orders-worker-1@5', state: 'Suspected', metadata: { 'app.version': '4.2.0' } }),
  node({ id: 'orders-worker-2@3', state: 'Dead', lastHeartbeatAt: '2026-11-27T09:58:00Z' }),
]

const fake: FakeServer = {
  nodes,
  agreement: [
    {
      key: 'app.version',
      isUnanimous: false,
      groups: [
        { value: '4.2.1', nodes: ['orders-api-0@14', 'orders-api-1@2', 'orders-worker-0@7'] },
        { value: '4.2.0', nodes: ['orders-worker-1@5'] },
      ],
    },
  ],
  details: {
    'orders-worker-1@5': {
      agreement: [
        {
          key: 'app.version',
          isUnanimous: false,
          value: '4.2.0',
          matches: 1,
          compared: 4,
          groups: [{ value: '4.2.1', nodes: ['orders-api-0@14', 'orders-api-1@2', 'orders-worker-0@7'] }],
        },
        {
          key: 'pod',
          isUnanimous: false,
          value: 'w1',
          matches: 1,
          compared: 3,
          groups: [
            { value: 'a0', nodes: ['orders-api-0@14'] },
            { value: 'a1', nodes: ['orders-api-1@2'] },
          ],
        },
      ],
      events: [
        {
          sequence: 3,
          kind: 'NodeSuspected',
          node: 'orders-worker-1@5',
          observedAt: '2026-11-27T09:59:40Z',
          state: 'Suspected',
          lastHeartbeatAt: '2026-11-27T09:59:20Z',
          isFirstObservation: false,
        },
        {
          sequence: 1,
          kind: 'NodeJoined',
          node: 'orders-worker-1@5',
          observedAt: '2026-11-27T09:50:00Z',
          state: 'Alive',
          lastHeartbeatAt: '2026-11-27T09:50:00Z',
          isFirstObservation: true,
        },
      ],
    },
  },
}

function reads(view: ReturnType<typeof open>, path: string) {
  return view.requests.filter((request) => request.path === path).length
}

describe('cluster duties', () => {
  // The clock advances while a test runs, so these times sit mid-minute, where a slow run reads the same text.
  const holding = duty('jobs.stall-reclaim', [
    { id: 'orders-api-0@14', isHolder: true, lastProgressAt: '2026-11-27T09:57:30Z' },
    { id: 'orders-api-1@2', lastProgressAt: '2026-11-25T10:00:00Z' },
  ])
  const takenOver = duty('messaging.collector', [
    { id: 'orders-api-0@14', lastProgressAt: '2026-11-27T09:55:30Z' },
    { id: 'orders-api-1@2', isHolder: true, lastProgressAt: '2026-11-27T09:50:00Z' },
  ])

  async function dutiesTable() {
    return within(await screen.findByRole('grid', { name: 'Duties' }))
  }

  it('names each duty’s holder and the node that last made progress, and marks one that is not the holder', async () => {
    open({ ...fake, duties: [holding, takenOver] })

    const table = await dutiesTable()
    const steady = table.getByRole('row', { name: /jobs\.stall-reclaim/ })
    expect(within(steady).getAllByRole('link', { name: 'orders-api-0@14' })).toHaveLength(2)
    expect(steady.textContent).toContain('2 min. ago')
    expect(steady.textContent).toContain('On the holder')

    const covered = table.getByRole('row', { name: /messaging\.collector/ })
    expect(
      within(covered)
        .getAllByRole('link')
        .map((link) => link.textContent),
    ).toEqual(['orders-api-1@2', 'orders-api-0@14'])
    expect(covered.textContent).toContain('Not the holder')
    expect(covered.textContent).toContain('4 min. ago')
  })

  it('says no alive node holds a duty only dead nodes declare', async () => {
    open({
      ...fake,
      duties: [
        duty('jobs.reservations', [{ id: 'orders-worker-2@3', state: 'Dead', lastProgressAt: '2026-11-27T09:57:00Z' }]),
      ],
    })

    const row = (await dutiesTable()).getByRole('row', { name: /jobs\.reservations/ })
    expect(row.textContent).toContain('No alive node')
    expect(row.textContent).not.toContain('Not the holder')
  })

  it('opens the node a duty names and keeps the list’s filter', async () => {
    const actor = user()
    const view = open({ ...fake, duties: [takenOver] }, { path: '?state=Suspected' })

    const row = (await dutiesTable()).getByRole('row', { name: /messaging\.collector/ })
    await actor.click(within(row).getByRole('link', { name: 'orders-api-0@14' }))

    expect(await screen.findByRole('region', { name: 'Node orders-api-0@14' })).toBeTruthy()
    expect(reads(view, 'cluster/nodes')).toBeGreaterThan(0)
    expect(view.requests.filter((request) => request.path === 'cluster/nodes').at(-1)?.query?.state).toBe('Suspected')
  })

  it('opens a duty’s holder on Enter, and its last node when no alive one holds it', async () => {
    const actor = user()
    const orphaned = duty('jobs.reservations', [
      { id: 'orders-worker-2@3', state: 'Dead', lastProgressAt: '2026-11-27T09:57:00Z' },
    ])
    open({ ...fake, duties: [orphaned, takenOver] })

    const table = await dutiesTable()
    act(() => table.getByRole('row', { name: /messaging\.collector/ }).focus())
    await actor.keyboard('{Enter}')
    expect(await screen.findByRole('region', { name: 'Node orders-api-1@2' })).toBeTruthy()

    act(() => table.getByRole('row', { name: /jobs\.reservations/ }).focus())
    await actor.keyboard('{Enter}')
    expect(await screen.findByRole('region', { name: 'Node orders-worker-2@3' })).toBeTruthy()
  })

  it('leaves J and K to the node list', async () => {
    const actor = user()
    open({ ...fake, duties: [holding, takenOver] })
    await dutiesTable()

    await actor.keyboard('j')

    const nodes = within(screen.getByRole('grid', { name: 'Nodes' }))
    expect(document.activeElement).toBe(nodes.getAllByRole('row')[1])
  })

  it('lists the open node’s own duties, each as holder or standby with its own progress', async () => {
    const actor = user()
    open({ ...fake, duties: [holding, takenOver] }, { path: '?open=orders-api-1%402' })

    const panel = within(await screen.findByRole('region', { name: 'Node orders-api-1@2' }))
    await actor.click(await panel.findByRole('tab', { name: 'Duties' }))
    const own = within(panel.getByRole('region', { name: 'Declared duties' }))
    expect(own.getAllByRole('term').map((term) => term.textContent)).toEqual([
      'jobs.stall-reclaim',
      'messaging.collector',
    ])
    const [standby, holder] = own.getAllByRole('definition')
    expect(standby!.textContent).toContain('Standby')
    expect(standby!.textContent).toContain('2 days ago')
    expect(holder!.textContent).toContain('Holder')
    expect(holder!.textContent).toContain('10 min. ago')
    expect(panel.getByText(/one that never ran shows a starting age, not a run/)).toBeTruthy()
  })

  it('shows a dead node’s state instead of calling it a standby', async () => {
    const actor = user()
    open(
      {
        ...fake,
        duties: [
          duty('jobs.stall-reclaim', [
            { id: 'orders-api-0@14', isHolder: true, lastProgressAt: '2026-11-27T09:59:48Z' },
            { id: 'orders-worker-2@3', state: 'Dead', lastProgressAt: '2026-11-27T09:57:00Z' },
          ]),
        ],
      },
      { path: '?open=orders-worker-2%403' },
    )

    const panel = within(await screen.findByRole('region', { name: 'Node orders-worker-2@3' }))
    await actor.click(await panel.findByRole('tab', { name: 'Duties' }))
    const value = panel.getByRole('definition')
    expect(value.textContent).toContain('Dead')
    expect(value.textContent).not.toContain('Standby')
  })

  it('leaves the Duties tab out for a node that declares none, and says so when no node does', async () => {
    open(fake, { path: '?open=orders-worker-0%407' })

    const panel = within(await screen.findByRole('region', { name: 'Node orders-worker-0@7' }))
    expect(await screen.findByText('No duties')).toBeTruthy()
    expect(panel.queryByRole('tab', { name: 'Duties' })).toBeNull()
  })

  it('adds no Duties tab for a node that declares none when a refresh fails', async () => {
    let isFailing = false
    const view = open(
      {
        ...fake,
        duties: [holding],
        extra: (request) => {
          if (isFailing && request.path === 'cluster/duties') {
            throw new Error('The membership store did not answer.')
          }

          return undefined
        },
      },
      { path: '?open=orders-worker-0%407' },
    )
    const panel = within(await screen.findByRole('region', { name: 'Node orders-worker-0@7' }))
    await dutiesTable()

    isFailing = true
    act(() => view.stream.push('change', nodeChange('orders-api-1@2')))

    const section = within(screen.getByRole('region', { name: 'Duties' }))
    expect((await section.findByRole('alert')).textContent).toContain('The membership store did not answer.')
    expect(panel.queryByRole('tab', { name: 'Duties' })).toBeNull()
  })

  it('reads the duties again every heartbeat and on a node change, and not while the stream is paused', async () => {
    const view = open({ ...fake, duties: [holding] })
    await dutiesTable()
    const first = reads(view, 'cluster/duties')

    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })
    await waitFor(() => expect(reads(view, 'cluster/duties')).toBe(first + 1))

    act(() => view.stream.push('change', nodeChange('orders-api-1@2')))
    await waitFor(() => expect(reads(view, 'cluster/duties')).toBe(first + 2))

    view.stream.setPaused(true)
    await act(async () => {
      await vi.advanceTimersByTimeAsync(15_000)
    })
    expect(reads(view, 'cluster/duties')).toBe(first + 2)
  })

  it('shows a failed duties read as an error with Retry beside the nodes, not as no duties', async () => {
    open({
      ...fake,
      extra: (request) => {
        if (request.path === 'cluster/duties') {
          throw new Error('The membership store did not answer.')
        }

        return undefined
      },
    })

    const section = within(await screen.findByRole('region', { name: 'Duties' }))
    expect((await section.findByRole('alert')).textContent).toContain('The membership store did not answer.')
    expect(section.getByRole('button', { name: /Retry/ })).toBeTruthy()
    expect(section.queryByText('No duties')).toBeNull()
    expect(await screen.findByRole('row', { name: /orders-worker-0@7/ })).toBeTruthy()
  })
})

describe('cluster nodes', () => {
  it('lists every incarnation with its role, state word, and last heartbeat, and no column the server does not serve', async () => {
    open(fake)

    const grid = await screen.findByRole('grid', { name: 'Nodes' })
    expect(
      within(grid)
        .getAllByRole('columnheader')
        .map((header) => header.textContent),
    ).toEqual(['node', 'role', 'state', 'last heartbeat'])
    expect(within(grid).getAllByRole('row')).toHaveLength(6)
    expect(screen.getByRole('row', { name: /orders-api-0@14/ }).textContent).toContain('This node')
    expect(screen.getByRole('row', { name: /orders-worker-1@5/ }).textContent).toContain('Suspected')
    expect(screen.getByRole('row', { name: /orders-worker-2@3/ }).textContent).toContain('Dead')
    expect(document.body.textContent).not.toMatch(/\bLeft\b/)
    expect(screen.queryByRole('img')).toBeNull()
  })

  it('shows the metadata that differs across the live nodes on the page', async () => {
    open(fake)

    const section = await screen.findByRole('region', { name: 'Metadata agreement' })
    expect(section.textContent).toContain('app.version')
    expect(section.textContent).toContain('4.2.1 on 3 nodes · 4.2.0 on 1 node')
  })

  it('reads only the nodes in the state the URL filters by', async () => {
    const view = open({ ...fake, nodes: nodes.filter((item) => item.state === 'Dead') }, { path: '?state=Dead' })

    await screen.findByRole('row', { name: /orders-worker-2@3/ })
    expect(view.requests.some((request) => request.path === 'cluster/nodes' && request.query?.state === 'Dead')).toBe(
      true,
    )
  })

  it('opens a node with its metadata agreement and its events seen by this node', async () => {
    const actor = user()
    open(fake)

    await actor.click(await screen.findByRole('row', { name: /orders-worker-1@5/ }))
    const panel = await screen.findByRole('region', { name: 'Node orders-worker-1@5' })

    await actor.click(within(panel).getByRole('tab', { name: 'Metadata' }))
    expect(panel.textContent).toContain('differs')
    expect(panel.textContent).toContain('app.version: Matches on 1 of 4 live nodes')
    expect(panel.textContent).toContain('pod: Differs on every node')
    expect(panel.textContent).not.toMatch(/differs pod/)

    await actor.click(within(panel).getByRole('tab', { name: 'Events' }))
    expect(panel.textContent).toContain('Seen by orders-api-0@14, local clock')
    expect(panel.textContent).toContain('Alive (starting state)')
  })

  it('flags a two-node version skew as differing', async () => {
    const actor = user()
    open({
      ...fake,
      details: {
        'orders-api-1@2': {
          agreement: [
            {
              key: 'app.version',
              isUnanimous: false,
              value: '4.2.1',
              matches: 1,
              compared: 2,
              groups: [{ value: '4.2.0', nodes: ['orders-worker-1@5'] }],
            },
          ],
        },
      },
    })

    await actor.click(await screen.findByRole('row', { name: /orders-api-1@2/ }))
    const panel = await screen.findByRole('region', { name: 'Node orders-api-1@2' })
    await actor.click(within(panel).getByRole('tab', { name: 'Metadata' }))
    expect(panel.textContent).toContain('differs app.version: Matches on 1 of 2 live nodes')
  })

  it('explains a node that left the membership store instead of drawing a blank panel', async () => {
    open({ ...fake, goneNodes: ['orders-worker-2@3'] }, { path: '?open=orders-worker-2%403' })

    const panel = await screen.findByRole('region', { name: 'Node orders-worker-2@3' })
    await waitFor(() =>
      expect(within(panel).getByRole('alert').textContent).toContain('This node is no longer in the membership store.'),
    )
  })

  it('reads the nodes and the open panel again on a node change', async () => {
    const view = open(fake, { path: '?open=orders-worker-1%405' })
    await screen.findByRole('region', { name: 'Node orders-worker-1@5' })
    await screen.findByRole('row', { name: /orders-api-1@2/ })
    const list = reads(view, 'cluster/nodes')
    const panel = reads(view, 'cluster/nodes/orders-worker-1%405')

    act(() => view.stream.push('change', nodeChange('orders-worker-1@5')))

    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBe(list + 1))
    await waitFor(() => expect(reads(view, 'cluster/nodes/orders-worker-1%405')).toBe(panel + 1))
  })

  it('reads the nodes again on a stream reset', async () => {
    const view = open(fake)
    await screen.findByRole('grid', { name: 'Nodes' })
    const before = reads(view, 'cluster/nodes')

    act(() => view.stream.push('reset', {}))

    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBe(before + 1))
  })

  it('reads the nodes again every heartbeat so their last heartbeat stays current', async () => {
    const view = open(fake)
    await screen.findByRole('grid', { name: 'Nodes' })
    const before = reads(view, 'cluster/nodes')

    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })

    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBe(before + 1))
  })

  it('pauses heartbeat polling while the stream is paused and resumes when unpaused', async () => {
    const view = open(fake)
    await screen.findByRole('grid', { name: 'Nodes' })
    view.stream.setPaused(true)
    const pausedReads = reads(view, 'cluster/nodes')

    await act(async () => {
      await vi.advanceTimersByTimeAsync(15_000)
    })
    expect(reads(view, 'cluster/nodes')).toBe(pausedReads)

    view.stream.setPaused(false)
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })
    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBeGreaterThan(pausedReads))
  })

  it('refetches nodes when cluster.node is added on a subscribed stream event', async () => {
    const view = open(fake)
    await screen.findByRole('grid', { name: 'Nodes' })
    const before = reads(view, 'cluster/nodes')

    act(() => view.stream.push('subscribed', { topics: ['cluster.node'], added: ['cluster.node'] }))

    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBe(before + 1))
  })

  it('keeps an open node that left the filter in the panel and marks its row', async () => {
    let suspected = true
    const shifting = node({ id: 'orders-worker-1@5', state: 'Suspected' })
    const view = open(
      {
        ...fake,
        extra: (request) =>
          request.path === 'cluster/nodes'
            ? { items: suspected ? [shifting] : [] }
            : request.path === 'cluster/nodes/orders-worker-1%405'
              ? { node: { ...shifting, state: suspected ? 'Suspected' : 'Alive' }, agreement: [], events: [] }
              : undefined,
      },
      { path: '?state=Suspected&open=orders-worker-1%405' },
    )
    await screen.findByRole('row', { name: /orders-worker-1@5/ })

    suspected = false
    act(() => view.stream.push('change', nodeChange('orders-worker-1@5')))

    await waitFor(() =>
      expect(screen.getByRole('row', { name: /orders-worker-1@5/ }).textContent).toContain(
        'No longer matches the filter',
      ),
    )
    expect(screen.getByRole('region', { name: 'Node orders-worker-1@5' })).toBeTruthy()
  })

  it('drops an open node that left the unfiltered list and keeps the gone message in its panel', async () => {
    let present = true
    const leaving = nodes[4]!
    const view = open(
      {
        ...fake,
        extra: (request) =>
          request.path === 'cluster/nodes'
            ? { items: present ? nodes : nodes.slice(0, 4) }
            : request.path === 'cluster/nodes/orders-worker-2%403' && !present
              ? (() => {
                  throw new DashboardApiError(404, 'Not found')
                })()
              : undefined,
      },
      { path: `?open=${encodeURIComponent(leaving.id)}` },
    )
    await screen.findByRole('row', { name: /orders-worker-2@3/ })

    present = false
    act(() => view.stream.push('change', nodeChange(leaving.id)))

    const panel = screen.getByRole('region', { name: 'Node orders-worker-2@3' })
    await waitFor(() => expect(panel.textContent).toContain('This node is no longer in the membership store.'))
    await waitFor(() => expect(screen.queryByRole('row', { name: /orders-worker-2@3/ })).toBeNull())
    expect(document.body.textContent).not.toContain('No longer matches the filter')
  })

  it('drops an open node a filter no longer matches once its detail answers 404', async () => {
    let present = true
    const shifting = node({ id: 'orders-worker-1@5', state: 'Suspected' })
    const view = open(
      {
        ...fake,
        extra: (request) => {
          if (request.path === 'cluster/nodes') {
            return { items: present ? [shifting] : [] }
          }

          if (request.path === 'cluster/nodes/orders-worker-1%405') {
            if (!present) {
              throw new DashboardApiError(404, 'Not found')
            }

            return { node: shifting, agreement: [], events: [] }
          }

          return undefined
        },
      },
      { path: '?state=Suspected&open=orders-worker-1%405' },
    )
    await screen.findByRole('row', { name: /orders-worker-1@5/ })

    present = false
    act(() => view.stream.push('change', nodeChange('orders-worker-1@5')))

    const panel = screen.getByRole('region', { name: 'Node orders-worker-1@5' })
    await waitFor(() => expect(panel.textContent).toContain('This node is no longer in the membership store.'))
    expect(screen.queryByRole('row', { name: /orders-worker-1@5/ })).toBeNull()
  })

  it('shows a failed metadata agreement read as an error with Retry, not as every node agreeing', async () => {
    open({
      ...fake,
      extra: (request) => {
        if (request.path === 'cluster/metadata-agreement') {
          throw new Error('The membership store did not answer.')
        }

        return undefined
      },
    })

    await screen.findByRole('row', { name: /orders-api-1@2/ })
    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toContain('The metadata agreement did not load')
    expect(screen.getByRole('button', { name: /Retry/ })).toBeTruthy()
  })

  it('labels a node that died as Marked dead and only a node that left as Left the snapshot', async () => {
    const actor = user()
    const leaving = (sequence: number, state: 'Dead' | null) => ({
      sequence,
      kind: 'NodeLeft',
      node: 'orders-worker-2@3',
      observedAt: `2026-11-27T09:5${sequence}:00Z`,
      state,
      lastHeartbeatAt: null,
      isFirstObservation: false,
    })
    open(
      { ...fake, details: { 'orders-worker-2@3': { events: [leaving(2, null), leaving(1, 'Dead')] } } },
      { path: '?open=orders-worker-2%403' },
    )

    const panel = await screen.findByRole('region', { name: 'Node orders-worker-2@3' })
    await actor.click(await within(panel).findByRole('tab', { name: 'Events' }))
    const history = within(panel).getByRole('region', { name: 'Membership events' })
    const items = within(history).getAllByRole('listitem')
    expect(items).toHaveLength(2)
    expect(items[0]!.textContent).toContain('Left the snapshot')
    expect(items[0]!.textContent).not.toContain('Marked dead')
    expect(items[1]!.textContent).toContain('Marked dead')
    expect(items[1]!.textContent).not.toContain('Left the snapshot')
  })

  it('shows the open node’s heartbeat from the polled list, not the detail read when it opened', async () => {
    let beat = '2026-11-27T09:59:55Z'
    const steady = node({ id: 'orders-api-1@2' })
    open(
      {
        ...fake,
        extra: (request) =>
          request.path === 'cluster/nodes'
            ? { items: [{ ...steady, lastHeartbeatAt: beat }] }
            : request.path === 'cluster/nodes/orders-api-1%402'
              ? { node: steady, agreement: [], events: [] }
              : undefined,
      },
      { path: '?open=orders-api-1%402' },
    )
    const panel = await screen.findByRole('region', { name: 'Node orders-api-1@2' })
    await waitFor(() => expect(panel.querySelector('time')?.getAttribute('datetime')).toBe('2026-11-27T09:59:55Z'))

    beat = '2026-11-27T10:00:05Z'
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })

    await waitFor(() => expect(panel.querySelector('time')?.getAttribute('datetime')).toBe('2026-11-27T10:00:05Z'))
  })

  it('marks node counts as a lower bound when the checks answered and Coordination did not', async () => {
    open({
      ...fake,
      counts: {
        checks: 2,
        Degraded: 0,
        Unhealthy: 0,
        nodes: { count: 0, unavailable: ['coordination'] },
        Alive: { count: 0, unavailable: ['coordination'] },
        Suspected: { count: 0, unavailable: ['coordination'] },
        Dead: { count: 0, unavailable: ['coordination'] },
      },
    })

    const strip = await screen.findByRole('region', { name: 'Cluster at a glance' })
    await waitFor(() => expect(within(strip).getByRole('link', { name: /Alive/ }).textContent).toContain('0+'))
    expect(within(strip).getByRole('link', { name: /Suspected/ }).textContent).toContain('0+')
    expect(within(strip).getByRole('link', { name: /Dead/ }).textContent).toContain('0+')
  })

  it('says this node is not in the membership store when the snapshot lacks it', async () => {
    open({ ...fake, nodes: nodes.map((item) => ({ ...item, isLocal: false })) })

    expect(await screen.findByText(/This node is not in the membership store/)).toBeTruthy()
    expect(screen.queryByText('This node')).toBeNull()
  })

  it('explains that Coordination is not registered and reads no nodes on a host without it', async () => {
    const view = open({ ...fake, summary: summary({ coordination: null }) })

    expect(await screen.findByText('Coordination is not registered')).toBeTruthy()
    expect(document.body.textContent).toContain('AddHeadlessCoordination')
    expect(screen.queryByRole('grid')).toBeNull()
    expect(reads(view, 'cluster/nodes')).toBe(0)
    expect(reads(view, 'cluster/duties')).toBe(0)
  })

  it('shows a failed first read as an error with Retry, not as an empty list', async () => {
    open({
      ...fake,
      extra: (request) => {
        if (request.path === 'cluster/nodes') {
          throw new Error('The membership store did not answer.')
        }

        return undefined
      },
    })

    expect(await screen.findByRole('alert')).toBeTruthy()
    expect(screen.getByRole('button', { name: /Retry/ })).toBeTruthy()
    expect(screen.queryByText('No nodes')).toBeNull()
  })

  it('reads nodes, duties, agreement, summary, and the open node again when returning to the view', async () => {
    let currentNodes = nodes
    let currentAgreement = fake.agreement!
    let currentDetails = fake.details!
    let currentDuties = [
      duty('jobs.stall-reclaim', [{ id: 'orders-api-0@14', isHolder: true, lastProgressAt: '2026-11-27T09:57:30Z' }]),
    ]
    let currentSummary = summary()

    const view = open(
      {
        get summary() {
          return currentSummary
        },
        get nodes() {
          return currentNodes
        },
        get duties() {
          return currentDuties
        },
        get agreement() {
          return currentAgreement
        },
        get details() {
          return currentDetails
        },
      },
      { path: '?open=orders-worker-1%405' },
    )

    await screen.findByRole('region', { name: 'Node orders-worker-1@5' })
    const summaryBefore = reads(view, 'cluster/summary')
    const nodesBefore = reads(view, 'cluster/nodes')
    const dutiesBefore = reads(view, 'cluster/duties')
    const agreementBefore = reads(view, 'cluster/metadata-agreement')
    const detailBefore = reads(view, 'cluster/nodes/orders-worker-1%405')

    await act(() => view.navigate('health'))
    await screen.findByRole('heading', { name: 'Health checks' })

    currentSummary = summary({ host: 'orders-api-1@2' })
    currentNodes = nodes.map((item) =>
      item.id === 'orders-worker-1@5' ? { ...item, state: 'Alive', metadata: { 'app.version': '4.2.1' } } : item,
    )
    currentDuties = [
      duty('jobs.stall-reclaim', [{ id: 'orders-api-1@2', isHolder: true, lastProgressAt: '2026-11-27T09:59:30Z' }]),
    ]
    currentAgreement = [
      {
        key: 'app.version',
        isUnanimous: true,
        groups: [
          { value: '4.2.1', nodes: ['orders-api-0@14', 'orders-api-1@2', 'orders-worker-0@7', 'orders-worker-1@5'] },
        ],
      },
    ]
    currentDetails = {
      'orders-worker-1@5': {
        agreement: [{ key: 'app.version', isUnanimous: true, value: '4.2.1', matches: 4, compared: 4, groups: [] }],
        events: [],
      },
    }

    await act(() => view.navigate('?open=orders-worker-1%405'))

    await waitFor(() => expect(reads(view, 'cluster/summary')).toBeGreaterThan(summaryBefore))
    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBeGreaterThan(nodesBefore))
    await waitFor(() => expect(reads(view, 'cluster/duties')).toBeGreaterThan(dutiesBefore))
    await waitFor(() => expect(reads(view, 'cluster/metadata-agreement')).toBeGreaterThan(agreementBefore))
    await waitFor(() => expect(reads(view, 'cluster/nodes/orders-worker-1%405')).toBeGreaterThan(detailBefore))
    await waitFor(() => expect(screen.getByRole('row', { name: /orders-worker-1@5/ }).textContent).toContain('Alive'))
  })

  it('refreshes nodes, duties, metadata agreement, summary, and open node details from StaleNotice Refresh', async () => {
    const actor = user()
    const view = open(
      {
        ...fake,
        duties: [
          duty('jobs.stall-reclaim', [
            { id: 'orders-api-0@14', isHolder: true, lastProgressAt: '2026-11-27T09:57:30Z' },
          ]),
        ],
      },
      { path: '?open=orders-worker-1%405' },
    )
    await screen.findByRole('region', { name: 'Node orders-worker-1@5' })

    act(() => view.stream.setStatus('stale'))
    const refresh = await screen.findByRole('button', { name: 'Refresh' })

    const summaryBefore = reads(view, 'cluster/summary')
    const nodesBefore = reads(view, 'cluster/nodes')
    const dutiesBefore = reads(view, 'cluster/duties')
    const agreementBefore = reads(view, 'cluster/metadata-agreement')
    const detailBefore = reads(view, 'cluster/nodes/orders-worker-1%405')

    await actor.click(refresh)

    await waitFor(() => expect(reads(view, 'cluster/nodes')).toBeGreaterThan(nodesBefore))
    await waitFor(() => expect(reads(view, 'cluster/duties')).toBeGreaterThan(dutiesBefore))
    await waitFor(() => expect(reads(view, 'cluster/metadata-agreement')).toBeGreaterThan(agreementBefore))
    await waitFor(() => expect(reads(view, 'cluster/nodes/orders-worker-1%405')).toBeGreaterThan(detailBefore))
    await waitFor(() => expect(reads(view, 'cluster/summary')).toBeGreaterThan(summaryBefore))
  })
})
