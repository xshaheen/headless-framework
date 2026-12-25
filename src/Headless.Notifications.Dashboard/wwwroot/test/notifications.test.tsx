import { screen, waitFor, within } from '@testing-library/react'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { acmeFailedSms, acmeSentEmail, globexDeniedEmail, hostUnknownPush, now, open, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

function queryRow(text: RegExp) {
  return screen.queryAllByRole('row').find((row) => text.test(row.textContent ?? '')) ?? null
}

function getRow(text: RegExp) {
  const found = queryRow(text)

  if (!found) {
    throw new Error(`No row matches ${text}`)
  }

  return found
}

function findRow(text: RegExp) {
  return waitFor(() => getRow(text))
}

describe('notifications view', () => {
  const allSends = [acmeSentEmail, acmeFailedSms, hostUnknownPush, globexDeniedEmail]

  it('renders counts and the send list and opens a send detail panel', async () => {
    const actor = user()
    open({ sends: allSends })

    await screen.findByRole('grid')
    expect(screen.getByText('4 sends')).toBeTruthy()
    const pushRow = await findRow(/security\.login/)
    expect(queryRow(/digest\.weekly/)).toBeTruthy()

    await actor.click(pushRow)

    const panel = await screen.findByRole('region', { name: /Notification send security\.login/ })
    expect(within(panel).getByText('Provider request timed out after dispatch started.')).toBeTruthy()
    expect(within(panel).getByText('security_login_push')).toBeTruthy()
    expect(within(panel).getByText('Abandoned')).toBeTruthy()
    expect(within(panel).getByText('security-alerts')).toBeTruthy()
    expect(within(panel).getByText('Yes')).toBeTruthy()
    expect(within(panel).getByText('Read-only.')).toBeTruthy()
  })

  it('filters sends by status chip without dropping counts for the other statuses', async () => {
    const actor = user()
    const mounted = open({ sends: allSends })

    await screen.findByRole('grid')
    const chips = screen.getByRole('group', { name: 'Filter by send status' })

    await actor.click(within(chips).getByRole('button', { name: /Failed/ }))

    await findRow(/user:u-2/)
    expect(queryRow(/security\.login/)).toBeNull()
    expect(within(chips).getByRole('button', { name: /Unknown/ }).textContent).toContain('1')
    expect(mounted.location().search).toContain('sendStatus=Failed')
  })

  it('waits for an exact tenant id before reading under the tenant scope', async () => {
    const actor = user()
    const mounted = open({ sends: allSends })

    await screen.findByRole('grid')
    const initialRequests = mounted.requests.length

    await actor.click(screen.getByRole('button', { name: 'Tenant' }))
    expect(mounted.requests.length).toBe(initialRequests)

    const tenantInput = screen.getByRole('searchbox', { name: 'Tenant id' })
    await actor.type(tenantInput, 'globex{Enter}')

    await findRow(/digest\.weekly/)
    expect(queryRow(/orders\.shipped/)).toBeNull()
    expect(mounted.location().search).toContain('scope=tenant')
    expect(mounted.location().search).toContain('tenant=globex')
  })

  it('filters by event id and clears filters back to the full list', async () => {
    const actor = user()
    open({ sends: allSends })

    await screen.findByRole('grid')
    const eventSearch = screen.getByRole('searchbox', { name: 'Event id' })
    await actor.type(eventSearch, 'no-such-event{Enter}')

    await screen.findByText('No sends match')
    await actor.click(screen.getByRole('button', { name: 'Clear filters' }))

    await findRow(/digest\.weekly/)
  })

  it('loads additional pages through the keyset cursor', async () => {
    const actor = user()
    const mounted = open({ sends: allSends, pageSize: 2 })

    await findRow(/user:u-2/)
    expect(queryRow(/digest\.weekly/)).toBeNull()

    await actor.click(getRow(/user:u-2/))

    await findRow(/digest\.weekly/)
    expect(
      mounted.requests
        .filter((request) => request.path === 'notifications/sends')
        .map((request) => request.query?.after),
    ).toEqual([undefined, '2'])
  })

  it('filters by channel and locale from the More filters form and clears via filter chips', async () => {
    const actor = user()
    const mounted = open({ sends: allSends })

    await screen.findByRole('grid')
    await actor.click(screen.getByRole('button', { name: /More filters/ }))

    await actor.type(screen.getByRole('textbox', { name: 'Channel' }), 'sms')
    await actor.type(screen.getByRole('textbox', { name: 'Locale' }), 'ar-EG')
    await actor.click(screen.getByRole('button', { name: 'Apply filters' }))
    await actor.keyboard('{Escape}')

    await findRow(/user:u-2/)
    expect(queryRow(/security\.login/)).toBeNull()
    expect(mounted.location().search).toContain('channel=sms')
    expect(mounted.location().search).toContain('locale=ar-EG')

    await actor.click(screen.getByRole('button', { name: 'Clear Channel filter' }))
    await actor.click(screen.getByRole('button', { name: 'Clear Locale filter' }))

    await findRow(/security\.login/)
  })

  it('sends no requests when opened directly on tenant scope without a tenant id', async () => {
    const mounted = open({ sends: allSends }, { path: '?scope=tenant' })

    expect(await screen.findByText('Enter a tenant id')).toBeTruthy()
    expect(mounted.requests.filter((request) => request.path.startsWith('notifications/'))).toEqual([])
  })

  it('loads a deep-linked send by id and shows a 404 banner when missing', async () => {
    open({ sends: [acmeSentEmail] }, { path: `?open=${acmeFailedSms.id}` })

    await screen.findByText('No notification send with this id was found.')
  })

  it('shows an error state rather than an empty state when the store is unavailable', async () => {
    open({ failure: { status: 503, message: 'The notification ledger store is unavailable.' } })

    const alerts = await screen.findAllByRole('alert')
    expect(alerts.some((alert) => alert.textContent?.includes('The notification ledger store is unavailable.'))).toBe(
      true,
    )
    expect(screen.queryByText('No notification sends yet')).toBeNull()
  })
})
