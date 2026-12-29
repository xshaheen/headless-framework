import { act, screen, waitFor, within } from '@testing-library/react'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import messaging from '../src/module.ts'
import { circuit, consumer, described, message, now, open, twoNodes, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

describe('messaging dashboard', () => {
  it('reads – for every figure the server has not measured', async () => {
    open({}, { path: '' })

    const strip = await screen.findByRole('region', { name: 'Messaging at a glance' })
    await waitFor(() => expect(within(strip).getAllByText('–').length).toBeGreaterThanOrEqual(2))
  })

  it('shows the sidebar counts in the strip from the shell’s shared counts', async () => {
    const view = open({ counts: { 'received.failed': 12, 'published.failed': 3 } }, { path: '' })

    const strip = await screen.findByRole('region', { name: 'Messaging at a glance' })
    await waitFor(() => expect(within(strip).getByText('12')).toBeTruthy())
    expect(view.client.getQueryData(['shell', 'counts', 'messaging'])).toBeTruthy()
  })

  it('switches node through ?node=, and later reads carry it', async () => {
    const actor = user()
    const view = open({ nodes: twoNodes }, { path: 'received' })

    await actor.click(await screen.findByRole('button', { name: /Node/ }))
    await actor.click(await screen.findByRole('option', { name: 'node-b' }))

    await waitFor(() => expect(new URLSearchParams(view.location().search).get('node')).toBe('node-b'))
    await waitFor(() =>
      expect(
        view.requests.some((request) => request.path === 'messaging/received' && request.query?.node === 'node-b'),
      ).toBe(true),
    )
  })

  it('offers no node switch without forwarding', async () => {
    open({ received: [message('received', 'Failed', { name: 'a.failed' })] }, { path: 'received' })

    await screen.findByRole('row', { name: /a\.failed/ })
    expect(screen.queryByRole('button', { name: /Node/ })).toBeNull()
  })
})

/** The row of a card that carries `text`, so a figure is read beside the name it belongs to. */
function cardRow(card: HTMLElement, text: string) {
  const row = within(card)
    .getAllByRole('listitem')
    .find((item) => item.textContent?.includes(text))

  if (!row) {
    throw new Error(`No row of the card reads "${text}"`)
  }

  return row
}

describe('messaging dashboard health cards', () => {
  it('shows each store’s backlog with its oldest wait, and names a store that did not answer', async () => {
    open(
      {
        backlog: {
          asOf: now.toISOString(),
          stores: [
            {
              store: 'primary',
              publishedPending: 128,
              oldestPublishedSeconds: 42,
              receivedPending: 0,
            },
          ],
          unavailable: ['billing'],
        },
      },
      { path: '' },
    )

    const card = await screen.findByRole('region', { name: 'Backlog' })
    await within(card).findByText('Waiting to be sent')
    const sending = cardRow(card, 'Waiting to be sent')
    expect(within(sending).getByText('128')).toBeTruthy()
    expect(within(sending).getByText(/oldest for 42 sec/)).toBeTruthy()
    // Nothing waits to be handled, so that row has a count and no oldest wait.
    const handling = cardRow(card, 'Waiting to be handled')
    expect(within(handling).getByText('0')).toBeTruthy()
    expect(within(handling).queryByText(/oldest/)).toBeNull()
    // A store that did not answer may hold more, so the card gives no total.
    expect(within(card).getByRole('status').textContent).toContain('Not answering: billing')
    expect(within(card).queryByText(/128 waiting/)).toBeNull()
  })

  it('totals the backlog when every store answered, and leaves an outbox without received rows', async () => {
    open(
      {
        backlog: {
          asOf: now.toISOString(),
          stores: [
            { store: 'primary', publishedPending: 3, oldestPublishedSeconds: 5, receivedPending: 2 },
            { store: 'billing', publishedPending: 4, oldestPublishedSeconds: 90 },
          ],
          unavailable: [],
        },
      },
      { path: '' },
    )

    const card = await screen.findByRole('region', { name: 'Backlog' })
    expect(await within(card).findByText('9 waiting')).toBeTruthy()
    expect(within(card).getAllByText('Waiting to be sent')).toHaveLength(2)
    expect(within(card).getAllByText('Waiting to be handled')).toHaveLength(1)
  })

  it('lists only the circuits that are not closed, each opening its consumer', async () => {
    open(
      {
        circuits: [
          circuit({ state: 'Closed' }),
          circuit({
            id: 'node-a~Orders.ShipConsumer',
            consumer: 'Orders.ShipConsumer',
            state: 'Open',
            consecutiveFailures: 5,
            failureThreshold: 5,
            estimatedRemainingOpenDuration: '00:00:18',
          }),
        ],
      },
      { path: '' },
    )

    const card = await screen.findByRole('region', { name: 'Circuits' })
    const link = await within(card).findByRole('link', { name: 'Orders.ShipConsumer' })
    expect(link.getAttribute('href')).toContain('consumers?open=node-a~Orders.ShipConsumer')
    expect(within(card).getByText('1 open')).toBeTruthy()
    expect(within(card).getByText('Open · 5 of 5 failures')).toBeTruthy()
    expect(within(card).getByText('retries in 18 s')).toBeTruthy()
    expect(within(card).queryByText('Billing.OrderPlacedConsumer')).toBeNull()
  })

  it('says no circuit is open when every one is closed, and counts them', async () => {
    open({ circuits: [circuit({ state: 'Closed' })] }, { path: '' })

    const card = await screen.findByRole('region', { name: 'Circuits' })
    expect(await within(card).findByText('No circuit is open.')).toBeTruthy()
    expect(within(card).getByText('1 closed')).toBeTruthy()
  })

  it('names the broker of each lane and the storage of each outbox', async () => {
    open(
      {
        providers: {
          transports: { bus: 'nats', queue: 'rabbitmq' },
          outboxes: [{ name: 'primary', storage: 'PostgreSql' }],
        },
      },
      { path: '' },
    )

    const card = await screen.findByRole('region', { name: 'Providers' })
    await within(card).findByText('Bus lane')
    expect(within(cardRow(card, 'Bus lane')).getByText('nats')).toBeTruthy()
    expect(within(cardRow(card, 'Queue lane')).getByText('rabbitmq')).toBeTruthy()
    const outbox = cardRow(card, 'Outbox')
    expect(within(outbox).getByText('primary')).toBeTruthy()
    expect(within(outbox).getByText('PostgreSql')).toBeTruthy()
  })

  it('shows Retry on a card whose read failed, never an empty card', async () => {
    open(
      {
        extra: (request) => {
          if (request.path === 'messaging/backlog') {
            throw new DashboardApiError(503, 'The store is down')
          }

          return undefined
        },
      },
      { path: '' },
    )

    const card = await screen.findByRole('region', { name: 'Backlog' })
    expect((await within(card).findByRole('alert')).textContent).toContain('The store is down')
    expect(within(card).getByRole('button', { name: 'Retry' })).toBeTruthy()
  })
})

describe('messaging node persistence', () => {
  const nodeOf = (view: ReturnType<typeof open>) => new URLSearchParams(view.location().search).get('node')

  it('keeps ?node= across a sidebar route and a module command, and the next read carries it', async () => {
    const view = open({ nodes: twoNodes }, { path: 'received?node=node-b' })
    await screen.findByRole('button', { name: /Node/ })

    // The sidebar's route for All published, as the shell links it: no `node`.
    void view.navigate('published')
    await waitFor(() => expect(view.location().pathname).toBe('/messaging/published'))
    await waitFor(() => expect(nodeOf(view)).toBe('node-b'))
    await waitFor(() =>
      expect(
        view.requests.some((request) => request.path === 'messaging/published' && request.query?.node === 'node-b'),
      ).toBe(true),
    )
    expect(
      view.requests.some((request) => request.path === 'messaging/published' && request.query?.node !== 'node-b'),
    ).toBe(false)

    const command = messaging.commands!.find((candidate) => candidate.id === 'messaging.go-received-failed')!
    void command.run({ navigate: (to: string) => void view.navigate(to) } as Parameters<typeof command.run>[0])
    await waitFor(() => expect(view.location().search).toContain('status=Failed'))
    await waitFor(() => expect(nodeOf(view)).toBe('node-b'))
  })

  it('drops the node only on an explicit switch to the local node', async () => {
    const actor = user()
    const view = open({ nodes: twoNodes }, { path: 'received?node=node-b' })

    await actor.click(await screen.findByRole('button', { name: /Node/ }))
    await actor.click(await screen.findByRole('option', { name: 'node-a (this node)' }))
    await waitFor(() => expect(nodeOf(view)).toBeNull())

    void view.navigate('published')
    await waitFor(() => expect(view.location().pathname).toBe('/messaging/published'))
    await screen.findByRole('button', { name: /Node/ })
    expect(nodeOf(view)).toBeNull()
  })
})

describe('messaging attention gaps', () => {
  const answer = (section: Record<string, unknown>) => (request: { path: string }) =>
    request.path === 'needs-you'
      ? { modules: [{ id: 'messaging', displayName: 'Messaging', items: [], ...section }] }
      : undefined
  const lane = {
    id: 'unknown-lane:primary:received',
    title: 'Rows on an unknown lane',
    severity: 'warning',
    count: 3,
    capped: false,
  }

  it('leads a failure group with its consumer and follows it with the count as a fact of its own', async () => {
    const group = {
      id: 'failed:received:v1:9f2c41:Billing.Orders.OrderPlacedConsumer:primary',
      title: '37 messages received by Billing.Orders.OrderPlacedConsumer failed for good',
      severity: 'critical',
      count: 37,
      capped: false,
    }
    open({ extra: answer({ stale: false, items: [group] }) }, { path: '' })

    const card = await screen.findByRole('region', { name: 'Needs attention' })
    // The two parts are separate texts, so a narrow card wraps each whole rather than cutting the sentence mid-way.
    const consumer = await within(card).findByText('Billing.Orders.OrderPlacedConsumer')
    expect(within(card).getByText('37 messages failed for good')).toBeTruthy()
    expect(consumer.closest('a')?.getAttribute('aria-label')).toBe(group.title)
    expect(within(card).getByTitle(group.title)).toBeTruthy()
  })

  it('shows Retry, never the healthy empty message, when Messaging did not answer', async () => {
    open({ extra: answer({ stale: true }) }, { path: '' })

    expect(await screen.findByText('Messaging did not answer, so what needs attention is unknown.')).toBeTruthy()
    expect(screen.getAllByRole('button', { name: 'Retry' }).length).toBeGreaterThan(0)
    expect(screen.queryByText('Nothing in Messaging needs attention.')).toBeNull()
  })

  it.each([
    { gap: { stale: true }, shown: 'Messaging did not answer, so what needs attention is unknown.' },
    {
      gap: { stale: false, unavailable: ['archive'] },
      shown: 'Not answering: archive. Items from these may be missing.',
    },
  ])('asks again when the operator comes back after: $shown', async ({ gap, shown }) => {
    let down = true
    const view = open({ extra: (request) => answer(down ? gap : { stale: false })(request) }, { path: '' })
    expect(await screen.findByText(shown)).toBeTruthy()

    down = false
    await act(() => view.navigate('consumers'))
    await act(() => view.navigate(''))

    expect(await screen.findByText('Nothing in Messaging needs attention.')).toBeTruthy()
  })

  it('shows the items and names the stores that did not answer', async () => {
    open({ extra: answer({ stale: false, unavailable: ['archive'], items: [lane] }) }, { path: 'unknown-lanes' })

    await screen.findByRole('row', { name: /Rows on an unknown lane/ })
    expect(screen.getByText('Not answering: archive. Items from these may be missing.')).toBeTruthy()
  })

  it('never says every row is on a lane when a store did not answer', async () => {
    open({ extra: answer({ stale: false, unavailable: ['archive'] }) }, { path: 'unknown-lanes' })

    expect(await screen.findByText('Not answering: archive. Items from these may be missing.')).toBeTruthy()
    expect(screen.queryByText('Every stored row is on a lane some consumer registers.')).toBeNull()
  })

  it('says every row is on a lane only when every source answered', async () => {
    open({ extra: answer({ stale: false }) }, { path: 'unknown-lanes' })

    expect(await screen.findByText('Every stored row is on a lane some consumer registers.')).toBeTruthy()
  })
})

describe('messaging scheduled deliveries', () => {
  it('names a store that cannot list its scheduled deliveries, and why', async () => {
    open(
      {
        scheduled: {
          store: 'primary',
          supported: false,
          reason: 'it keeps no schedule table',
          items: [],
          totalCount: 0,
        },
      },
      { path: 'scheduled' },
    )

    expect(
      await screen.findByText('The primary store cannot list its scheduled deliveries: it keeps no schedule table'),
    ).toBeTruthy()
  })
})

describe('messaging consumers', () => {
  it('resets a circuit at once, and confirms forcing one open', async () => {
    const actor = user()
    const view = open({ circuits: [circuit()] }, { path: 'consumers' })

    const table = await screen.findByRole('grid', { name: 'Circuit breakers' })
    await actor.click(await within(table).findByRole('button', { name: 'Reset circuit' }))

    expect(await screen.findByText('Reset circuit: 1 done')).toBeTruthy()
    expect(
      view.requests.find((request) => request.path === 'messaging/commands/messaging.reset-circuit')?.body,
    ).toMatchObject({
      ids: ['node-a~Billing.OrderPlacedConsumer'],
    })

    await actor.click(within(table).getByRole('button', { name: 'Force open' }))
    expect(await screen.findByRole('alertdialog', { name: 'Force open' })).toBeTruthy()
  })

  const closed = circuit({
    state: 'Closed',
    consecutiveFailures: 0,
    openedAt: null,
    estimatedRemainingOpenDuration: null,
  })
  const circuitReads = (view: ReturnType<typeof open>) =>
    view.requests.filter((request) => request.path === 'messaging/circuits').length

  function circuitChange(row: typeof closed, version: string, node = '') {
    return {
      module: 'messaging',
      kind: 'circuit',
      id: row.id,
      topic: node ? `messaging.circuit@${node}` : 'messaging.circuit',
      version,
      projection: { ...row },
    }
  }

  it('shows a circuit change from the stream in place, and reads nothing on a timer while every circuit is closed', async () => {
    const view = open({ circuits: [closed] }, { path: 'consumers' })
    const table = await screen.findByRole('grid', { name: 'Circuit breakers' })
    await within(table).findByText('Closed')
    expect(view.stream.topics()).toContain('messaging.circuit')
    const before = circuitReads(view)

    act(() => view.stream.push('change', circuitChange({ ...closed, state: 'HalfOpen', consecutiveFailures: 5 }, '2')))

    expect(await within(table).findByText('Half open')).toBeTruthy()
    expect(within(table).getByText('5 of 5')).toBeTruthy()
    await act(() => vi.advanceTimersByTimeAsync(60_000))
    expect(circuitReads(view)).toBe(before)
  })

  it('watches the circuits of the node it reads', async () => {
    const view = open({ nodes: twoNodes, circuits: [closed] }, { path: 'consumers?node=node-b' })
    await screen.findByRole('grid', { name: 'Circuit breakers' })

    await waitFor(() => expect(view.stream.topics()).toContain('messaging.circuit@node-b'))
    expect(view.stream.topics()).not.toContain('messaging.circuit')
  })

  it('reads the circuits again while one is open, because the time it has left moves with no change', async () => {
    const view = open({ circuits: [circuit()] }, { path: 'consumers' })
    const table = await screen.findByRole('grid', { name: 'Circuit breakers' })
    await within(table).findByText('Open')
    const before = circuitReads(view)

    await act(() => vi.advanceTimersByTimeAsync(5_000))
    await waitFor(() => expect(circuitReads(view)).toBe(before + 1))

    act(() => view.stream.push('change', circuitChange(closed, '2')))
    await within(table).findByText('Closed')
    const settled = circuitReads(view)
    await act(() => vi.advanceTimersByTimeAsync(60_000))
    expect(circuitReads(view)).toBe(settled)
  })

  it('reads the circuits again for a change to a circuit the list does not hold', async () => {
    const view = open({ circuits: [closed] }, { path: 'consumers' })
    const table = await screen.findByRole('grid', { name: 'Circuit breakers' })
    await within(table).findByText('Closed')
    const before = circuitReads(view)

    act(() =>
      view.stream.push(
        'change',
        circuitChange({ ...closed, id: 'node-a~Orders.ShipConsumer', consumer: 'Orders.ShipConsumer' }, '2'),
      ),
    )

    await waitFor(() => expect(circuitReads(view)).toBe(before + 1))
  })

  it('opens a peer consumer on its own node from a scoped Needs You consumer link', async () => {
    const peerConsumer = {
      ...consumer,
      identity: 'Orders.PeerConsumer',
      lane: 'Bus',
    }
    const route = messaging.objectKinds!.consumer!.route('node-b~Orders.PeerConsumer')
    const view = open(
      {
        nodes: twoNodes,
        extra: (request) => {
          if (request.path === 'messaging/consumers') {
            const node = (request.query as Record<string, string> | undefined)?.node

            return { items: node === 'node-b' ? [peerConsumer] : [consumer] }
          }

          return undefined
        },
      },
      { path: route },
    )

    expect(await screen.findByRole('region', { name: 'Consumer Orders.PeerConsumer' })).toBeTruthy()
    expect(
      view.requests.some(
        (request) =>
          request.path === 'messaging/consumers' && (request.query as Record<string, string>).node === 'node-b',
      ),
    ).toBe(true)
  })

  it('keeps Bus and Queue consumers with the same identity apart and wires each lane to its own circuit', async () => {
    const actor = user()
    const busConsumer = { ...consumer, identity: 'Orders.DualConsumer', lane: 'bus' }
    const queueConsumer = { ...consumer, identity: 'Orders.DualConsumer', lane: 'queue' }
    const busCircuit = circuit({
      id: 'node-a~0:Orders.DualConsumer',
      consumer: 'Orders.DualConsumer',
      lane: 'Bus',
    })
    const queueCircuit = circuit({
      id: 'node-a~1:Orders.DualConsumer',
      consumer: 'Orders.DualConsumer',
      lane: 'Queue',
    })
    const view = open(
      { consumers: [busConsumer, queueConsumer], circuits: [busCircuit, queueCircuit] },
      { path: 'consumers' },
    )

    const table = await screen.findByRole('grid', { name: 'Consumers' })
    const dualRows = await within(table).findAllByRole('row', { name: 'Orders.DualConsumer' })
    expect(dualRows).toHaveLength(2)
    const busRow = dualRows.find((row) => within(row).queryByText('bus'))!
    const queueRow = dualRows.find((row) => within(row).queryByText('queue'))!

    await actor.click(busRow)
    const busPanel = await screen.findByRole('region', { name: 'Consumer Orders.DualConsumer' })
    expect(within(busPanel).getByText('bus')).toBeTruthy()
    expect(within(busPanel).queryByText('queue')).toBeNull()

    await actor.click(queueRow)
    const panel = await screen.findByRole('region', { name: 'Consumer Orders.DualConsumer' })
    await waitFor(() => expect(within(panel).getByText('queue')).toBeTruthy())
    expect(within(panel).queryByText('bus')).toBeNull()

    await actor.click(within(panel).getByRole('button', { name: 'Reset circuit' }))
    expect(await screen.findByText('Reset circuit: 1 done')).toBeTruthy()
    expect(
      view.requests.find((request) => request.path === 'messaging/commands/messaging.reset-circuit')?.body,
    ).toMatchObject({ ids: ['node-a~1:Orders.DualConsumer'] })

    await actor.click(within(panel).getByRole('button', { name: 'Force open' }))
    const dialog = await screen.findByRole('alertdialog', { name: 'Force open' })
    await actor.type(within(dialog).getByLabelText(/Reason/), 'testing queue circuit')
    await actor.click(within(dialog).getByRole('button', { name: 'Force open' }))
    await waitFor(() =>
      expect(
        view.requests.find((request) => request.path === 'messaging/commands/messaging.force-open')?.body,
      ).toMatchObject({ ids: ['node-a~1:Orders.DualConsumer'] }),
    )

    const circuitsTable = screen.getByRole('grid', { name: 'Circuit breakers' })
    const links = within(circuitsTable).getAllByRole('link', { name: 'Orders.DualConsumer' })
    expect(links.map((link) => link.getAttribute('href'))).toEqual([
      '/messaging/consumers?open=node-a~0%3AOrders.DualConsumer',
      '/messaging/consumers?open=node-a~1%3AOrders.DualConsumer',
    ])
  })

  it('opens a consumer from row id, circuit id, scoped Needs You id, and bare identity links', async () => {
    const busConsumer = { ...consumer, identity: 'Orders.DualConsumer', lane: 'bus' }
    const queueConsumer = { ...consumer, identity: 'Orders.DualConsumer', lane: 'queue' }
    const busCircuit = circuit({
      id: 'node-a~0:Orders.DualConsumer',
      consumer: 'Orders.DualConsumer',
      lane: 'Bus',
    })
    const queueCircuit = circuit({
      id: 'node-a~1:Orders.DualConsumer',
      consumer: 'Orders.DualConsumer',
      lane: 'Queue',
    })
    const view = open(
      { consumers: [busConsumer, queueConsumer], circuits: [busCircuit, queueCircuit] },
      { path: 'consumers?open=queue%3AOrders.DualConsumer' },
    )

    const assertOpenLane = async (lane: 'bus' | 'queue') => {
      const panel = await screen.findByRole('region', { name: 'Consumer Orders.DualConsumer' })
      await waitFor(() => expect(within(panel).getByText(lane)).toBeTruthy())
    }

    await assertOpenLane('queue')

    await act(() => view.navigate('consumers?open=node-a~1%3AOrders.DualConsumer'))
    await assertOpenLane('queue')

    await act(() => view.navigate('consumers?open=node-a~Orders.DualConsumer'))
    await assertOpenLane('bus')

    await act(() => view.navigate('consumers?open=Orders.DualConsumer'))
    await assertOpenLane('bus')
  })

  it('refetches circuits on node.reset, reloads both consumers and circuits on Refresh, and marks circuits failure in the notice', async () => {
    const actor = user()
    const view = open({ nodes: twoNodes, circuits: [closed] }, { path: 'consumers?node=node-b' })
    await screen.findByRole('grid', { name: 'Circuit breakers' })

    const beforeReset = circuitReads(view)
    act(() => view.stream.push('node.reset', { module: 'messaging', node: 'node-b' }))
    await waitFor(() => expect(circuitReads(view)).toBe(beforeReset + 1))

    act(() => view.stream.push('node.stale', { module: 'messaging', node: 'node-b', stale: true }))
    const refresh = await screen.findByRole('button', { name: 'Refresh' })
    const consumersBefore = view.requests.filter((request) => request.path === 'messaging/consumers').length
    const circuitsBefore = circuitReads(view)

    await actor.click(refresh)
    await waitFor(() =>
      expect(view.requests.filter((request) => request.path === 'messaging/consumers').length).toBeGreaterThan(
        consumersBefore,
      ),
    )
    await waitFor(() => expect(circuitReads(view)).toBeGreaterThan(circuitsBefore))
  })

  it('treats a failed circuits read as a failure in StaleNotice so the stale banner does not duplicate the error', async () => {
    const view = open(
      {
        extra: (request) => {
          if (request.path === 'messaging/circuits') {
            throw new DashboardApiError(500, 'Circuits unavailable')
          }

          return undefined
        },
      },
      { path: 'consumers' },
    )

    expect(await screen.findByText(/Circuits unavailable/)).toBeTruthy()
    act(() => view.stream.push('module.stale', { module: 'messaging', stale: true }))
    await act(() => vi.advanceTimersByTimeAsync(50))

    expect(screen.queryByText('Stale. Live updates stopped, so these consumers may be out of date.')).toBeNull()
  })
})

describe('messaging stale views', () => {
  it('shows Stale at once on a view opened after the module went stale', async () => {
    const view = open({ circuits: [circuit()] }, { path: 'contracts' })
    await screen.findByRole('heading', { name: 'Contracts' })

    view.stream.push('module.stale', { module: 'messaging', stale: true })
    await act(() => view.navigate('consumers'))

    expect(await screen.findByText('Stale. Live updates stopped, so these consumers may be out of date.')).toBeTruthy()
  })

  it('shows Stale at once on a view of a node that went stale before it opened, and not on the local node', async () => {
    const view = open({ nodes: twoNodes }, { path: 'nodes' })
    await screen.findByRole('row', { name: /node-b/ })

    view.stream.push('node.stale', { module: 'messaging', node: 'node-b', stale: true })
    await act(() => view.navigate('scheduled?node=node-b'))

    expect(await screen.findByText('Stale. Live updates stopped, so these deliveries may be out of date.')).toBeTruthy()

    await act(() => view.navigate('scheduled?node=node-a'))
    await waitFor(() => expect(view.location().search).toBe('?node=node-a'))
    expect(screen.queryByText('Stale. Live updates stopped, so these deliveries may be out of date.')).toBeNull()
  })
})

describe('messaging nodes', () => {
  it('reads the nodes again on a stream reset, since no change carries them', async () => {
    const view = open({ nodes: twoNodes }, { path: 'nodes' })
    await screen.findByRole('row', { name: /node-b/ })
    const reads = () => view.requests.filter((request) => request.path === 'messaging/nodes').length
    const before = reads()

    act(() => view.stream.push('reset', {}))

    await waitFor(() => expect(reads()).toBe(before + 1))
  })

  it('cannot read a peer without forwarding', async () => {
    const actor = user()
    open({ nodes: { ...twoNodes, discovery: null } }, { path: 'nodes' })

    await actor.click(await screen.findByRole('row', { name: /node-b/ }))
    const button = within(screen.getByRole('region', { name: 'Node node-b' })).getByRole('button', {
      name: 'Read this node',
    })

    expect(button.getAttribute('aria-disabled')).toBe('true')
    expect(described(button)).toBe('Forwarding is not configured')
  })

  it('reads a peer through ?node= when forwarding is on', async () => {
    const actor = user()
    const view = open({ nodes: twoNodes }, { path: 'nodes' })

    await actor.click(await screen.findByRole('row', { name: /node-b/ }))
    await actor.click(
      within(screen.getByRole('region', { name: 'Node node-b' })).getByRole('button', { name: 'Read this node' }),
    )

    await waitFor(() => expect(new URLSearchParams(view.location().search).get('node')).toBe('node-b'))
  })
})

describe('messaging node subscriptions', () => {
  const cacheInvalidator = {
    ...consumer,
    identity: 'Cache.InvalidatedConsumer',
    delivery: 'every-instance' as const,
    messages: [{ name: 'CacheInvalidated', contractVersion: '1' }],
  }
  const registeredOnly = {
    ...cacheInvalidator,
    identity: 'Search.ReindexConsumer',
    runState: 'registered-not-run-here' as const,
  }

  // Each node answers with its own manifest, so a peer's list is the one read with its `?node=`.
  function perNode(request: { path: string; query?: unknown }) {
    if (request.path !== 'messaging/consumers') {
      return undefined
    }

    const node = (request.query as Record<string, string> | undefined)?.node

    return { items: node === 'node-b' ? [cacheInvalidator, consumer] : [consumer, registeredOnly] }
  }

  it('lists the every-instance subscriptions a peer runs, read on that peer', async () => {
    const actor = user()
    const view = open({ nodes: twoNodes, extra: perNode }, { path: 'nodes' })

    await actor.click(await screen.findByRole('row', { name: /node-b/ }))
    const section = await within(screen.getByRole('region', { name: 'Node node-b' })).findByRole('region', {
      name: 'Every-instance subscriptions',
    })

    expect(within(section).getByRole('link', { name: 'Cache.InvalidatedConsumer' }).getAttribute('href')).toBe(
      '/messaging/consumers?open=default%3ACache.InvalidatedConsumer&node=node-b',
    )
    expect(within(section).getByText(/CacheInvalidated/)).toBeTruthy()
    expect(within(section).queryByText('Billing.OrderPlacedConsumer')).toBeNull()
    expect(
      view.requests.some(
        (request) =>
          request.path === 'messaging/consumers' && (request.query as Record<string, string>).node === 'node-b',
      ),
    ).toBe(true)
  })

  it('leaves out an every-instance consumer the node registers but does not run', async () => {
    const actor = user()
    open({ nodes: twoNodes, extra: perNode }, { path: 'nodes' })

    await actor.click(await screen.findByRole('row', { name: /node-a/ }))
    const section = await within(screen.getByRole('region', { name: 'Node node-a' })).findByRole('region', {
      name: 'Every-instance subscriptions',
    })

    expect(within(section).getByText('This node runs no every-instance subscription')).toBeTruthy()
    expect(within(section).queryByText('Search.ReindexConsumer')).toBeNull()
  })

  it("says a peer's subscriptions cannot be read without forwarding", async () => {
    const actor = user()
    const view = open({ nodes: { ...twoNodes, discovery: null }, extra: perNode }, { path: 'nodes' })

    await actor.click(await screen.findByRole('row', { name: /node-b/ }))

    expect(
      await screen.findByText("Forwarding is not configured, so only this node's subscriptions can be read"),
    ).toBeTruthy()
    expect(
      view.requests.some(
        (request) =>
          request.path === 'messaging/consumers' && (request.query as Record<string, string>).node === 'node-b',
      ),
    ).toBe(false)
  })

  it('shows a failed read as an error, not as no subscriptions', async () => {
    const actor = user()
    open(
      {
        nodes: twoNodes,
        extra: (request) => {
          if (request.path === 'messaging/consumers') {
            throw new DashboardApiError(502, 'node-b did not answer')
          }

          return undefined
        },
      },
      { path: 'nodes' },
    )

    await actor.click(await screen.findByRole('row', { name: /node-b/ }))

    expect(await screen.findByText(/node-b did not answer/)).toBeTruthy()
    expect(screen.queryByText('This node runs no every-instance subscription')).toBeNull()
  })
})

describe('messaging operator log', () => {
  it('says a store keeps no ledger when the server answers 501', async () => {
    open(
      {
        extra: (request) => {
          if (request.path === 'messaging/receipts') {
            throw new DashboardApiError(501, 'Not implemented')
          }

          return undefined
        },
      },
      { path: 'operator-log' },
    )

    expect(await screen.findByText('This store keeps no operator ledger, so no intervention is recorded.')).toBeTruthy()
  })

  it('filters by target through ?targetKind=', async () => {
    const actor = user()
    const view = open({}, { path: 'operator-log' })

    expect(await screen.findByText(/No operator has acted on a stored message yet\./)).toBeTruthy()
    await actor.click(screen.getByRole('button', { name: /Target/ }))
    await actor.click(await screen.findByRole('option', { name: 'Received' }))

    await waitFor(() => expect(new URLSearchParams(view.location().search).get('targetKind')).toBe('Inbox'))
    await waitFor(() =>
      expect(
        view.requests.some((request) => request.path === 'messaging/receipts' && request.query?.targetKind === 'Inbox'),
      ).toBe(true),
    )
  })

  it('names a receipt by the command the operator chose, and by its message id when it has no name', async () => {
    open(
      {
        extra: (request) =>
          request.path === 'messaging/receipts'
            ? {
                items: [
                  {
                    operationId: '0192f3c1-0000-7000-8000-000000000001',
                    targetKind: 'Inbox',
                    operationType: 'ForceReprocess',
                    outcome: 'Applied',
                    actor: 'ops',
                    reason: 'stock service restored',
                    createdAt: '2026-11-08T05:00:00Z',
                    messageId: 'order-8452',
                  },
                ],
              }
            : undefined,
      },
      { path: 'operator-log' },
    )

    expect(await screen.findByText('Re-execute · Received')).toBeTruthy()
    expect(screen.getByText('order-8452')).toBeTruthy()
  })
})

describe('messaging peer store filter', () => {
  const peerNodesEmptyStores = {
    items: [
      { name: 'node-a', isLocal: true, stores: ['primary'] },
      // Real servers leave peer stores empty in GET /nodes; each peer names its outboxes in GET /providers?node=...
      { name: 'node-b', isLocal: false, stores: [], state: 'answering' },
    ],
    discovery: '2 nodes',
  }

  it('populates published Store options from providers on a peer node and enables Select all matching once chosen', async () => {
    const actor = user()
    const peerRow = message('published', 'Failed', {
      id: 'node-b~orders~10',
      store: 'orders',
      name: 'OrderPlaced',
    })
    const view = open(
      {
        nodes: peerNodesEmptyStores,
        published: [peerRow],
        providers: {
          transports: {},
          outboxes: [
            { name: 'primary', storage: 'PostgreSql' },
            { name: 'orders', storage: 'PostgreSql' },
          ],
        },
        extra: (request) => {
          if (request.path === 'messaging/published' && request.query?.store === 'orders') {
            return { items: [peerRow], count: 240, countCapped: false }
          }

          return undefined
        },
      },
      { path: 'published?node=node-b' },
    )

    await screen.findByRole('row', { name: /OrderPlaced/ })
    await actor.click(screen.getByRole('button', { name: /Store/ }))
    await actor.click(await screen.findByRole('option', { name: 'orders' }))

    await waitFor(() => expect(new URLSearchParams(view.location().search).get('store')).toBe('orders'))
    await actor.click(await screen.findByRole('checkbox', { name: 'Select all loaded' }))
    expect(await screen.findByRole('button', { name: /^Select all 240/ })).toBeTruthy()
  })

  it('populates scheduled Store options from providers on a peer node while keeping a store named in the URL', async () => {
    const actor = user()
    open(
      {
        nodes: peerNodesEmptyStores,
        providers: {
          transports: {},
          outboxes: [
            { name: 'primary', storage: 'PostgreSql' },
            { name: 'orders', storage: 'PostgreSql' },
          ],
        },
      },
      { path: 'scheduled?node=node-b&store=legacy' },
    )

    await screen.findByRole('heading', { name: 'Scheduled deliveries' })
    await actor.click(screen.getByRole('button', { name: /Store/ }))
    expect(await screen.findByRole('option', { name: 'orders' })).toBeTruthy()
    expect(screen.getByRole('option', { name: 'primary' })).toBeTruthy()
    expect(screen.getByRole('option', { name: 'legacy' })).toBeTruthy()
  })

  it('does not request providers on the received messages list', async () => {
    const view = open(
      {
        nodes: peerNodesEmptyStores,
        received: [message('received', 'Failed', { id: 'node-b~primary~11', name: 'OrderPlaced' })],
      },
      { path: 'received?node=node-b' },
    )

    await screen.findByRole('row', { name: /OrderPlaced/ })
    expect(view.requests.some((request) => request.path === 'messaging/providers')).toBe(false)
  })
})

describe('messaging fresh views on revisit', () => {
  it('refetches operator log on revisit and sends one request on the first visit', async () => {
    let items = [
      {
        operationId: 'op-1',
        targetKind: 'Inbox',
        operationType: 'Hold',
        outcome: 'Applied',
        actor: 'ops',
        createdAt: '2026-11-08T05:00:00Z',
        messageId: 'order-1',
      },
    ]
    const view = open(
      {
        extra: (request) => (request.path === 'messaging/receipts' ? { items } : undefined),
      },
      { path: 'operator-log' },
    )

    expect(await screen.findByText('order-1')).toBeTruthy()
    expect(view.requests.filter((request) => request.path === 'messaging/receipts')).toHaveLength(1)

    await act(() => view.navigate('contracts'))
    await screen.findByRole('heading', { name: 'Contracts' })

    items = [
      {
        operationId: 'op-2',
        targetKind: 'Inbox',
        operationType: 'Purge',
        outcome: 'Applied',
        actor: 'ops',
        createdAt: '2026-11-08T05:05:00Z',
        messageId: 'order-2',
      },
      ...items,
    ]
    await act(() => view.navigate('operator-log'))
    expect(await screen.findByText('order-2')).toBeTruthy()
  })

  it('refetches scheduled deliveries on revisit and on node.reset, sending one request on the first visit', async () => {
    let items = [
      {
        storageId: 's-1',
        messageId: 'm-1',
        messageName: 'FirstScheduled',
        lane: 'Bus',
        expectedDueAt: '2026-11-08T06:00:00Z',
        status: 'Delayed',
        isLeased: false,
        inlineAttempts: 0,
      },
    ]
    const view = open(
      {
        nodes: twoNodes,
        extra: (request) =>
          request.path === 'messaging/scheduled'
            ? { store: 'primary', supported: true, items, totalCount: items.length }
            : undefined,
      },
      { path: 'scheduled?node=node-b' },
    )

    expect(await screen.findByText('FirstScheduled')).toBeTruthy()
    expect(view.requests.filter((request) => request.path === 'messaging/scheduled')).toHaveLength(1)

    await act(() => view.navigate('contracts?node=node-b'))
    await screen.findByRole('heading', { name: 'Contracts' })

    items = [
      ...items,
      {
        storageId: 's-2',
        messageId: 'm-2',
        messageName: 'SecondScheduled',
        lane: 'Bus',
        expectedDueAt: '2026-11-08T06:10:00Z',
        status: 'Delayed',
        isLeased: false,
        inlineAttempts: 0,
      },
    ]
    await act(() => view.navigate('scheduled?node=node-b'))
    expect(await screen.findByText('SecondScheduled')).toBeTruthy()

    const beforeReset = view.requests.filter((request) => request.path === 'messaging/scheduled').length
    act(() => view.stream.push('node.reset', { module: 'messaging', node: 'node-b' }))
    await waitFor(() =>
      expect(view.requests.filter((request) => request.path === 'messaging/scheduled').length).toBe(beforeReset + 1),
    )
  })

  it('refetches peer status counts on revisit and on node.reset, sending one request per key on the first visit', async () => {
    let succeededCount = 2
    let failedCount = 2
    const statusReads = (view: ReturnType<typeof open>) =>
      view.requests.filter(
        (request) =>
          request.path === 'messaging/received' &&
          request.query?.node === 'node-b' &&
          request.query?.status === 'Succeeded' &&
          request.query?.limit === '1',
      ).length
    const view = open(
      {
        nodes: twoNodes,
        extra: (request) => {
          if (
            (request.path === 'messaging/received' || request.path === 'messaging/published') &&
            request.query?.limit === '1'
          ) {
            const count =
              request.path === 'messaging/received' && request.query?.status === 'Succeeded'
                ? succeededCount
                : request.path === 'messaging/received' && request.query?.status === 'Failed'
                  ? failedCount
                  : request.path === 'messaging/received' && !request.query?.status && !request.query?.retrying
                    ? succeededCount + failedCount
                    : 0

            return { items: [], count, countCapped: false }
          }

          return undefined
        },
      },
      { path: '?node=node-b' },
    )

    const card = await screen.findByRole('region', { name: 'Messages by status' })
    await waitFor(() => expect(within(card).getByText('Succeeded 50%')).toBeTruthy())
    expect(statusReads(view)).toBe(1)

    await act(() => view.navigate('contracts?node=node-b'))
    await screen.findByRole('heading', { name: 'Contracts' })

    succeededCount = 3
    failedCount = 1
    await act(() => view.navigate('?node=node-b'))
    const revisited = await screen.findByRole('region', { name: 'Messages by status' })
    await waitFor(() => expect(within(revisited).getByText('Succeeded 75%')).toBeTruthy())

    const beforeReset = statusReads(view)
    act(() => view.stream.push('node.reset', { module: 'messaging', node: 'node-b' }))
    await waitFor(() => expect(statusReads(view)).toBeGreaterThan(beforeReset))
  })

  it('refetches nodes on revisit to NodesView while sending one nodes request on first visit', async () => {
    let peerState = 'answering'
    const view = open(
      {
        extra: (request) =>
          request.path === 'messaging/nodes'
            ? {
                items: [
                  { name: 'node-a', isLocal: true, stores: ['primary'] },
                  { name: 'node-b', isLocal: false, stores: [], state: peerState },
                ],
                discovery: '2 nodes',
              }
            : undefined,
      },
      { path: 'nodes' },
    )

    const row = await screen.findByRole('row', { name: /node-b/ })
    expect(within(row).getByText('Answering')).toBeTruthy()
    expect(view.requests.filter((request) => request.path === 'messaging/nodes')).toHaveLength(1)

    await act(() => view.navigate('contracts'))
    await screen.findByRole('heading', { name: 'Contracts' })

    peerState = 'not-answering'
    await act(() => view.navigate('nodes'))
    const updatedRow = await screen.findByRole('row', { name: /node-b/ })
    await waitFor(() => expect(within(updatedRow).getByText('Not answering')).toBeTruthy())
  })

  it('clears the remembered peer when pressing Read this node on the local node', async () => {
    const actor = user()
    const view = open({ nodes: twoNodes }, { path: 'received?node=node-b' })
    await screen.findByRole('button', { name: /Node/ })

    await act(() => view.navigate('nodes?node=node-b'))
    await actor.click(await screen.findByRole('row', { name: /node-a/ }))
    const panel = await screen.findByRole('region', { name: 'Node node-a' })
    await actor.click(within(panel).getByRole('button', { name: 'Read this node' }))

    await waitFor(() => expect(new URLSearchParams(view.location().search).get('node')).toBeNull())

    const before = view.requests.length
    await act(() => view.navigate('received'))
    await waitFor(() =>
      expect(view.requests.slice(before).some((request) => request.path === 'messaging/received')).toBe(true),
    )
    expect(new URLSearchParams(view.location().search).get('node')).toBeNull()
    expect(
      view.requests.slice(before).some((request) => request.path === 'messaging/received' && request.query?.node),
    ).toBe(false)
  })

  it('invalidates cached peer providers, consumers, and contracts on node.reset', async () => {
    let deployed = false
    const view = open(
      {
        nodes: twoNodes,
        extra: (request) => {
          if (request.query?.node !== 'node-b') {
            return undefined
          }

          if (request.path === 'messaging/providers') {
            return {
              transports: { bus: 'InMemory' },
              outboxes: deployed
                ? [
                    { name: 'primary', storage: 'InMemory' },
                    { name: 'billing', storage: 'InMemory' },
                  ]
                : [{ name: 'primary', storage: 'InMemory' }],
            }
          }

          if (request.path === 'messaging/consumers') {
            return {
              items: deployed
                ? [
                    {
                      identity: 'Billing.NewConsumer',
                      lane: 'Bus',
                      deliveryMode: 'Competing',
                      messages: ['InvoicePaid'],
                    },
                  ]
                : [
                    {
                      identity: 'Orders.OldConsumer',
                      lane: 'Bus',
                      deliveryMode: 'Competing',
                      messages: ['OrderPlaced'],
                    },
                  ],
            }
          }

          if (request.path === 'messaging/contracts') {
            return {
              items: deployed
                ? [
                    {
                      name: 'InvoicePaid',
                      contractVersion: 'v2',
                      lanes: [{ lane: 'Bus', deliveryMode: 'Competing', rawPayload: false }],
                    },
                  ]
                : [
                    {
                      name: 'OrderPlaced',
                      contractVersion: 'v1',
                      lanes: [{ lane: 'Bus', deliveryMode: 'Competing', rawPayload: false }],
                    },
                  ],
            }
          }

          return undefined
        },
      },
      { path: 'published?node=node-b' },
    )

    await waitFor(() =>
      expect(
        view.requests.some((request) => request.path === 'messaging/providers' && request.query?.node === 'node-b'),
      ).toBe(true),
    )

    await act(() => view.navigate('consumers?node=node-b'))
    expect(await screen.findByText('Orders.OldConsumer')).toBeTruthy()

    await act(() => view.navigate('contracts?node=node-b'))
    expect(await screen.findByText('OrderPlaced')).toBeTruthy()

    await act(() => view.navigate('published?node=node-b'))
    await screen.findByRole('heading', { name: 'All published' })

    const providersBefore = view.requests.filter(
      (request) => request.path === 'messaging/providers' && request.query?.node === 'node-b',
    ).length
    const consumersBefore = view.requests.filter(
      (request) => request.path === 'messaging/consumers' && request.query?.node === 'node-b',
    ).length
    const contractsBefore = view.requests.filter(
      (request) => request.path === 'messaging/contracts' && request.query?.node === 'node-b',
    ).length

    deployed = true
    act(() => view.stream.push('node.reset', { module: 'messaging', node: 'node-b' }))

    await waitFor(() =>
      expect(
        view.requests.filter((request) => request.path === 'messaging/providers' && request.query?.node === 'node-b')
          .length,
      ).toBeGreaterThan(providersBefore),
    )

    await act(() => view.navigate('consumers?node=node-b'))
    expect(await screen.findByText('Billing.NewConsumer')).toBeTruthy()
    expect(
      view.requests.filter((request) => request.path === 'messaging/consumers' && request.query?.node === 'node-b')
        .length,
    ).toBeGreaterThan(consumersBefore)

    await act(() => view.navigate('contracts?node=node-b'))
    expect(await screen.findByText('InvoicePaid')).toBeTruthy()
    expect(
      view.requests.filter((request) => request.path === 'messaging/contracts' && request.query?.node === 'node-b')
        .length,
    ).toBeGreaterThan(contractsBefore)
  })
})
