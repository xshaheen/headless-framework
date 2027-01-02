import { act, screen, waitFor, within } from '@testing-library/react'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  acmeCancelledEmail,
  acmeFailedSms,
  acmeSentEmail,
  globexDeniedEmail,
  hostUnknownPush,
  now,
  open,
  user,
} from './fake-server.ts'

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

  it('filters to cancelled sends and shows when the cancelled send was due', async () => {
    const actor = user()
    const mounted = open({ sends: [...allSends, acmeCancelledEmail] })

    await screen.findByRole('grid')
    const chip = within(screen.getByRole('group', { name: 'Filter by send status' })).getByRole('button', {
      name: /Cancelled/,
    })
    await waitFor(() => expect(chip.textContent).toContain('1'))
    await actor.click(chip)

    const row = await findRow(/cart\.reminder/)
    await waitFor(() => expect(queryRow(/digest\.weekly/)).toBeNull())
    expect(mounted.location().search).toContain('sendStatus=Cancelled')

    await actor.click(row)

    const panel = await screen.findByRole('region', { name: /Notification send cart\.reminder/ })
    const due = within(panel).getByText('Due').parentElement
    expect(due?.querySelector('time')?.getAttribute('datetime')).toBe('2026-11-30T09:00:00Z')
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

  it('does not resurrect an abandoned Tenant scope choice after opening and closing a detail panel', async () => {
    const actor = user()
    open({ sends: allSends }, { path: '?scope=host' })
    await findRow(/security\.login/)

    const scopeGroup = within(screen.getByRole('group', { name: 'Scope' }))
    await actor.click(scopeGroup.getByRole('button', { name: 'Tenant' }))
    expect(screen.getByRole('searchbox', { name: 'Tenant id' })).toBeTruthy()

    await actor.click(getRow(/security\.login/))
    const panel = await screen.findByRole('region', { name: /Notification send security\.login/ })
    await waitFor(() => expect(screen.queryByRole('searchbox', { name: 'Tenant id' })).toBeNull())

    await actor.click(within(panel).getByRole('button', { name: 'Close details' }))

    await waitFor(() => expect(screen.queryByRole('region', { name: /Notification send security\.login/ })).toBeNull())
    expect(screen.queryByRole('searchbox', { name: 'Tenant id' })).toBeNull()
    expect(scopeGroup.getByRole('button', { name: 'Host' }).getAttribute('aria-pressed')).toBe('true')
  })

  it('does not resurrect an abandoned Tenant scope choice after following a stat card link and going back', async () => {
    const actor = user()
    const mounted = open({ sends: allSends }, { path: '?scope=host' })
    await findRow(/security\.login/)

    const scopeGroup = within(screen.getByRole('group', { name: 'Scope' }))
    await actor.click(scopeGroup.getByRole('button', { name: 'Tenant' }))
    expect(screen.getByRole('searchbox', { name: 'Tenant id' })).toBeTruthy()

    const unknownLink = within(screen.getByRole('region', { name: 'Notifications at a glance' })).getByRole('link', {
      name: /^Unknown/,
    })
    await actor.click(unknownLink)
    await waitFor(() => expect(mounted.location().search).toContain('sendStatus=Unknown'))
    expect(screen.queryByRole('searchbox', { name: 'Tenant id' })).toBeNull()

    await act(() => mounted.go(-1))
    await waitFor(() => expect(mounted.location().search).toBe('?scope=host'))
    expect(screen.queryByRole('searchbox', { name: 'Tenant id' })).toBeNull()
    expect(scopeGroup.getByRole('button', { name: 'Host' }).getAttribute('aria-pressed')).toBe('true')
  })

  it('does not resurrect an abandoned Tenant scope choice from the default scope after going back', async () => {
    const actor = user()
    const mounted = open({ sends: allSends })
    await findRow(/security\.login/)

    const scopeGroup = within(screen.getByRole('group', { name: 'Scope' }))
    await actor.click(scopeGroup.getByRole('button', { name: 'Tenant' }))
    expect(screen.getByRole('searchbox', { name: 'Tenant id' })).toBeTruthy()

    const failedLink = within(screen.getByRole('region', { name: 'Notifications at a glance' })).getByRole('link', {
      name: /^Failed/,
    })
    await actor.click(failedLink)
    await waitFor(() => expect(mounted.location().search).toContain('sendStatus=Failed'))
    expect(screen.queryByRole('searchbox', { name: 'Tenant id' })).toBeNull()

    await act(() => mounted.go(-1))
    await waitFor(() => expect(mounted.location().search).toBe(''))
    expect(screen.queryByRole('searchbox', { name: 'Tenant id' })).toBeNull()
    expect(scopeGroup.getByRole('button', { name: 'All' }).getAttribute('aria-pressed')).toBe('true')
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

  it('filters by reference from the More filters form and clears both halves with one chip', async () => {
    const actor = user()
    const mounted = open({ sends: allSends })

    await screen.findByRole('grid')
    await actor.click(screen.getByRole('button', { name: /More filters/ }))
    await actor.type(screen.getByRole('textbox', { name: 'Reference id' }), '42')
    await actor.click(screen.getByRole('button', { name: 'Apply filters' }))

    expect(await screen.findByText('Enter the kind of the reference too.')).toBeTruthy()
    expect(mounted.location().search).toBe('')

    await actor.type(screen.getByRole('textbox', { name: 'Reference kind' }), 'receipt')
    await actor.click(screen.getByRole('button', { name: 'Apply filters' }))
    await actor.keyboard('{Escape}')

    await findRow(/user:u-2/)
    await waitFor(() => expect(queryRow(/security\.login/)).toBeNull())
    expect(mounted.location().search).toBe('?referenceKind=receipt&referenceId=42')

    await actor.click(screen.getByRole('button', { name: 'Clear Reference filter' }))

    await findRow(/security\.login/)
    expect(mounted.location().search).toBe('')
  })

  it('shows the provider code and the reference of a failed send', async () => {
    const actor = user()
    open({ sends: [{ ...acmeFailedSms, deliveryFailureCode: '30005' }] })

    await actor.click(await findRow(/user:u-2/))

    const panel = await screen.findByRole('region', { name: /Notification send orders\.shipped/ })
    expect(within(panel).getByText('21211')).toBeTruthy()
    expect(within(panel).getByText('30005')).toBeTruthy()
    expect(within(panel).getByText('receipt:42')).toBeTruthy()
  })

  it('reads the creation days and the reference a link carries and keeps them in the status links', async () => {
    const early = { ...acmeSentEmail, createdAt: '2026-11-25T23:59:59.000Z' }
    const mounted = open(
      { sends: [early, acmeFailedSms] },
      { path: '?referenceKind=receipt&referenceId=42&from=2026-11-26&to=2026-11-27' },
    )

    await findRow(/user:u-2/)

    for (const path of ['notifications/sends', 'notifications/counts']) {
      const query = mounted.requests.find((request) => request.path === path)?.query
      expect(query).toMatchObject({ referenceKind: 'receipt', referenceId: '42' })
      expect(Date.parse(String(query?.createdBefore)) - Date.parse(String(query?.createdFrom))).toBe(2 * 86_400_000)
    }

    const stats = within(screen.getByRole('region', { name: 'Notifications at a glance' }))
    const link = stats.getByRole('link', { name: /^Failed/ }).getAttribute('href') ?? ''
    expect(link).toContain('referenceId=42')
    expect(link).toContain('from=2026-11-26')
    expect(link).toContain('to=2026-11-27')
  })

  it('moves a rolling creation window to now when the operator refreshes', async () => {
    const actor = user()
    const mounted = open({ sends: allSends }, { path: '?range=7d' })
    const reads = (path: string) => mounted.requests.filter((request) => request.path === path)
    const lastEnd = () => Date.parse(String(reads('notifications/sends').at(-1)?.query?.createdBefore))

    await screen.findByRole('grid')
    const firstEnd = lastEnd()
    const before = { sends: reads('notifications/sends').length, counts: reads('notifications/counts').length }
    vi.setSystemTime(new Date(now.getTime() + 7_200_000))
    await actor.click(screen.getByRole('button', { name: 'Refresh' }))

    await waitFor(() => expect(lastEnd() - firstEnd).toBeGreaterThanOrEqual(3_600_000))
    await waitFor(() => expect(reads('notifications/counts')).toHaveLength(before.counts + 1))
    expect(reads('notifications/sends')).toHaveLength(before.sends + 1)
    expect(mounted.location().search).toBe('?range=7d')
  })

  it('reads no filter from half a reference in the URL', async () => {
    const mounted = open({ sends: allSends }, { path: '?referenceId=42' })

    await findRow(/security\.login/)
    expect(mounted.requests.every((request) => request.query?.referenceId === undefined)).toBe(true)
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
