import { act, screen, waitFor, within } from '@testing-library/react'
import type { ApiRequest } from '@headless/dashboard-sdk/data'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import type { MessageRow } from '../src/messages.ts'
import { change, commands, described, message, now, open, twoNodes, user, type FakeServer } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

function list(fake: FakeServer, path: string, options: Parameters<typeof open>[1] = {}) {
  return open(fake, { path, ...options })
}

describe('messaging lists', () => {
  it('shows each row’s state as mark and label', async () => {
    list(
      {
        received: [
          message('received', 'Failed', { name: 'a.failed' }),
          message('received', 'Failed', { name: 'a.retrying', terminal: false }),
          message('received', 'Succeeded', { name: 'a.done' }),
          message('received', 'Failed', { name: 'a.held', isHeld: true }),
        ],
      },
      'received',
    )

    const expected: [string, string, string][] = [
      ['a.failed', 'Failed', 'hd-tone-fail'],
      ['a.retrying', 'Retrying', 'hd-tone-proc'],
      ['a.done', 'Succeeded', 'hd-tone-ok'],
      ['a.held', 'Held', 'hd-tone-off'],
    ]

    for (const [name, label, tone] of expected) {
      const mark = within(await screen.findByRole('row', { name: new RegExp(name) })).getByText(label)
      expect(mark.className).toContain(tone)
    }
  })

  it('shows the failed received list’s cause chips with the counts the failure groups serve, and a chip filters by its pair', async () => {
    const actor = user()
    const view = list(
      {
        received: [
          message('received', 'Failed'),
          message('received', 'Failed', {
            consumer: 'orders:billing-handler',
            failureFingerprint: 'v1:deserialization',
          }),
        ],
        attention: [
          {
            id: 'failed:received:v1:9f2c41:Billing.OrderPlacedConsumer:primary',
            title: '7 failed',
            severity: 'critical',
            count: 7,
            capped: false,
          },
          {
            id: 'failed:received:v1:deserialization:orders:billing-handler:primary',
            title: '2 failed',
            severity: 'critical',
            count: 2,
            capped: false,
          },
          {
            id: 'failed:published:v1:expired::primary',
            title: '1 failed',
            severity: 'critical',
            count: 1,
            capped: false,
          },
        ],
      },
      'received?status=Failed&terminal=true',
    )

    const chips = await screen.findByRole('group', { name: 'Filter by cause' })
    await waitFor(() => expect(within(chips).getAllByRole('button')).toHaveLength(3))
    expect(within(chips).getByRole('button', { name: /Billing\.OrderPlacedConsumer/ }).textContent).toContain('7')
    expect(within(chips).getByRole('button', { name: /orders:billing-handler/ }).textContent).toContain('2')
    // One consumer can fail several ways, so a chip names its cause too.
    expect(within(chips).getByRole('button', { name: /orders:billing-handler · deserialization/ })).toBeTruthy()

    await actor.click(within(chips).getByRole('button', { name: /orders:billing-handler/ }))

    await waitFor(() => expect(screen.queryByRole('row', { name: /Billing\.OrderPlacedConsumer/ })).toBeNull())
    const params = new URLSearchParams(view.location().search)
    expect([params.get('fingerprint'), params.get('consumer')]).toEqual([
      'v1:deserialization',
      'orders:billing-handler',
    ])
    expect(
      view.requests.some(
        (request) =>
          request.path === 'messaging/received' &&
          request.query?.fingerprint === 'v1:deserialization' &&
          request.query?.consumer === 'orders:billing-handler',
      ),
    ).toBe(true)
  })

  it('reads a failed row by what it failed with, and names a cause chip by that exception type', async () => {
    list(
      {
        received: [
          message('received', 'Failed', {
            name: 'a.timed-out',
            reason: 'System.TimeoutException: The consumer did not acknowledge within 30 s.',
          }),
          // The server could not read this row's stored failure, so its fingerprint stands in.
          message('received', 'Failed', { name: 'a.unread', failureFingerprint: 'v1:deserialization' }),
        ],
        attention: [
          {
            id: 'failed:received:v1:9f2c41:Billing.OrderPlacedConsumer:primary',
            title: '1 failed',
            severity: 'critical',
            count: 1,
            capped: false,
          },
        ],
      },
      'received?status=Failed&terminal=true',
    )

    const timedOut = await screen.findByRole('row', { name: /a\.timed-out/ })
    const reason = within(timedOut).getByTitle('System.TimeoutException: The consumer did not acknowledge within 30 s.')
    expect(reason.textContent).toBe('TimeoutException: The consumer did not acknowledge within 30 s.')
    expect(within(screen.getByRole('row', { name: /a\.unread/ })).getByText('v1:deserialization')).toBeTruthy()

    const chips = await screen.findByRole('group', { name: 'Filter by cause' })
    expect(
      await within(chips).findByRole('button', { name: /Billing\.OrderPlacedConsumer · TimeoutException/ }),
    ).toBeTruthy()
  })

  it('shows no reason on a row that has moved on from its failure', async () => {
    list(
      { received: [message('received', 'Succeeded', { name: 'a.recovered', reason: 'TimeoutException: timed out' })] },
      'received',
    )

    const row = await screen.findByRole('row', { name: /a\.recovered/ })
    expect(within(row).queryByText(/TimeoutException/)).toBeNull()
  })

  it('selects every matching row past the loaded page and confirms it as an Operation on the shown store', async () => {
    const actor = user()
    const failed = [
      message('published', 'Failed', { store: 'orders' }),
      message('published', 'Failed', { store: 'orders' }),
    ]
    const view = list(
      {
        published: failed,
        nodes: { items: [{ name: 'node-a', isLocal: true, stores: ['primary', 'orders'] }], discovery: null },
        extra: (request) => {
          if (request.path === 'messaging/published') {
            // The other store did not answer: the count reads as at least, and the Operation still runs on this one.
            return { items: failed, count: 240, countCapped: false, nextCursor: 'next', unavailable: ['primary'] }
          }

          if (request.path === 'messaging/commands/messaging.re-send/confirm') {
            return {
              operationId: 'op1',
              count: 240,
              confirmation: 'typed',
              sample: [],
              token: 't',
              expiresAt: '',
              chunkSize: 500,
            }
          }

          return undefined
        },
      },
      'published?status=Failed&terminal=true&store=orders',
    )

    await screen.findAllByRole('row', { name: /OrderPlaced/ })
    expect(screen.getByText('Some stores did not answer, so their messages are missing: primary.')).toBeTruthy()
    await actor.click(screen.getByRole('checkbox', { name: 'Select all loaded' }))
    await actor.click(await screen.findByRole('button', { name: /^Select all 240/ }))

    expect(screen.getByText(/^All 240\+? matching failed published messages$/)).toBeTruthy()
    await actor.click(screen.getByRole('button', { name: /^Re-send 240/ }))
    await actor.type(await screen.findByRole('textbox', { name: /Reason/ }), 'broker back')
    await actor.click(screen.getByRole('button', { name: 'Count rows' }))

    await waitFor(() =>
      expect(view.requests.find((request) => request.path.endsWith('/confirm'))?.body).toMatchObject({
        filter: { store: 'orders', status: 'Failed', terminalOnly: true },
        reason: 'broker back',
      }),
    )
  })

  it('says a message opened by a link no longer exists once it is purged', async () => {
    const elsewhere = message('received', 'Succeeded', { name: 'a.elsewhere' })
    const received = [elsewhere]
    const view = list({ received }, `received?status=Failed&terminal=true&open=${elsewhere.id}`)
    const panel = () => screen.getByRole('region', { name: `Message ${elsewhere.id}` })
    await waitFor(() => expect(within(panel()).getAllByText('a.elsewhere').length).toBeGreaterThan(0))

    received.length = 0
    act(() =>
      view.stream.push('change', {
        ...change('received', { ...elsewhere, version: '9223372036854775807' }),
        projection: null,
      }),
    )

    expect(await screen.findByText('This message no longer exists.')).toBeTruthy()
  })

  it('keeps a row open when a live change moves it out of the filter, showing its new state', async () => {
    const actor = user()
    const failed = message('received', 'Failed', { name: 'a.failed' })
    const view = list({ received: [failed] }, 'received?status=Failed&terminal=true')

    await actor.click(await screen.findByRole('row', { name: /a\.failed/ }))
    const panel = screen.getByRole('region', { name: `Message ${failed.id}` })

    view.stream.push(
      'change',
      change('received', { ...failed, status: 'Succeeded', terminal: false, retries: 4, version: '2' }),
    )

    await waitFor(() =>
      expect(
        within(screen.getByRole('region', { name: `Message ${failed.id}` })).getAllByText('Succeeded').length,
      ).toBeGreaterThan(0),
    )
    expect(panel.isConnected || screen.getByRole('region', { name: `Message ${failed.id}` })).toBeTruthy()
    expect(new URLSearchParams(view.location().search).get('open')).toBe(failed.id)
  })

  it('opens a failed message on its exception, lists its headers as a table, and hides the tabs it has nothing for', async () => {
    const actor = user()
    const failed = message('received', 'Failed', { name: 'a.failed' })
    const quiet = message('received', 'Succeeded', { name: 'a.quiet' })
    list(
      {
        received: [failed, quiet],
        extra: (request) =>
          request.path === `messaging/messages/received/${failed.id}`
            ? {
                row: failed,
                headers: { 'headless-msg-id': '01a1c7cb', 'headless-tenant': null },
                content: '{"orderId":7}',
                exceptionInfo: 'TimeoutException: The gateway did not answer.\n   at Billing.Charge()',
              }
            : undefined,
      },
      'received',
    )

    await actor.click(await screen.findByRole('row', { name: /a\.failed/ }))
    const panel = screen.getByRole('region', { name: `Message ${failed.id}` })
    expect(await within(panel).findByRole('tab', { name: 'Exception', selected: true })).toBeTruthy()
    expect(within(panel).getByText('The gateway did not answer.', { exact: false }).closest('pre')?.textContent).toBe(
      'TimeoutException: The gateway did not answer.\n   at Billing.Charge()',
    )
    expect(
      within(panel)
        .getAllByRole('tab')
        .map((tab) => tab.textContent),
    ).toEqual(['Overview', 'Exception', 'Generations', 'Headers', 'Body'])

    await actor.click(within(panel).getByRole('tab', { name: 'Headers' }))
    const table = within(panel).getByRole('table', { name: 'Headers' })
    expect(within(table).getByRole('rowheader', { name: 'headless-msg-id' }).nextElementSibling?.textContent).toBe(
      '01a1c7cb',
    )
    expect(within(table).getByRole('rowheader', { name: 'headless-tenant' }).nextElementSibling?.textContent).toBe(
      'No value',
    )
    expect(within(table).getByRole('button', { name: 'Copy headless-msg-id' })).toBeTruthy()

    // The fake serves the other message with no headers, no body, and no failure.
    await actor.click(screen.getByRole('row', { name: /a\.quiet/ }))
    const other = screen.getByRole('region', { name: `Message ${quiet.id}` })
    await waitFor(() =>
      expect(
        within(other)
          .getAllByRole('tab')
          .map((tab) => tab.textContent),
      ).toEqual(['Overview', 'Generations']),
    )
  })

  it('disables Re-execute for a viewer, with Needs operate permission', async () => {
    const failed = message('received', 'Failed', { name: 'a.failed' })
    list({ received: [failed] }, 'received', { permissions: { canOperate: false } })

    await user().click(await screen.findByRole('row', { name: /a\.failed/ }))
    const panel = screen.getByRole('region', { name: `Message ${failed.id}` })

    for (const name of ['Re-execute', 'Hold', 'Purge']) {
      const button = await within(panel).findByRole('button', { name })
      expect(button.getAttribute('aria-disabled')).toBe('true')
      expect(described(button)).toBe('Needs operate permission')
    }
  })

  it('shows a withheld message’s headers and body as needing payload permission, and keeps its correlation id and trace', async () => {
    const actor = user()
    const failed = message('received', 'Failed', { name: 'a.failed' })
    list(
      {
        received: [failed],
        extra: (request) =>
          request.path === `messaging/messages/received/${failed.id}`
            ? {
                row: failed,
                headers: {},
                content: '',
                correlationId: 'ord-7',
                payloadWithheld: true,
                exceptionInfo: 'TimeoutException: The gateway did not answer.',
              }
            : undefined,
      },
      'received',
      { permissions: { canReadPayload: false } },
    )

    await actor.click(await screen.findByRole('row', { name: /a\.failed/ }))
    const panel = screen.getByRole('region', { name: `Message ${failed.id}` })
    expect(await within(panel).findByRole('tab', { name: 'Exception', selected: true })).toBeTruthy()

    await actor.click(within(panel).getByRole('tab', { name: 'Overview' }))
    const correlation = await within(panel).findByRole('region', { name: 'Correlation' })
    expect(within(correlation).getByText('ord-7')).toBeTruthy()
    expect(within(correlation).getByRole('link', { name: 'Open trace' }).getAttribute('href')).toBe('/trace#ord-7')

    for (const tab of ['Headers', 'Body']) {
      await actor.click(within(panel).getByRole('tab', { name: tab }))
      expect(within(panel).getByText('Needs payload permission')).toBeTruthy()
      expect(within(panel).queryByRole('table', { name: 'Headers' })).toBeNull()
    }
  })

  it('offers no content search to a user who may not read payloads, and keeps the correlation search', async () => {
    const actor = user()
    list({ received: [message('received', 'Failed', { name: 'a.failed' })] }, 'received', {
      permissions: { canReadPayload: false },
    })

    await screen.findByRole('row', { name: /a\.failed/ })
    expect(screen.queryByRole('searchbox', { name: 'Search received message content' })).toBeNull()
    await actor.click(screen.getByRole('button', { name: /More filters/ }))
    expect(await screen.findByRole('searchbox', { name: 'Correlation id' })).toBeTruthy()
  })

  it('shows the server’s reason on an action it refuses', async () => {
    const done = message('received', 'Succeeded', { name: 'a.done' })
    list({ received: [done] }, 'received')

    await user().click(await screen.findByRole('row', { name: /a\.done/ }))
    const button = await within(screen.getByRole('region', { name: `Message ${done.id}` })).findByRole('button', {
      name: 'Re-execute',
    })

    await waitFor(() => expect(described(button)).toBe('Not failed'))
  })

  it('reads another node’s list through node, on that node’s topic', async () => {
    const view = list(
      { nodes: twoNodes, received: [message('received', 'Failed', { name: 'a.failed' })] },
      'received?node=node-b',
    )

    await screen.findByRole('row', { name: /a\.failed/ })
    expect(
      view.requests
        .filter((request) => request.path === 'messaging/received')
        .every((request) => request.query?.node === 'node-b'),
    ).toBe(true)
    expect(view.stream.topics()).toContain('messaging.received@node-b')
  })

  it('offers a consume-only message in the Message filter when the node declares no contracts', async () => {
    list({ contracts: [], received: [message('received', 'Succeeded')] }, 'received')

    await user().click(await screen.findByRole('button', { name: /Message/ }))
    await waitFor(() => expect(screen.getByRole('option', { name: 'OrderPlaced' })).toBeTruthy())
  })
})

describe('messaging answers about a message another list serves later', () => {
  /**
   * A server with one received message that can change between two reads. Its list rows carry no version, as the real
   * server's do not, and every answer is for the message as it is at that read.
   */
  function changingServer() {
    const row = message('received', 'Failed', { name: 'OrderPlaced', version: undefined })
    let current: MessageRow = row
    let exceptionInfo = 'TimeoutException: The gateway did not answer.'

    return {
      row,
      change(changed: Partial<MessageRow>, failure = exceptionInfo) {
        current = { ...row, changedAt: '2026-11-05T09:59:00Z', ...changed }
        exceptionInfo = failure
      },
      extra(request: ApiRequest) {
        switch (request.path) {
          case 'messaging/received':
            return { items: [current], count: 1, countCapped: false }
          case 'messaging/received/generations':
            return { items: [current] }
          case `messaging/messages/received/${row.id}`:
            return { row: current, headers: {}, content: '', exceptionInfo }
          case 'messaging/commands/allowed':
            return {
              objects: [
                {
                  kind: 'received',
                  id: row.id,
                  commands: commands.map(({ id }) =>
                    id === 'messaging.release' && !current.isHeld
                      ? { id, allowed: false, disabledReason: 'Not held' }
                      : { id, allowed: true },
                  ),
                },
              ],
            }
          default:
            return undefined
        }
      },
    }
  }

  const isEnabled = (button: HTMLElement) => button.getAttribute('aria-disabled') !== 'true'

  it('offers Release in the panel on a held message whose actions were read before it was held', async () => {
    const actor = user()
    const server = changingServer()
    const view = list({ extra: server.extra }, 'received?status=Failed&terminal=true')

    await actor.click(await screen.findByRole('row', { name: /OrderPlaced/ }))
    const before = screen.getByRole('region', { name: `Message ${server.row.id}` })
    const hold = await within(before).findByRole('button', { name: 'Hold' })
    await waitFor(() => expect(isEnabled(hold)).toBe(true))

    server.change({ isHeld: true })
    await act(() => view.navigate('received?held=true'))
    await waitFor(() => expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).getByText('Held')).toBeTruthy())
    await actor.click(screen.getByRole('row', { name: /OrderPlaced/ }))

    const after = screen.getByRole('region', { name: `Message ${server.row.id}` })
    const release = await within(after).findByRole('button', { name: 'Release' })
    await waitFor(() => expect(isEnabled(release)).toBe(true))
  })

  it('offers Release on a checked held message whose actions were read before it was held', async () => {
    const actor = user()
    const server = changingServer()
    const view = list({ extra: server.extra }, 'received?status=Failed&terminal=true')

    await screen.findByRole('row', { name: /OrderPlaced/ })
    await actor.click(screen.getByRole('checkbox', { name: 'Select all loaded' }))
    const hold = await screen.findByRole('button', { name: 'Hold' })
    await waitFor(() => expect(isEnabled(hold)).toBe(true))

    server.change({ isHeld: true })
    await act(() => view.navigate('received?held=true'))
    await waitFor(() => expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).getByText('Held')).toBeTruthy())
    await actor.click(screen.getByRole('checkbox', { name: 'Select all loaded' }))

    const release = await screen.findByRole('button', { name: 'Release' })
    await waitFor(() => expect(isEnabled(release)).toBe(true))
  })

  it('reads the failure and the generations again for a message that failed anew', async () => {
    const actor = user()
    const server = changingServer()
    const view = list({ extra: server.extra }, 'received?status=Failed&terminal=true')

    await actor.click(await screen.findByRole('row', { name: /OrderPlaced/ }))
    const before = screen.getByRole('region', { name: `Message ${server.row.id}` })
    expect(await within(before).findByText('The gateway did not answer.', { exact: false })).toBeTruthy()
    await actor.click(within(before).getByRole('tab', { name: 'Generations' }))
    expect(await within(before).findByText(/3 retries/)).toBeTruthy()

    server.change({ retries: 6 }, 'DeclinedException: The card was declined.')
    await act(() => view.navigate('received?name=OrderPlaced'))
    await waitFor(() => expect(view.requests.some(({ query }) => query?.name === 'OrderPlaced')).toBe(true))
    await actor.click(await screen.findByRole('row', { name: /OrderPlaced/ }))

    const after = screen.getByRole('region', { name: `Message ${server.row.id}` })
    expect(await within(after).findByText('The card was declined.', { exact: false })).toBeTruthy()
    await actor.click(within(after).getByRole('tab', { name: 'Generations' }))
    expect(await within(after).findByText(/6 retries/)).toBeTruthy()
  })
})

describe('messaging pending labels on the list page', () => {
  async function runHold(actor: ReturnType<typeof user>, rowId: string) {
    await actor.click(await screen.findByRole('row', { name: /OrderPlaced/ }))
    const panel = await screen.findByRole('region', { name: `Message ${rowId}` })
    const hold = await within(panel).findByRole('button', { name: 'Hold' })
    await waitFor(() => expect(hold.getAttribute('aria-disabled')).not.toBe('true'))
    await actor.click(hold)
    const dialog = await screen.findByRole('alertdialog')
    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'investigating')
    await actor.click(within(dialog).getByRole('button', { name: /^Hold/ }))
  }

  it('does not resurrect a pending label after a stream patch settles it and a refetch drops row.version', async () => {
    const actor = user()
    const base = message('received', 'Failed', { name: 'OrderPlaced', version: undefined })
    let currentRow = { ...base }
    const view = list(
      {
        received: [base],
        extra: (request) =>
          request.method === 'GET' && request.path === 'messaging/received'
            ? { items: [{ ...currentRow }], count: 1, countCapped: false }
            : undefined,
      },
      'received',
    )

    await runHold(actor, base.id)
    const row = await screen.findByRole('row', { name: /OrderPlaced/ })
    await waitFor(() => expect(within(row).getByText('Holding…')).toBeTruthy())

    currentRow = { ...base, isHeld: true }
    act(() => view.stream.push('change', change('received', { ...currentRow, version: '10' })))
    await waitFor(() => expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).getByText('Held')).toBeTruthy())

    // A stream reset forces a full list refetch whose rows carry no version again.
    act(() => view.stream.push('reset', {}))
    await waitFor(() =>
      expect(view.requests.filter((request) => request.path === 'messaging/received').length).toBeGreaterThanOrEqual(2),
    )

    const refetchedRow = screen.getByRole('row', { name: /OrderPlaced/ })
    expect(within(refetchedRow).getByText('Held')).toBeTruthy()
    expect(within(refetchedRow).queryByText('Holding…')).toBeNull()
  })

  it('clears a pending label when a list refetch starts after the command finished without any stream event', async () => {
    const actor = user()
    const base = message('received', 'Failed', { name: 'OrderPlaced', version: undefined })
    let currentRow = { ...base }
    const view = list(
      {
        received: [base],
        extra: (request) =>
          request.method === 'GET' && request.path === 'messaging/received'
            ? { items: [{ ...currentRow }], count: 1, countCapped: false }
            : undefined,
      },
      'received',
    )

    await runHold(actor, base.id)
    const row = await screen.findByRole('row', { name: /OrderPlaced/ })
    await waitFor(() => expect(within(row).getByText('Holding…')).toBeTruthy())

    currentRow = { ...base, isHeld: true }
    act(() => view.stream.push('module.stale', { module: 'messaging', stale: true }))
    await actor.click(await screen.findByRole('button', { name: 'Refresh' }))

    await waitFor(() => expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).getByText('Held')).toBeTruthy())
    expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).queryByText('Holding…')).toBeNull()
  })

  it('keeps the pending label when an older list fetch started before the command finished resolves afterward', async () => {
    const actor = user()
    const base = message('received', 'Failed', { name: 'OrderPlaced', version: undefined })
    let listReads = 0
    let resolveInFlight: ((value: unknown) => void) | undefined
    const view = list(
      {
        received: [base],
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'messaging/received') {
            listReads += 1

            if (listReads === 2) {
              return new Promise((resolve) => {
                resolveInFlight = resolve
              })
            }

            return { items: [{ ...base }], count: 1, countCapped: false }
          }

          return undefined
        },
      },
      'received',
    )

    await screen.findByRole('row', { name: /OrderPlaced/ })
    // Start a list refetch before the Hold command finishes.
    act(() => view.stream.push('reset', {}))
    await waitFor(() => expect(listReads).toBe(2))

    await runHold(actor, base.id)
    await waitFor(() =>
      expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).getByText('Holding…')).toBeTruthy(),
    )

    // Now the older refetch resolves with the pre-command row; it must not clear the pending label.
    await act(async () => {
      resolveInFlight?.({ items: [{ ...base }], count: 1, countCapped: false })
      await Promise.resolve()
    })

    expect(within(screen.getByRole('row', { name: /OrderPlaced/ })).getByText('Holding…')).toBeTruthy()
  })

  it('does not resurrect a pending label on a looked-up message outside the loaded list after a change and reset', async () => {
    const actor = user()
    const lookedUp = message('received', 'Failed', { name: 'LookedUpOrder', version: undefined })
    let currentRow = { ...lookedUp }
    const detailPath = `messaging/messages/received/${lookedUp.id}`
    const view = list(
      {
        received: [],
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'messaging/received') {
            return { items: [], count: 0, countCapped: false }
          }

          if (request.method === 'GET' && request.path === detailPath) {
            return { row: { ...currentRow }, headers: {}, content: '' }
          }

          return undefined
        },
      },
      `received?open=${encodeURIComponent(lookedUp.id)}`,
    )

    const hold = await screen.findByRole('button', { name: 'Hold' })
    const panel = screen.getByRole('region', { name: `Message ${lookedUp.id}` })
    await waitFor(() => expect(hold.getAttribute('aria-disabled')).not.toBe('true'))
    await actor.click(hold)
    const dialog = await screen.findByRole('alertdialog')
    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'investigating')
    await actor.click(within(dialog).getByRole('button', { name: /^Hold/ }))

    await waitFor(() => expect(within(panel).getByText('Holding…')).toBeTruthy())

    currentRow = { ...lookedUp, isHeld: true }
    act(() => view.stream.push('change', change('received', { ...currentRow, version: '10' })))
    await waitFor(() => expect(within(panel).queryByText('Holding…')).toBeNull())

    const detailReadsBefore = view.requests.filter(
      (request) => request.method === 'GET' && request.path === detailPath,
    ).length
    act(() => view.stream.push('reset', {}))
    await waitFor(() =>
      expect(
        view.requests.filter((request) => request.method === 'GET' && request.path === detailPath).length,
      ).toBeGreaterThan(detailReadsBefore),
    )

    expect(within(panel).queryByText('Holding…')).toBeNull()
    expect(within(panel).getAllByText('Held').length).toBeGreaterThan(0)
  })
})
