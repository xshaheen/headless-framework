import { screen, waitFor, within } from '@testing-library/react'
import { DashboardApiError, type ApiRequest } from '@headless/dashboard-sdk/data'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import type { MessageRow } from '../src/messages.ts'
import { message, now, open, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

const location = 'claims/headless-claim-check/a.done/0192f3c17a1b7c3d9e4f0a1b2c3d4e5f'

interface Claimed {
  state?: () => unknown
  payload?: () => unknown
  withheld?: boolean
}

/** Answers the detail of each claimed row with its reference, and its state and body reads as given. */
function claimed(rows: readonly MessageRow[], { state = () => ({ state: 'exists' }), payload, withheld }: Claimed) {
  return (request: ApiRequest) => {
    const detailPath = (candidate: MessageRow) => `messaging/messages/received/${encodeURIComponent(candidate.id)}`
    const row = rows.find(
      (candidate) => request.path === detailPath(candidate) || request.path === `${detailPath(candidate)}/claim-check`,
    )

    if (request.path === 'payload') {
      return payload?.()
    }

    if (!row) {
      return undefined
    }

    if (request.path.endsWith('/claim-check')) {
      return state()
    }

    return {
      row,
      headers: withheld ? {} : { 'headless-msg-id': row.messageId },
      // The stored envelope keeps only the placeholder: the body is in the claim-check store.
      content: withheld ? '' : '{"Headers":{},"Value":null}',
      payloadWithheld: withheld,
      claimCheck: { location, length: 2_621_440 },
    }
  }
}

async function openClaimed(row: MessageRow, options: Claimed) {
  const actor = user()
  const view = open({ received: [row], extra: claimed([row], options) }, { path: 'received' })

  await actor.click(await screen.findByRole('row', { name: /a\.done/ }))
  const panel = screen.getByRole('region', { name: `Message ${row.id}` })

  return { actor, view, panel }
}

function payloadReads(requests: readonly ApiRequest[]) {
  return requests.filter((request) => request.path === 'payload')
}

function stateReads(requests: readonly ApiRequest[]) {
  return requests.filter((request) => request.path.endsWith('/claim-check'))
}

describe('claimed message', () => {
  it('shows where the body is stored and whether the blob exists, and reads the body only when asked', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { actor, view, panel } = await openClaimed(row, {
      payload: () => ({ content: '{"orderId":"QZX-7"}', contentType: 'application/json' }),
    })

    const group = await within(panel).findByRole('region', { name: 'Claim check' })
    expect(within(group).getByText(location)).toBeTruthy()
    expect(group.textContent).toContain('2.5 MB')
    expect(await within(group).findByText('Stored')).toBeTruthy()

    await actor.click(within(panel).getByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    expect(body.textContent).not.toContain('null')
    expect(payloadReads(view.requests)).toHaveLength(0)

    await actor.click(within(body).getByRole('button', { name: 'Show body' }))

    await waitFor(() => expect(body.textContent).toContain('QZX-7'))
    expect(payloadReads(view.requests)[0]?.query).toEqual({ module: 'messaging', kind: 'received', id: row.id })
  })

  it('moves focus to the body region when Show body replaces its button', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { actor, panel } = await openClaimed(row, {
      payload: () => ({ content: '{"orderId":"QZX-7"}', contentType: 'application/json' }),
    })

    await actor.click(within(panel).getByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    within(body).getByRole('button', { name: 'Show body' }).focus()
    await actor.keyboard('{Enter}')

    await waitFor(() => expect(body.textContent).toContain('QZX-7'))
    expect(document.activeElement).toBe(body)
  })

  it('says the blob is gone, with no retry, and marks the overview state missing without asking again', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { actor, view, panel } = await openClaimed(row, {
      payload: () => {
        throw new DashboardApiError(404, 'Not found')
      },
    })
    const group = await within(panel).findByRole('region', { name: 'Claim check' })
    await within(group).findByText('Stored')

    await actor.click(within(panel).getByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    await actor.click(within(body).getByRole('button', { name: 'Show body' }))

    expect(await within(body).findByText('Blob no longer exists')).toBeTruthy()
    expect(within(body).queryByRole('button', { name: /Retry/ })).toBeNull()
    await actor.click(within(panel).getByRole('tab', { name: 'Overview' }))
    expect(
      await within(within(panel).getByRole('region', { name: 'Claim check' })).findByText('Blob no longer exists'),
    ).toBeTruthy()
    expect(stateReads(view.requests)).toHaveLength(1)
  })

  it('asks for the payload permission when the server refuses the body', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { actor, panel } = await openClaimed(row, {
      payload: () => {
        throw new DashboardApiError(403, 'Forbidden')
      },
    })

    await actor.click(await within(panel).findByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    await actor.click(within(body).getByRole('button', { name: 'Show body' }))

    expect(await within(body).findByText('Needs payload permission')).toBeTruthy()
  })

  it('names the size of a body over the response limit instead of showing it', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { actor, panel } = await openClaimed(row, {
      payload: () => ({ content: '', contentType: 'application/vnd.headless.claim-check.too-large' }),
    })

    await actor.click(await within(panel).findByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    await actor.click(within(body).getByRole('button', { name: 'Show body' }))

    expect(await within(body).findByText('Body too large to show')).toBeTruthy()
    expect(body.textContent).toContain('2.5 MB')
  })

  it('offers a retry when the body read fails for another reason, and shows the body once it answers', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    let fail = true
    const { actor, panel } = await openClaimed(row, {
      payload: () => {
        if (fail) {
          throw new DashboardApiError(503, 'Store unavailable')
        }

        return { content: '{"orderId":"QZX-7"}', contentType: 'application/json' }
      },
    })

    await actor.click(await within(panel).findByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    await actor.click(within(body).getByRole('button', { name: 'Show body' }))
    const retry = await within(body).findByRole('button', { name: /Retry/ })
    fail = false
    await actor.click(retry)

    await waitFor(() => expect(body.textContent).toContain('QZX-7'))
  })

  it('offers a retry, and keeps the blob state, when the node cannot read the body now', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    let unavailable = true
    const { actor, panel } = await openClaimed(row, {
      payload: () =>
        unavailable
          ? { content: '', contentType: 'application/vnd.headless.claim-check.unavailable' }
          : { content: '{"orderId":"QZX-7"}', contentType: 'application/json' },
    })
    const group = await within(panel).findByRole('region', { name: 'Claim check' })
    await within(group).findByText('Stored')

    await actor.click(within(panel).getByRole('tab', { name: 'Body' }))
    const body = within(panel).getByRole('region', { name: 'Body' })
    await actor.click(within(body).getByRole('button', { name: 'Show body' }))
    const retry = await within(body).findByRole('button', { name: /Retry/ })
    expect(within(body).queryByText('Blob no longer exists')).toBeNull()
    unavailable = false
    await actor.click(retry)

    await waitFor(() => expect(body.textContent).toContain('QZX-7'))
    await actor.click(within(panel).getByRole('tab', { name: 'Overview' }))
    expect(within(within(panel).getByRole('region', { name: 'Claim check' })).getByText('Stored')).toBeTruthy()
  })

  it('reads could not check when the blob state read fails', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { panel } = await openClaimed(row, {
      state: () => {
        throw new DashboardApiError(500, 'Store unavailable')
      },
    })

    const group = await within(panel).findByRole('region', { name: 'Claim check' })

    expect(await within(group).findByText('Could not check')).toBeTruthy()
  })

  it('reads could not check when the node cannot say whether the blob exists', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { panel } = await openClaimed(row, { state: () => ({ state: 'unknown' }) })

    const group = await within(panel).findByRole('region', { name: 'Claim check' })

    expect(await within(group).findByText('Could not check')).toBeTruthy()
  })

  it('shows the reference to a user without the payload permission, but not the body', async () => {
    const row = message('received', 'Succeeded', { name: 'a.done' })
    const { actor, view, panel } = await openClaimed(row, { withheld: true })

    const group = await within(panel).findByRole('region', { name: 'Claim check' })
    expect(within(group).getByText(location)).toBeTruthy()

    await actor.click(within(panel).getByRole('tab', { name: 'Body' }))

    expect(within(panel).getByText('Needs payload permission')).toBeTruthy()
    expect(within(panel).queryByRole('button', { name: 'Show body' })).toBeNull()
    expect(payloadReads(view.requests)).toHaveLength(0)
  })

  it('keeps a blob state that answers after another row opened on the row that asked for it', async () => {
    const actor = user()
    const first = message('received', 'Succeeded', { name: 'a.done.first' })
    const second = message('received', 'Succeeded', { name: 'a.done.second' })
    let answerFirst: (value: unknown) => void = () => {}
    open(
      {
        received: [first, second],
        extra: (request) => {
          if (request.path === `messaging/messages/received/${encodeURIComponent(first.id)}/claim-check`) {
            return new Promise((resolve) => {
              answerFirst = resolve
            })
          }

          return claimed([first, second], {})(request)
        },
      },
      { path: 'received' },
    )

    await actor.click(await screen.findByRole('row', { name: /a\.done\.first/ }))
    await within(screen.getByRole('region', { name: `Message ${first.id}` })).findByRole('region', {
      name: 'Claim check',
    })
    await actor.click(screen.getByRole('row', { name: /a\.done\.second/ }))
    const secondPanel = await screen.findByRole('region', { name: `Message ${second.id}` })
    const group = await within(secondPanel).findByRole('region', { name: 'Claim check' })
    await within(group).findByText('Stored')
    answerFirst({ state: 'missing' })

    await waitFor(() => expect(within(group).getByText('Stored')).toBeTruthy())
    expect(within(group).queryByText('Blob no longer exists')).toBeNull()
  })

  it('keeps a body that answers after another row opened on the row that asked for it', async () => {
    const actor = user()
    const first = message('received', 'Succeeded', { name: 'a.done.first' })
    const second = message('received', 'Succeeded', { name: 'a.done.second' })
    let answer: (value: unknown) => void = () => {}
    open(
      {
        received: [first, second],
        extra: claimed([first, second], {
          payload: () =>
            new Promise((resolve) => {
              answer = resolve
            }),
        }),
      },
      { path: 'received' },
    )

    await actor.click(await screen.findByRole('row', { name: /a\.done\.first/ }))
    const firstPanel = screen.getByRole('region', { name: `Message ${first.id}` })
    await actor.click(await within(firstPanel).findByRole('tab', { name: 'Body' }))
    await actor.click(within(firstPanel).getByRole('button', { name: 'Show body' }))
    await actor.click(screen.getByRole('row', { name: /a\.done\.second/ }))
    const secondPanel = await screen.findByRole('region', { name: `Message ${second.id}` })
    answer({ content: '{"orderId":"QZX-7"}', contentType: 'application/json' })
    await actor.click(await within(secondPanel).findByRole('tab', { name: 'Body' }))

    const body = within(secondPanel).getByRole('region', { name: 'Body' })
    expect(within(body).getByRole('button', { name: 'Show body' })).toBeTruthy()
    expect(body.textContent).not.toContain('QZX-7')
  })
})
