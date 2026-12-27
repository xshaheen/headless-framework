import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { cronJob, now, open, run } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

const cronJobId = 'c0ffee00-0000-0000-0000-000000000001'

/** The one change the server sends when a cron job is deleted with every occurrence it stored. */
function occurrencesRemoved(id: string) {
  return {
    module: 'jobs',
    kind: 'cron-occurrences',
    id,
    topic: 'jobs.cron-occurrences',
    version: '9223372036854775807',
    projection: null,
  }
}

/** The removal change the server sends on `jobs.run` when a time job is deleted. */
function runRemoved(id: string) {
  return {
    module: 'jobs',
    kind: 'run',
    id,
    topic: 'jobs.run',
    version: '9223372036854775807',
    projection: null,
  }
}

function runRequests(requests: readonly { path: string }[]) {
  return requests.filter((request) => request.path === 'jobs/runs').length
}

describe('jobs cron occurrence removal', () => {
  it('drops a deleted cron job’s occurrences from an open run list without reading it again', async () => {
    const view = open(
      {
        runs: [
          run('Succeeded', { id: 'occ-1', kind: 'CronJobOccurrence', cronJobId, function: 'reports.nightly' }),
          run('Failed', { id: 'occ-2', kind: 'CronJobOccurrence', cronJobId, function: 'reports.nightly' }),
          run('Failed', { id: 'job-1', function: 'billing.charge' }),
        ],
      },
      { path: 'runs' },
    )

    await waitFor(() => expect(screen.getAllByRole('row', { name: /reports\.nightly/ })).toHaveLength(2))
    const header = screen.getByRole('heading', { level: 1, name: 'All runs' }).closest('header')!
    await waitFor(() => expect(within(header).getByText('3')).toBeTruthy())
    expect(view.stream.topics()).toContain('jobs.cron-occurrences')
    const before = runRequests(view.requests)

    view.stream.push('change', occurrencesRemoved(cronJobId))

    await waitFor(() => expect(screen.queryAllByRole('row', { name: /reports\.nightly/ })).toHaveLength(0))
    expect(screen.getByRole('row', { name: /billing\.charge/ })).toBeTruthy()
    expect(within(header).getByText('1')).toBeTruthy()
    expect(runRequests(view.requests)).toBe(before)
  })

  it('keeps every row when another cron job’s occurrences are removed', async () => {
    const view = open(
      {
        runs: [run('Succeeded', { id: 'occ-1', kind: 'CronJobOccurrence', cronJobId, function: 'reports.nightly' })],
      },
      { path: 'runs' },
    )

    await screen.findByRole('row', { name: /reports\.nightly/ })

    view.stream.push('change', occurrencesRemoved('c0ffee00-0000-0000-0000-000000000002'))

    await vi.advanceTimersByTimeAsync(50)
    expect(screen.getByRole('row', { name: /reports\.nightly/ })).toBeTruthy()
  })

  it('reads a run list again when a removed run arrives and the list holds a grandchild of a chain', async () => {
    let serverRuns = [run('Succeeded', { id: 'grandchild-1', parentId: 'child-1', function: 'orders.notify' })]

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/runs') {
            return { items: serverRuns, count: serverRuns.length, countCapped: false, nextCursor: null }
          }

          return undefined
        },
      },
      { path: 'runs' },
    )

    await screen.findByRole('row', { name: /orders\.notify/ })
    const before = runRequests(view.requests)

    // Deleting the root cascades to child-1 and grandchild-1 on the server; only the root removal reaches the stream.
    serverRuns = []
    view.stream.push('change', runRemoved('root-1'))

    await vi.advanceTimersByTimeAsync(1_100)
    await waitFor(() => expect(runRequests(view.requests)).toBeGreaterThan(before))
    await waitFor(() => expect(screen.queryByRole('row', { name: /orders\.notify/ })).toBeNull())
  })

  it('does not read a run list again when a removed run arrives and no cached row belongs to a chain or workflow', async () => {
    const view = open(
      {
        runs: [run('Succeeded', { id: 'standalone-1', function: 'billing.charge' })],
      },
      { path: 'runs' },
    )

    await screen.findByRole('row', { name: /billing\.charge/ })
    const before = runRequests(view.requests)

    view.stream.push('change', runRemoved('other-root-1'))

    await vi.advanceTimersByTimeAsync(1_500)
    expect(runRequests(view.requests)).toBe(before)
    expect(screen.getByRole('row', { name: /billing\.charge/ })).toBeTruthy()
  })

  it('reads run lists again when returning to Runs after a cron job was deleted while away', async () => {
    const job = cronJob({ id: cronJobId })
    let serverRuns = [
      run('Succeeded', { id: 'occ-1', kind: 'CronJobOccurrence', cronJobId, function: 'reports.nightly' }),
      run('Succeeded', { id: 'job-1', function: 'billing.charge' }),
    ]
    const view = open(
      {
        cronJobs: [job],
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/runs') {
            return { items: serverRuns, count: serverRuns.length, countCapped: false, nextCursor: null }
          }

          return undefined
        },
      },
      { path: 'runs' },
    )

    await screen.findByRole('row', { name: /reports\.nightly/ })

    await act(() => view.navigate('cron-jobs'))
    await screen.findByRole('row', { name: /reports\.nightly/ })
    // Past the 5 s topic grace period, jobs.cron-occurrences drops while jobs.run stays live on Recurring jobs.
    await act(() => vi.advanceTimersByTimeAsync(6_000))

    serverRuns = serverRuns.filter((item) => item.cronJobId !== cronJobId)
    view.stream.push('change', occurrencesRemoved(cronJobId))

    await act(() => view.navigate('runs'))
    // Re-entering Runs re-subscribes to jobs.cron-occurrences while jobs.run was already live.
    view.stream.push('subscribed', {
      topics: ['jobs.run', 'jobs.cron-occurrences'],
      added: ['jobs.cron-occurrences'],
    })

    await act(() => vi.advanceTimersByTimeAsync(1_100))
    await waitFor(() => expect(screen.queryByRole('row', { name: /reports\.nightly/ })).toBeNull())
    expect(screen.getByRole('row', { name: /billing\.charge/ })).toBeTruthy()
  })
})
