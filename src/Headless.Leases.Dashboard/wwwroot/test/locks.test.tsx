import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { lock, lockRowId, now, open, summary, user, type FakeServer } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

const locks = [
  lock({ resource: 'orders:rebuild', leaseId: null, ttlMilliseconds: null }),
  lock({ resource: 'reports:daily', ttlMilliseconds: 267_000 }),
]

const fake: FakeServer = { locks }

function lockReads(view: ReturnType<typeof open>) {
  return view.requests.filter((request) => request.path === 'leases/locks')
}

describe('distributed locks', () => {
  it('reads a lock with no expiry and no lease id as No expiry and a dash, with no fencing token column', async () => {
    open(fake, { path: 'locks' })

    const grid = await screen.findByRole('grid', { name: 'Distributed locks' })
    expect(
      within(grid)
        .getAllByRole('columnheader')
        .map((header) => header.textContent),
    ).toEqual(['resource', 'lease id', 'time to live'])
    const row = screen.getByRole('row', { name: /orders:rebuild/ })
    expect(row.textContent).toContain('No expiry')
    expect(row.textContent).toContain('—')
  })

  it('shows the time to live read from the server and never counts it down', async () => {
    open(fake, { path: 'locks' })

    const row = await screen.findByRole('row', { name: /reports:daily/ })
    const shown = row.textContent

    expect(shown).toMatch(/4/)
    await act(async () => {
      await vi.advanceTimersByTimeAsync(10_000)
    })
    expect(screen.getByRole('row', { name: /reports:daily/ }).textContent).toBe(shown)
  })

  it('names every provider scope in the banner, with rows or without', async () => {
    open(fake, { path: 'locks' })

    await screen.findByRole('grid', { name: 'Distributed locks' })
    const text = document.body.textContent ?? ''
    for (const provider of ['Redis', 'PostgreSQL', 'SQL Server', 'in-memory']) {
      expect(text).toContain(provider)
    }
  })

  it('says no locks are held under the banner when the list is empty', async () => {
    open({ locks: [] }, { path: 'locks' })

    expect(await screen.findByText('No locks are held')).toBeTruthy()
    expect(document.body.textContent).toContain('Redis lists every holder')
  })

  it('keeps the rows under the error when a refresh fails', async () => {
    const actor = user()
    let fail = false
    open(
      {
        ...fake,
        extra: (request) => {
          if (fail && request.path === 'leases/locks') {
            throw new DashboardApiError(500, 'The provider did not answer')
          }

          return undefined
        },
      },
      { path: 'locks' },
    )

    await screen.findByRole('row', { name: /orders:rebuild/ })
    fail = true
    await actor.click(screen.getByRole('button', { name: 'Refresh' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toBeTruthy()
    expect(screen.getByRole('button', { name: /Retry/ })).toBeTruthy()
    expect(screen.getByRole('row', { name: /orders:rebuild/ })).toBeTruthy()
  })

  it('names AddHeadlessDistributedLocks and never reads locks on a host without a lock provider', async () => {
    const view = open({ summary: summary({ locks: null }) }, { path: 'locks' })

    expect(await screen.findByText(/AddHeadlessDistributedLocks/)).toBeTruthy()
    expect(lockReads(view)).toHaveLength(0)
  })

  it('explains a lock that is no longer held instead of drawing a blank panel', async () => {
    open({ ...fake, goneLocks: ['orders:rebuild'] }, { path: 'locks?open=orders%3Arebuild' })

    const panel = await screen.findByRole('region', { name: 'Lock orders:rebuild' })
    expect(await within(panel).findByText(/no longer held/)).toBeTruthy()
  })

  it('opens a lock with its fields and no action that unlocks it', async () => {
    const actor = user()
    open(fake, { path: 'locks' })

    await actor.click(await screen.findByRole('row', { name: /reports:daily/ }))
    const panel = await screen.findByRole('region', { name: 'Lock reports:daily' })
    await waitFor(() => expect(panel.textContent).toContain('9f1c2b'))
    expect(within(panel).queryByRole('button', { name: /release|unlock|revoke/i })).toBeNull()
  })

  it('refetches locks and the open panel on window focus and on remount', async () => {
    const actor = user()
    const view = open(fake, { path: 'locks?open=reports%3Adaily' })

    await screen.findByRole('region', { name: 'Lock reports:daily' })
    await screen.findByRole('grid', { name: 'Distributed locks' })
    const before = (path: string) => view.requests.filter((request) => request.path === path).length

    const list1 = before('leases/locks')
    const panel1 = before('leases/locks/lock')

    window.dispatchEvent(new Event('focus'))
    await waitFor(() => expect(before('leases/locks')).toBe(list1 + 1))
    await waitFor(() => expect(before('leases/locks/lock')).toBe(panel1 + 1))

    await actor.click(screen.getByRole('button', { name: 'Fenced leases' }))
    await screen.findByRole('heading', { name: 'Fenced leases', level: 1 })

    const list2 = before('leases/locks')
    await actor.click(screen.getByRole('button', { name: 'Distributed locks' }))
    await screen.findByRole('grid', { name: 'Distributed locks' })
    await waitFor(() => expect(before('leases/locks')).toBe(list2 + 1))
  })

  it('opens a disambiguated shared-lock row using its resource and lease id and survives sibling release and deep links', async () => {
    const actor = user()
    const currentLocks = [
      lock({ resource: 'doc:1', leaseId: 'reader-1', ttlMilliseconds: null }),
      lock({ resource: 'doc:1', leaseId: 'reader-2', ttlMilliseconds: null }),
    ]
    const view = open(
      {
        locks: currentLocks,
      },
      { path: 'locks' },
    )

    await screen.findByRole('grid', { name: 'Distributed locks' })
    const rows = screen.getAllByRole('row', { name: /doc:1/ })
    expect(rows).toHaveLength(2)
    await actor.click(rows[1]!)
    const panel = await screen.findByRole('region', { name: 'Lock doc:1' })
    await waitFor(() => expect(panel.textContent).toContain('reader-2'))
    expect(
      view.requests.some(
        (request) =>
          request.path === 'leases/locks/lock' &&
          request.query?.resource === 'doc:1' &&
          request.query.leaseId === 'reader-2',
      ),
    ).toBe(true)

    // Sibling reader-1 releases: reader-2 keeps the same self-describing id and stays open on Refresh.
    currentLocks.splice(0, 1)
    await actor.click(screen.getByRole('button', { name: 'Refresh' }))
    await waitFor(() => expect(screen.getAllByRole('row', { name: /doc:1/ })).toHaveLength(1))
    expect(within(panel).queryByText(/no longer held/)).toBeNull()
    expect(panel.textContent).toContain('reader-2')
  })

  it('resolves a deep-linked shared-lock id before or outside the loaded table rows', async () => {
    const deepId = lockRowId('doc:1', 'reader-2')
    const view = open(
      {
        locks: [lock({ resource: 'a:first', leaseId: 'lease-1', ttlMilliseconds: null })],
        extra: (request) => {
          if (
            request.path === 'leases/locks/lock' &&
            request.query?.resource === 'doc:1' &&
            request.query.leaseId === 'reader-2'
          ) {
            return {
              lock: lock({ resource: 'doc:1', leaseId: 'reader-2', ttlMilliseconds: null }),
              readAt: '2026-11-27T09:59:58Z',
            }
          }

          return undefined
        },
      },
      { path: `locks?open=${encodeURIComponent(deepId)}` },
    )

    const panel = await screen.findByRole('region', { name: 'Lock doc:1' })
    await waitFor(() => expect(panel.textContent).toContain('reader-2'))
    expect(
      view.requests.some(
        (request) =>
          request.path === 'leases/locks/lock' &&
          request.query?.resource === 'doc:1' &&
          request.query.leaseId === 'reader-2',
      ),
    ).toBe(true)
  })

  it.each(['acme/cleanup/batch', 'orders/123', 'job%201'])(
    'opens raw palette lock resource %s verbatim without splitting slashes or double-decoding',
    async (resource) => {
      const view = open(
        {
          locks: [lock({ resource, leaseId: 'holder-7', ttlMilliseconds: null })],
        },
        { path: `locks?open=${encodeURIComponent(resource)}` },
      )

      const panel = await screen.findByRole('region', { name: `Lock ${resource}` })
      await waitFor(() => expect(panel.textContent).toContain('holder-7'))
      expect(
        view.requests.some(
          (request) =>
            request.path === 'leases/locks/lock' &&
            request.query?.resource === resource &&
            request.query.leaseId === undefined,
        ),
      ).toBe(true)
    },
  )
})
