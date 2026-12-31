import { act, screen, waitFor, within } from '@testing-library/react'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ParkedKey } from '../src/views/parked.tsx'
import { consumer, described, message, now, open, twoNodes, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

function parkedKey(overrides: Partial<ParkedKey> = {}): ParkedKey {
  return {
    id: 'node-a~primary~p-1',
    messageId: 'm-p-1',
    name: 'OrderPlaced',
    consumer: 'Billing.OrderPlacedConsumer',
    lane: 'Bus',
    status: 'Failed',
    failedAt: '2026-11-05T09:40:00Z',
    parkedMessages: 7,
    ...overrides,
  }
}

const listOf = (items: ParkedKey[], totalCount = items.length) => ({
  store: 'primary',
  supported: true,
  items,
  totalCount,
})

const reads = (view: ReturnType<typeof open>) =>
  view.requests.filter((request) => request.path === 'messaging/received/parked')

const runs = (view: ReturnType<typeof open>, name: string) =>
  view.requests.filter((request) => request.path === `messaging/commands/messaging.${name}`)

describe('messaging parked keys', () => {
  it('lists each key by its failed message, with how many messages wait behind it', async () => {
    open({ parked: listOf([parkedKey()]) }, { path: 'parked' })

    const row = await screen.findByRole('row', { name: /OrderPlaced/ })
    expect(within(row).getByText('Billing.OrderPlacedConsumer')).toBeTruthy()
    expect(within(row).getByText('7')).toBeTruthy()
    expect(within(row).getByRole('link', { name: 'OrderPlaced' }).getAttribute('href')).toContain(
      `received?open=${encodeURIComponent('node-a~primary~p-1')}`,
    )
  })

  it('says nothing waits when no key is parked', async () => {
    open({}, { path: 'parked' })

    expect(await screen.findByText('No parked keys')).toBeTruthy()
  })

  it('names a store that cannot list its parked keys, and why', async () => {
    open({ parked: { ...listOf([]), supported: false, reason: 'it keeps no inbox' } }, { path: 'parked' })

    expect(await screen.findByText('The primary store cannot list its parked keys: it keeps no inbox')).toBeTruthy()
  })

  it('says the read failed, and offers it again', async () => {
    open(
      {
        extra: (request) => {
          if (request.path === 'messaging/received/parked') {
            throw new DashboardApiError(500, 'The store did not answer')
          }

          return undefined
        },
      },
      { path: 'parked' },
    )

    expect(await screen.findByText(/The store did not answer/)).toBeTruthy()
    expect(screen.queryByText('No parked keys')).toBeNull()
  })

  it('discards after a confirmation that says later messages run without it, then reads the list again', async () => {
    const actor = user()
    const view = open({ parked: listOf([parkedKey()]) }, { path: 'parked' })
    const row = await screen.findByRole('row', { name: /OrderPlaced/ })
    const before = reads(view).length

    await actor.click(await within(row).findByRole('button', { name: 'Discard' }))
    const dialog = await screen.findByRole('alertdialog', { name: /Discard/ })
    expect(within(dialog).getByText('Later messages of the key will run without this one.')).toBeTruthy()
    expect(runs(view, 'discard')).toHaveLength(0)

    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'bad payload')
    await actor.click(within(dialog).getByRole('button', { name: /Discard/ }))

    await waitFor(() => expect(runs(view, 'discard')[0]?.body).toMatchObject({ ids: ['node-a~primary~p-1'] }))
    await waitFor(() => expect(reads(view).length).toBeGreaterThan(before))
  })

  it('re-executes the failed message from its row', async () => {
    const actor = user()
    const view = open({ parked: listOf([parkedKey()]) }, { path: 'parked' })
    const row = await screen.findByRole('row', { name: /OrderPlaced/ })

    await actor.click(await within(row).findByRole('button', { name: 'Re-execute' }))
    const dialog = await screen.findByRole('alertdialog', { name: /Re-execute/ })
    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'handler fixed')
    await actor.click(within(dialog).getByRole('button', { name: /Re-execute/ }))

    await waitFor(() => expect(runs(view, 're-execute')[0]?.body).toMatchObject({ ids: ['node-a~primary~p-1'] }))
  })

  it('pages, and filters by consumer from the first page', async () => {
    const actor = user()
    const view = open(
      { parked: listOf([parkedKey()], 45), consumers: [{ ...consumer, sequential: true, keyFailure: 'park' }] },
      { path: 'parked?page=2' },
    )

    expect(await screen.findByText('Page 2 of 3')).toBeTruthy()
    await actor.click(screen.getByRole('button', { name: 'Next' }))
    await waitFor(() => expect(reads(view).at(-1)?.query).toMatchObject({ page: '3' }))

    await actor.click(screen.getByRole('button', { name: /Consumer/ }))
    await actor.click(await screen.findByRole('option', { name: 'Billing.OrderPlacedConsumer' }))
    await waitFor(() =>
      expect(reads(view).at(-1)?.query).toMatchObject({ page: '1', consumer: 'Billing.OrderPlacedConsumer' }),
    )
  })

  it('goes back to the last page that has keys when the open one runs empty', async () => {
    const view = open(
      {
        extra: (request) =>
          request.path === 'messaging/received/parked'
            ? listOf(request.query?.page === '1' ? [parkedKey()] : [], 20)
            : undefined,
      },
      { path: 'parked?page=2' },
    )

    expect(await screen.findByRole('row', { name: /OrderPlaced/ })).toBeTruthy()
    expect(reads(view).at(-1)?.query).toMatchObject({ page: '1' })
  })

  it('shows a key that parks while the view is open', async () => {
    let items: ParkedKey[] = []
    open(
      { extra: (request) => (request.path === 'messaging/received/parked' ? listOf(items) : undefined) },
      { path: 'parked' },
    )
    expect(await screen.findByText('No parked keys')).toBeTruthy()

    items = [parkedKey()]
    await act(() => vi.advanceTimersByTimeAsync(15_000))

    expect(await screen.findByRole('row', { name: /OrderPlaced/ })).toBeTruthy()
  })

  it('follows the selected remote node, and says so when its updates stop', async () => {
    const view = open({ nodes: twoNodes, parked: listOf([parkedKey()]) }, { path: 'parked?node=node-b' })
    await screen.findByRole('row', { name: /OrderPlaced/ })
    expect(reads(view).at(-1)?.query).toMatchObject({ node: 'node-b' })
    expect(view.stream.topics()).toContain('messaging.received@node-b')

    act(() => view.stream.push('node.stale', { module: 'messaging', node: 'node-b', stale: true }))

    expect(await screen.findByText('Stale. Live updates stopped, so these keys may be out of date.')).toBeTruthy()
  })

  it('says a replay lost its consumer instead of calling it failed', async () => {
    open({ parked: listOf([parkedKey({ status: 'Scheduled', failedAt: null })]) }, { path: 'parked' })

    const row = await screen.findByRole('row', { name: /OrderPlaced/ })
    expect(within(row).getByText('Replay lost its consumer')).toBeTruthy()
    expect(within(row).queryByText('Failed')).toBeNull()
  })

  it('disables both actions for a viewer', async () => {
    open({ parked: listOf([parkedKey()]) }, { path: 'parked', permissions: { canOperate: false } })
    const row = await screen.findByRole('row', { name: /OrderPlaced/ })

    for (const name of ['Re-execute', 'Discard']) {
      const button = await within(row).findByRole('button', { name })
      expect(button.getAttribute('aria-disabled')).toBe('true')
      expect(described(button)).toBe('Needs operate permission')
    }
  })
})

describe('messaging parked message detail', () => {
  it('offers Discard and refuses Purge with a reason on a message that parks its key', async () => {
    const row = message('received', 'Failed', { name: 'a.parked', parksKey: true })
    open({ received: [row] }, { path: 'received' })

    await user().click(await screen.findByRole('row', { name: /a\.parked/ }))
    const panel = screen.getByRole('region', { name: `Message ${row.id}` })

    expect((await within(panel).findByRole('button', { name: 'Discard' })).getAttribute('aria-disabled')).not.toBe(
      'true',
    )
    await waitFor(() =>
      expect(described(within(panel).getByRole('button', { name: 'Purge' }))).toBe(
        'Parks its key — re-execute or discard it first',
      ),
    )
  })

  it('offers no Discard on a failed message that parks no key', async () => {
    const row = message('received', 'Failed', { name: 'a.failed', parksKey: false })
    open({ received: [row] }, { path: 'received' })

    await user().click(await screen.findByRole('row', { name: /a\.failed/ }))
    const panel = screen.getByRole('region', { name: `Message ${row.id}` })

    expect(await within(panel).findByRole('button', { name: 'Re-execute' })).toBeTruthy()
    expect(within(panel).queryByRole('button', { name: 'Discard' })).toBeNull()
  })
})

describe('messaging consumer that parks its keys', () => {
  it.each([
    ['park', true],
    [undefined, false],
  ])('with keyFailure %s, says so and links to its parked keys: %s', async (keyFailure, isShown) => {
    open({ consumers: [{ ...consumer, sequential: true, keyFailure }] }, { path: 'consumers' })

    await user().click(await screen.findByRole('row', { name: /Billing\.OrderPlacedConsumer/ }))
    const panel = await screen.findByRole('region', { name: `Consumer ${consumer.identity}` })
    await within(panel).findByText('Ordering')

    const link = within(panel).queryByRole('link', { name: 'Parks the key' })
    expect(link?.getAttribute('href') ?? null).toBe(
      isShown ? `/messaging/parked?consumer=${encodeURIComponent(consumer.identity)}` : null,
    )
  })
})
