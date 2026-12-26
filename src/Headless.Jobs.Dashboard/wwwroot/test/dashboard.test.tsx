import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import type { Run } from '../src/runs.ts'
import { change, cronJob, node, now, open, run, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

/** Each row of a table as the text of its cells, header row first. */
function cellsOf(table: HTMLElement) {
  return within(table)
    .getAllByRole('row')
    .map((row) => [...row.querySelectorAll('th, td')].map((cell) => cell.textContent))
}

function described(button: HTMLElement) {
  return document.getElementById(button.getAttribute('aria-describedby')!)?.textContent
}

const figures = [
  {
    id: 'jobs.overview.succeeded-share',
    label: 'Runs that succeeded, last 24 h',
    value: 98.2,
    unit: '%',
    comparison: { periodMilliseconds: 86_400_000, value: 99.3, higherIsBetter: true },
  },
  {
    id: 'jobs.overview.failed',
    label: 'Failed runs, last 24 h',
    value: 23,
    comparison: { periodMilliseconds: 86_400_000, value: 20, higherIsBetter: false },
  },
  {
    id: 'jobs.overview.late',
    label: 'Runs that started late, last 24 h',
    value: 0,
    comparison: { periodMilliseconds: 86_400_000, value: 0, higherIsBetter: false },
  },
]

describe('jobs dashboard', () => {
  it('opens at the module’s home, and its strip shows exactly the served counts and figures', async () => {
    open({ counts: { Idle: 37, Queued: 12, InProgress: 4, Failed: 23 }, figures })

    expect(await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).toBeTruthy()
    const strip = screen.getByRole('region', { name: 'Jobs at a glance' })

    await waitFor(() =>
      expect([...strip.children].map((card) => card.textContent)).toEqual([
        'Idle 37',
        'Queued 12',
        'In progress 4',
        'Succeeded, 24 h 98.2 % -1.1 pt vs previous 24 hr',
        'Failed, 24 h 23 +15% vs previous 24 hr',
        'Started late, 24 h 0 0% vs previous 24 hr',
      ]),
    )
    expect(within(strip).getByRole('link', { name: 'Idle 37' }).getAttribute('href')).toBe('/jobs/runs?status=Idle')
    expect(screen.queryByText(/Throughput|History|Workers busy|Queue lag/)).toBeNull()
    // The only chart is the served runs-per-day series, which holds no run here and says so rather than draw axes.
    expect(within(screen.getByRole('region', { name: 'Runs per day' })).getByText('No runs in this range')).toBeTruthy()
    expect(screen.queryAllByRole('img')).toEqual([])
  })

  it('keeps each change’s sign with its number in a right-to-left page', async () => {
    document.documentElement.dir = 'rtl'

    try {
      open({ figures })

      const strip = await screen.findByRole('region', { name: 'Jobs at a glance' })
      // The arrow, sign, and digits share one isolate, so the bidi algorithm cannot move the sign to the far side.
      for (const change of ['-1.1 pt', '+15%', '0%']) {
        const chip = await within(strip).findByText(change, { exact: false })
        expect(chip.closest('bdi')?.textContent).toBe(change)
      }
      // The value and the server's unit share one isolate, so the unit cannot jump to the number's other side.
      expect(within(strip).getByText('98.2 %', { selector: 'bdi' })).toBeTruthy()
    } finally {
      document.documentElement.dir = ''
    }
  })

  it('says a figure has nothing to compare when the earlier period has no value, and shows no change', async () => {
    open({
      figures: [
        {
          id: 'jobs.overview.succeeded-share',
          label: 'Runs that succeeded, last 24 h',
          value: 0,
          unit: '%',
          comparison: { periodMilliseconds: 86_400_000, value: null, higherIsBetter: true },
        },
      ],
    })

    const strip = await screen.findByRole('region', { name: 'Jobs at a glance' })
    await waitFor(() =>
      expect([...strip.children].at(-1)?.textContent).toBe(
        'Succeeded, 24 h 0 % Nothing to compare in the previous 24 hr',
      ),
    )
  })

  it('shows a count that rose from zero as a change in runs, never an endless percentage', async () => {
    open({
      figures: [
        {
          id: 'jobs.overview.failed',
          label: 'Failed runs, last 24 h',
          value: 4,
          comparison: { periodMilliseconds: 86_400_000, value: 0, higherIsBetter: false },
        },
      ],
    })

    const strip = await screen.findByRole('region', { name: 'Jobs at a glance' })
    await waitFor(() => expect([...strip.children].at(-1)?.textContent).toBe('Failed, 24 h 4 +4 vs previous 24 hr'))
  })

  it('reads a count it has not got as an en dash, never 0', async () => {
    open({ extra: (request) => (request.path === 'counts' ? new Promise(() => undefined) : undefined) })

    const strip = await screen.findByRole('region', { name: 'Jobs at a glance' })
    expect(within(strip).getByRole('link', { name: 'Idle –' })).toBeTruthy()
  })

  it('says Jobs did not answer, never that nothing needs attention, and keeps the figures unknown until Retry', async () => {
    let down = true
    const actor = user()
    open({
      figures,
      extra: (request) =>
        // The shell answers 200 for a module that failed or timed out, and marks its section stale with no items.
        down && (request.path === 'needs-you' || request.path === 'overview')
          ? { modules: [{ id: 'jobs', displayName: 'Jobs', stale: true, items: [], tracks: [] }] }
          : undefined,
    })

    const card = await screen.findByRole('region', { name: 'Needs attention' })
    expect(await within(card).findByText('Jobs did not answer, so what needs attention is unknown.')).toBeTruthy()
    expect(within(card).queryByText('Nothing in Jobs needs attention.')).toBeNull()

    const strip = screen.getByRole('region', { name: 'Jobs at a glance' })
    const shown = () => [...strip.children].slice(3).map((figure) => figure.textContent)
    expect(shown()).toEqual(['Succeeded, 24 h –', 'Failed, 24 h –', 'Started late, 24 h –'])

    down = false
    await actor.click(within(card).getByRole('button', { name: 'Retry' }))

    expect(await within(card).findByText('Nothing in Jobs needs attention.')).toBeTruthy()
    await waitFor(() => expect(shown()[1]).toContain('Failed, 24 h 23'))
  })

  it('asks again what needs attention when the operator comes back after Jobs did not answer', async () => {
    let down = true
    const view = open({
      extra: (request) =>
        down && request.path === 'needs-you'
          ? { modules: [{ id: 'jobs', displayName: 'Jobs', stale: true, items: [], tracks: [] }] }
          : undefined,
    })
    expect(await screen.findByText('Jobs did not answer, so what needs attention is unknown.')).toBeTruthy()

    down = false
    await act(() => view.navigate('nodes'))
    await act(() => view.navigate(''))

    const card = await screen.findByRole('region', { name: 'Needs attention' })
    expect(await within(card).findByText('Nothing in Jobs needs attention.')).toBeTruthy()
  })

  it('reads the unknown figures again when Retry follows a failed request', async () => {
    let down = true
    const actor = user()
    open({
      figures,
      extra: (request) => {
        if (down && (request.path === 'needs-you' || request.path === 'overview')) {
          throw new DashboardApiError(503, 'The dashboard is unavailable.')
        }

        return undefined
      },
    })
    const card = await screen.findByRole('region', { name: 'Needs attention' })
    expect(await within(card).findByText('The dashboard is unavailable.')).toBeTruthy()

    down = false
    await actor.click(within(card).getByRole('button', { name: 'Retry' }))

    const strip = screen.getByRole('region', { name: 'Jobs at a glance' })
    await waitFor(() => expect([...strip.children][4]?.textContent).toContain('Failed, 24 h 23'))
  })

  it('shares the shell sidebar’s cached counts in the sidebar’s own shape, both ways', async () => {
    const view = open({ counts: { Idle: 37 } })
    const strip = await screen.findByRole('region', { name: 'Jobs at a glance' })
    await within(strip).findByRole('link', { name: 'Idle 37' })

    // The sidebar reads this entry when the strip fetched first; a flat map here throws in the shell.
    expect(view.client.getQueryData(['shell', 'counts', 'jobs'])).toEqual({
      counts: { Idle: { value: 37, capped: false } },
      stale: [],
    })

    // And the strip reads the entry the sidebar wrote when it fetched first.
    act(() => {
      view.client.setQueryData(['shell', 'counts', 'jobs'], {
        counts: { Queued: { value: 5, capped: false } },
        stale: [],
      })
    })

    expect(await within(strip).findByRole('link', { name: 'Queued 5' })).toBeTruthy()
  })

  it('shows a run that moves to In progress through the stream in Processing now, without a reload', async () => {
    const queued = run('Queued', { function: 'export.ledger', node: 'node-c' })
    const running = run('InProgress', {
      function: 'sandbox.progress',
      node: 'node-a',
      progressPercent: 48,
      progressMessage: 'import: step 58 of 120',
    })
    const runs = [queued, running]
    const view = open({ runs })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('sandbox.progress')
    expect(within(card).getByRole('progressbar', { name: 'Progress of sandbox.progress' })).toBeTruthy()
    expect(within(card).queryByText('export.ledger')).toBeNull()
    expect(view.requests.find((request) => request.path === 'jobs/runs')?.query?.status).toBe('InProgress')

    const moved = { ...queued, status: 'InProgress' as const, version: '2' }
    runs[0] = moved
    view.stream.push('change', change(moved))

    expect(await within(card).findByText('export.ledger')).toBeTruthy()
    expect(within(card).getByText('No progress reported')).toBeTruthy()
    expect(within(card).getAllByRole('button', { name: 'Cancel' })).toHaveLength(2)
  })

  it('drops a run that finished from Processing now', async () => {
    const running = run('InProgress', { function: 'sandbox.progress' })
    const runs = [running]
    const view = open({ runs })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('sandbox.progress')

    runs[0] = { ...running, status: 'Succeeded', version: '2' }
    view.stream.push('change', change(runs[0]))

    expect(await within(card).findByText('Nothing is running. A due run starts once a node picks it up.')).toBeTruthy()
  })

  it('shows a run another cached list holds once it starts, and drops it and its count once it finishes', async () => {
    const queued = run('Queued', { function: 'export.ledger' })
    const running = run('InProgress', { function: 'sandbox.progress' })
    const runs = [queued, running]
    const view = open({ runs }, { path: 'runs' })

    // The All runs list now holds the queued run, so its change patches that list rather than arriving as new.
    await screen.findByRole('row', { name: /export\.ledger/ })
    await act(() => view.navigate(''))
    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('sandbox.progress')
    expect(within(card).getByText('1 running')).toBeTruthy()

    const started = { ...queued, status: 'InProgress' as const, version: '2' }
    runs[0] = started
    act(() => view.stream.push('change', change(started)))
    await act(() => vi.advanceTimersByTimeAsync(1_000))

    expect(await within(card).findByText('export.ledger')).toBeTruthy()
    await waitFor(() => expect(within(card).getByText('2 running')).toBeTruthy())

    runs[1] = { ...running, status: 'Succeeded', version: '2' }
    view.stream.push('change', change(runs[1]))

    await waitFor(() => expect(within(card).queryByText('sandbox.progress')).toBeNull())
    expect(within(card).getByText('1 running')).toBeTruthy()
  })

  it('reads Processing now once on first visit, picks up runs started while away, and keeps a pending reread on unmount', async () => {
    const queued = run('Queued', { function: 'export.ledger' })
    const second = run('Queued', { function: 'billing.invoice' })
    const running = run('InProgress', { function: 'sandbox.progress' })
    const runs = [queued, second, running]
    const view = open({ runs })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('sandbox.progress')
    const processingRequests = () =>
      view.requests.filter((request) => request.path === 'jobs/runs' && request.query?.status === 'InProgress').length
    expect(processingRequests()).toBe(1)

    // Visit Runs so All runs caches the queued runs, then start one while away from Dashboard.
    await act(() => view.navigate('runs'))
    await screen.findByRole('row', { name: /export\.ledger/ })
    const startedFirst = { ...queued, status: 'InProgress' as const, version: '2' }
    runs[0] = startedFirst
    act(() => view.stream.push('change', change(startedFirst)))

    await act(() => view.navigate(''))
    const back = await screen.findByRole('region', { name: 'Processing now' })
    expect(await within(back).findByText('export.ledger')).toBeTruthy()

    // Start another cached run and leave Dashboard before the reread settles, then return.
    const startedSecond = { ...second, status: 'InProgress' as const, version: '2' }
    runs[1] = startedSecond
    act(() => view.stream.push('change', change(startedSecond)))
    await act(() => vi.advanceTimersByTimeAsync(100))
    await act(() => view.navigate('nodes'))
    await act(() => view.navigate(''))

    const returned = await screen.findByRole('region', { name: 'Processing now' })
    expect(await within(returned).findByText('billing.invoice')).toBeTruthy()
  })

  it('adds the alive nodes’ workers to Processing now when every one of them published its max concurrency', async () => {
    open({
      runs: [run('InProgress', { function: 'a.first' }), run('InProgress', { function: 'a.second' })],
      nodes: [
        node({ maxConcurrency: 8 }),
        node({ identity: 'node-b', maxConcurrency: 6 }),
        // A node that is not alive offers no worker, so what it published, or did not, is left out.
        node({ identity: 'node-c', state: 'Dead', maxConcurrency: null }),
      ],
    })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    expect(await within(card).findByText('2 running · 14 workers')).toBeTruthy()
    // The strip keeps its cells: the workers are no figure of their own.
    expect(screen.queryByText(/Workers busy/)).toBeNull()
  })

  it('keeps Processing now to the running count when an alive node published no max concurrency', async () => {
    const view = open({
      runs: [run('InProgress', { function: 'a.first' })],
      nodes: [node({ maxConcurrency: 8 }), node({ identity: 'node-b', maxConcurrency: null })],
    })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('a.first')
    await waitFor(() => expect(view.requests.some((request) => request.path === 'jobs/nodes')).toBe(true))
    await act(() => vi.advanceTimersByTimeAsync(50))

    expect(within(card).getByText('1 running')).toBeTruthy()
    expect(within(card).queryByText(/worker/)).toBeNull()
  })

  it('keeps Processing now as it is when the nodes do not answer, with no error in the card', async () => {
    const view = open({
      runs: [run('InProgress', { function: 'a.first' })],
      extra: (request) => {
        if (request.path === 'jobs/nodes') {
          throw new DashboardApiError(503, 'The Jobs store did not answer. Try again.')
        }

        return undefined
      },
    })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('a.first')
    await waitFor(() => expect(view.requests.some((request) => request.path === 'jobs/nodes')).toBe(true))
    await act(() => vi.advanceTimersByTimeAsync(50))

    expect(within(card).getByText('1 running')).toBeTruthy()
    expect(within(card).queryByText(/worker/)).toBeNull()
    expect(within(card).queryByRole('alert')).toBeNull()
  })

  it('cancels the in-progress run its Cancel sits beside, after the confirm', async () => {
    const actor = user()
    const first = run('InProgress', { function: 'a.first' })
    const second = run('InProgress', { function: 'a.second' })
    const view = open({
      runs: [first, second],
      extra: (request) =>
        request.method === 'POST' && request.path === 'jobs/commands/jobs.cancel'
          ? { rows: [{ id: second.id, outcome: 'done' }] }
          : undefined,
    })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    const row = (await within(card).findByRole('link', { name: 'a.second' })).closest('li')!
    const cancel = within(row).getByRole('button', { name: 'Cancel' })
    await waitFor(() => expect(cancel.getAttribute('aria-disabled')).toBeNull())
    await actor.click(cancel)
    const dialog = await screen.findByRole('alertdialog')
    await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'stuck on a lock')
    await actor.click(within(dialog).getByRole('button', { name: 'Cancel run' }))

    await waitFor(() =>
      expect(view.requests.find((request) => request.path === 'jobs/commands/jobs.cancel')?.body).toMatchObject({
        ids: [second.id],
      }),
    )
  })

  it('disables a Processing now Cancel the server refuses, with its reason', async () => {
    const stuck = run('InProgress', { function: 'a.stuck' })
    open({
      runs: [stuck],
      extra: (request) =>
        request.path === 'jobs/commands/allowed'
          ? {
              objects: [
                {
                  kind: 'run',
                  id: stuck.id,
                  commands: [{ id: 'jobs.cancel', allowed: false, disabledReason: 'Already stopping' }],
                },
              ],
            }
          : undefined,
    })

    const card = await screen.findByRole('region', { name: 'Processing now' })
    await within(card).findByText('a.stuck')
    const cancel = within(card).getByRole('button', { name: 'Cancel' })
    await waitFor(() => expect(cancel.getAttribute('aria-disabled')).toBe('true'))
    expect(described(cancel)).toBe('Already stopping')
  })

  it('refreshes every section from Refresh while live updates are stopped', async () => {
    const view = open({ runs: [run('InProgress')], cronJobs: [cronJob()], counts: { InProgress: 1 }, figures })
    const paths = ['counts', 'overview', 'needs-you', 'jobs/runs', 'jobs/cron-jobs', 'jobs/nodes']
    const reads = () => paths.map((path) => view.requests.filter((request) => request.path === path).length)

    await waitFor(() => expect(reads().every((count) => count > 0)).toBe(true))
    act(() => view.stream.push('module.stale', { module: 'jobs', stale: true }))
    const before = reads()
    await user().click(await screen.findByRole('button', { name: 'Refresh' }))

    await waitFor(() => expect(reads().map((count, index) => count > before[index]!)).toEqual(paths.map(() => true)))
  })

  it('lists the next recurring runs soonest first, leaving out paused ones', async () => {
    open({
      cronJobs: [
        cronJob({ id: 'c1', function: 'reports.daily', expression: '0 6 * * *', nextDueAt: '2026-11-06T06:00:00Z' }),
        cronJob({
          id: 'c2',
          function: 'sandbox.progress',
          expression: '*/30 * * * * *',
          nextDueAt: '2026-11-05T10:00:06.500Z',
        }),
        cronJob({ id: 'c3', function: 'cleanup.sessions', isPaused: true, nextDueAt: '2026-11-05T10:00:01Z' }),
      ],
    })

    const card = await screen.findByRole('region', { name: 'Next recurring runs' })
    await waitFor(() =>
      expect(
        within(card)
          .getAllByRole('listitem')
          .map((item) => item.querySelector('a')?.textContent),
      ).toEqual(['sandbox.progress', 'reports.daily']),
    )
    expect(within(card).getByRole('link', { name: 'All' }).getAttribute('href')).toBe('/jobs/cron-jobs')
    expect(within(card).getByText('2 scheduled')).toBeTruthy()
    expect(screen.getByRole('heading', { level: 1, name: 'Dashboard' }).closest('header')?.textContent).toContain(
      'Next execution sandbox.progress, in 6 sec.',
    )
    expect(within(card).getAllByRole('listitem')[0]!.textContent).toContain('in 6 sec.')
  })

  it('says a next fire that has passed is due, in the header and in the card', async () => {
    open({
      cronJobs: [
        cronJob({
          id: 'c1',
          function: 'sandbox.overlap-fails',
          expression: '*/5 * * * * *',
          nextDueAt: '2026-11-05T09:59:18Z',
        }),
      ],
    })

    const card = await screen.findByRole('region', { name: 'Next recurring runs' })
    await waitFor(() => expect(within(card).getByRole('listitem').textContent).toContain('due 42 sec. ago'))
    expect(screen.getByRole('heading', { level: 1, name: 'Dashboard' }).closest('header')?.textContent).toContain(
      'Next execution sandbox.overlap-fails, due 42 sec. ago',
    )
  })

  it('says there are no recurring jobs yet and offers Add recurring job', async () => {
    const actor = user()
    const view = open({ cronJobs: [] })

    const card = await screen.findByRole('region', { name: 'Next recurring runs' })
    await within(card).findByText(/No recurring jobs yet/)
    await actor.click(within(card).getByRole('button', { name: 'Add recurring job' }))

    await waitFor(() =>
      expect(`${view.location().pathname}${view.location().search}`).toBe('/jobs/cron-jobs?create=cron-job'),
    )
  })

  it('lists the Jobs attention items, a failure group leading to its failed runs', async () => {
    open({
      attention: [
        {
          id: 'failed:billing.charge:v1:card',
          groupKey: 'billing.charge:v1:card',
          title: '3 failed runs of billing.charge',
          severity: 'critical',
          count: 3,
          capped: false,
          recommended: {
            command: {},
            filter: { functions: ['billing.charge'], fingerprint: 'v1:card', actionableOnly: true },
          },
        },
        {
          id: 'unclaimed:mail.send',
          groupKey: 'unclaimed:mail.send',
          title: 'No live node runs mail.send',
          severity: 'warning',
          count: 1,
          capped: false,
          target: { module: 'jobs', kind: 'function', id: 'mail.send' },
        },
      ],
    })

    const card = await screen.findByRole('region', { name: 'Needs attention' })
    expect(
      (await within(card).findByRole('link', { name: '3 failed runs of billing.charge' })).getAttribute('href'),
    ).toBe('/jobs/runs?status=Failed&function=billing.charge&fingerprint=v1%3Acard')
    // The function leads the row as its identifier and the count follows as its fact.
    expect(within(card).getAllByRole('listitem')[0]!.textContent).toBe('billing.charge3 failed runs')
    expect(within(card).getByRole('link', { name: 'No live node runs mail.send' }).getAttribute('href')).toBe(
      '/jobs/functions/mail.send',
    )
  })

  it('opens the add form on the runs list from Add time job', async () => {
    const view = open({})

    await user().click(await screen.findByRole('button', { name: 'Add time job' }))

    expect(await screen.findByRole('region', { name: 'Add time job' })).toBeTruthy()
    expect(view.location().pathname).toBe('/jobs/runs')
  })

  it('shows the scheduled time job as the next execution when it is due before the next cron fire', async () => {
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? {
              items: [run('Idle', { function: 'export.ledger', scheduledAt: '2026-11-05T12:00:30Z' })],
              count: 1,
              countCapped: false,
            }
          : undefined,
    })

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('Next execution export.ledger, in 2 hr.'))
    expect(view.requests.find((request) => request.query?.kind === 'TimeJob')?.query).toMatchObject({
      status: ['Idle', 'Queued'],
      from: expect.stringMatching(/^2026-11-05T10:00:/),
      sort: 'scheduledAt',
      direction: 'ascending',
      limit: '1',
    })
  })

  it('reads the next time job again once the shown one starts', async () => {
    const due = run('Idle', { function: 'export.ledger', scheduledAt: '2026-11-05T12:00:30Z' })
    const waiting = [due]
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? { items: waiting, count: waiting.length, countCapped: false }
          : undefined,
    })

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('export.ledger'))

    waiting.splice(0)
    view.stream.push('change', change({ ...due, status: 'InProgress' }))
    await act(() => vi.advanceTimersByTimeAsync(1_000))

    await waitFor(() => expect(header.textContent).toContain('reports.nightly'))
  })

  it('reads the next time job again on the next visit when the operator leaves before the burst settles', async () => {
    const due = run('Idle', { function: 'export.ledger', scheduledAt: '2026-11-05T12:00:30Z' })
    const waiting = [due]
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? { items: waiting, count: waiting.length, countCapped: false }
          : undefined,
    })

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('export.ledger'))

    // The shown job starts, and the operator opens another page before the reread settles.
    waiting.splice(0)
    view.stream.push('change', change({ ...due, status: 'InProgress' }))
    await act(() => view.navigate('nodes'))
    await act(() => view.navigate(''))

    const back = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(back.textContent).toContain('reports.nightly'))
  })

  it('reads the next time job once on first visit and again when returning after a change while away', async () => {
    const first = run('Idle', { function: 'export.ledger', scheduledAt: '2026-11-05T12:00:30Z' })
    const sooner = run('Idle', { function: 'billing.capture', scheduledAt: '2026-11-05T11:00:30Z' })
    const waiting = [first]
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? { items: waiting, count: waiting.length, countCapped: false }
          : undefined,
    })

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('export.ledger'))
    const nextRequests = () =>
      view.requests.filter((request) => request.path === 'jobs/runs' && request.query?.kind === 'TimeJob').length
    expect(nextRequests()).toBe(1)

    // Navigate away while a sooner time job is scheduled, then return to Dashboard.
    await act(() => view.navigate('nodes'))
    waiting.splice(0, waiting.length, sooner)
    await act(() => view.navigate(''))

    const returned = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(returned.textContent).toContain('billing.capture'))
  })

  it('reads the next time job again after a run change that carries no projection', async () => {
    const waiting: Run[] = []
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? { items: waiting, count: waiting.length, countCapped: false }
          : undefined,
    })

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('reports.nightly'))

    // A projection-less change names no kind or time, so it may be a time job now due before the cron fire.
    const due = run('Idle', { function: 'export.ledger', scheduledAt: '2026-11-05T12:00:30Z' })
    waiting.push(due)
    act(() => view.stream.push('change', { ...change(due), projection: null }))
    await act(() => vi.advanceTimersByTimeAsync(1_000))

    await waitFor(() => expect(header.textContent).toContain('Next execution export.ledger, in 2 hr.'))
  })

  it('reads the next time job once for a burst of run changes, after it settles', async () => {
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? { items: [], count: 0, countCapped: false }
          : undefined,
    })
    const reads = () => view.requests.filter((request) => request.query?.kind === 'TimeJob').length

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('reports.nightly'))
    const before = reads()

    // A bulk requeue: each change may be a time job due sooner, and none says so.
    act(() => {
      for (let index = 0; index < 5; index++) {
        view.stream.push('change', { ...change(run('Idle', { version: String(index + 2) })), projection: null })
      }
    })
    await act(() => vi.advanceTimersByTimeAsync(900))
    expect(reads()).toBe(before)

    await act(() => vi.advanceTimersByTimeAsync(100))
    await waitFor(() => expect(reads()).toBe(before + 1))
  })

  it('reads the next time job and the days again on a stream reset, which no change patches', async () => {
    const view = open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-06T01:00:00Z' })],
      daily: () => ({ Succeeded: 3 }),
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? { items: [], count: 0, countCapped: false }
          : undefined,
    })
    const reads = (match: (request: { path: string; query?: Record<string, unknown> }) => boolean) =>
      view.requests.filter(match).length
    const nextTimeJob = (request: { query?: Record<string, unknown> }) => request.query?.kind === 'TimeJob'
    const days = (request: { path: string }) => request.path === 'jobs/series/daily'

    const card = await screen.findByRole('region', { name: 'Runs per day' })
    await within(card).findByRole('img', { name: /^Runs per day by status/ })
    await waitFor(() => expect(reads(nextTimeJob)).toBe(1))
    const before = { nextTimeJob: reads(nextTimeJob), days: reads(days) }

    act(() => view.stream.push('reset', {}))

    await waitFor(() => expect(reads(nextTimeJob)).toBe(before.nextTimeJob + 1))
    await waitFor(() => expect(reads(days)).toBe(before.days + 1))
  })

  it('keeps the next cron fire as the next execution when no time job is due before it', async () => {
    open({
      cronJobs: [cronJob({ function: 'reports.nightly', nextDueAt: '2026-11-05T11:00:30Z' })],
      extra: (request) =>
        request.path === 'jobs/runs' && request.query?.kind === 'TimeJob'
          ? {
              items: [run('Idle', { function: 'export.ledger', scheduledAt: '2026-11-05T12:00:30Z' })],
              count: 1,
              countCapped: false,
            }
          : undefined,
    })

    const header = (await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).closest('header')!
    await waitFor(() => expect(header.textContent).toContain('Next execution reports.nightly, in 1 hr.'))
  })
})

const everyStatus = {
  Idle: 37,
  Queued: 12,
  InProgress: 4,
  Succeeded: 4_210,
  DueDone: 0,
  Failed: 23,
  Cancelled: 1,
  Skipped: 0,
}

/** The sidebar counts as the server answers them, with the named statuses capped. */
function counted(counts: Readonly<Record<string, number>>, capped: readonly string[] = []) {
  return (request: { path: string }) =>
    request.path === 'counts'
      ? {
          counts: Object.fromEntries(
            Object.entries(counts).map(([key, count]) => [key, { count, capped: capped.includes(key) }]),
          ),
          stale: [],
        }
      : undefined
}

describe('jobs dashboard status distribution', () => {
  it('shows capped counts alone, with no shares and no donut', async () => {
    open({ extra: counted({ ...everyStatus, Failed: 10_000 }, ['Failed']) })

    const card = await screen.findByRole('region', { name: 'Runs by status' })
    const table = await within(card).findByRole('table', { name: 'Runs by status' })
    // The caption names the unit once; each count cell is the number alone.
    expect(within(table).getByText('Counts in runs')).toBeTruthy()
    const rows = cellsOf(table)
    expect(rows).toContainEqual(['Failed', '10,000+'])
    expect(rows).toContainEqual(['Succeeded', '4,210'])
    expect(table.textContent).not.toContain('%')
    expect(within(table).queryByRole('columnheader', { name: 'Share' })).toBeNull()
    expect(within(card).queryByRole('img')).toBeNull()
    expect(within(card).queryByRole('button', { name: /^Show chart:/ })).toBeNull()
    expect(within(card).getByText('Counts of all runs. These counts are partial, so no shares are shown.')).toBeTruthy()
  })

  it('shows exact counts as a donut with shares, switchable to the list', async () => {
    const actor = user()
    open({ extra: counted(everyStatus) })

    const card = await screen.findByRole('region', { name: 'Runs by status' })
    const donut = await within(card).findByRole('img', { name: /^Runs by status:/ })
    expect(donut.getAttribute('aria-label')).toContain('Failed 23 runs, 0.5%')

    await actor.click(within(card).getByRole('button', { name: /^Show list:/ }))
    const table = within(card).getByRole('table', { name: 'Runs by status' })
    expect(cellsOf(table)).toContainEqual(['Succeeded', '4,210', '98.2%'])
    expect(within(card).queryByRole('img')).toBeNull()
  })
})

describe('jobs dashboard runs per day', () => {
  it('asks for the last 7 days and the next 7 in the display zone, and draws an unread day as a gap', async () => {
    const actor = user()
    localStorage.setItem('headless-dashboard:time-zone', 'Africa/Cairo')
    const view = open({ daily: (date) => (date === '2026-11-03' ? null : { Succeeded: 3 }) })

    const card = await screen.findByRole('region', { name: 'Runs per day' })
    const chart = await within(card).findByRole('img', { name: /^Runs per day by status/ })
    expect(view.requests.find((request) => request.path === 'jobs/series/daily')?.query).toEqual({
      from: '2026-10-30',
      to: '2026-11-12',
      zone: 'Africa/Cairo',
    })
    expect(chart.getAttribute('aria-label')).toContain(
      'unmeasured buckets are gaps; Today is Nov 5, later buckets are scheduled and drawn outlined',
    )

    await actor.click(within(card).getByRole('button', { name: /^Show list:/ }))
    const table = within(card).getByRole('table', { name: 'Runs per day by status' })
    expect(within(table).getByText('Values in runs')).toBeTruthy()
    const rows = cellsOf(table)
    const unread = rows.find((row) => row[0] === 'Nov 3')!
    expect(unread.slice(1).every((cell) => cell === 'not measured')).toBe(true)
    // Numbers alone: the unit is in the caption, never in a cell.
    expect(rows.find((row) => row[0] === 'Nov 4')).toContain('3')
    expect(rows.flat().some((cell) => cell?.includes('runs'))).toBe(false)
    // Today is Nov 5 in Cairo; the days after it count scheduled runs.
    expect(rows.map((row) => row[0])).toContain('Nov 5 · Today')
    expect(rows.map((row) => row[0])).toContain('Nov 12 · scheduled')
  })

  it('reads the days again once a burst of run changes ends', async () => {
    const view = open({ daily: () => ({ Succeeded: 3 }) })
    const reads = () => view.requests.filter((request) => request.path === 'jobs/series/daily').length

    const card = await screen.findByRole('region', { name: 'Runs per day' })
    await within(card).findByRole('img', { name: /^Runs per day by status/ })
    const before = reads()

    const finished = run('Succeeded', { version: '2' })
    act(() => {
      view.stream.push('change', change(finished))
      view.stream.push('change', change({ ...finished, version: '3' }))
    })
    expect(reads()).toBe(before)

    await act(() => vi.advanceTimersByTimeAsync(1000))
    await waitFor(() => expect(reads()).toBe(before + 1))
  })

  it('reads the days again within a few seconds while run changes keep arriving', async () => {
    const view = open({ daily: () => ({ Succeeded: 3 }) })
    const reads = () => view.requests.filter((request) => request.path === 'jobs/series/daily').length

    const card = await screen.findByRole('region', { name: 'Runs per day' })
    await within(card).findByRole('img', { name: /^Runs per day by status/ })
    const before = reads()

    // Progress reports from running jobs arrive well inside the settle delay, so the burst never settles on its own.
    const running = run('InProgress', { version: '2' })
    for (let at = 0; at < 6; at++) {
      act(() => view.stream.push('change', change({ ...running, version: String(at + 2) })))
      await act(() => vi.advanceTimersByTimeAsync(800))
    }
    expect(reads()).toBe(before)

    act(() => view.stream.push('change', change({ ...running, version: '9' })))
    await act(() => vi.advanceTimersByTimeAsync(200))
    await waitFor(() => expect(reads()).toBe(before + 1))
  })

  it('asks for the chosen preset’s days', async () => {
    const actor = user()
    const view = open({})

    const card = await screen.findByRole('region', { name: 'Runs per day' })
    await actor.click(await within(card).findByRole('button', { name: '30 days' }))

    await waitFor(() =>
      expect(view.requests.filter((request) => request.path === 'jobs/series/daily').at(-1)?.query).toEqual({
        from: '2026-10-07',
        to: '2026-11-05',
        zone: 'UTC',
      }),
    )
  })

  it('reads the runs per day again when returning to the home page after an off-page run change', async () => {
    const view = open({ daily: () => ({ Succeeded: 3 }) })
    const reads = () => view.requests.filter((request) => request.path === 'jobs/series/daily').length

    const card = await screen.findByRole('region', { name: 'Runs per day' })
    await within(card).findByRole('img', { name: /^Runs per day by status/ })
    const before = reads()

    await act(() => view.navigate('nodes'))
    await screen.findByRole('heading', { level: 1, name: 'Servers' })

    act(() => view.stream.push('change', change(run('Succeeded', { version: '2' }))))

    await act(() => view.navigate(''))
    await waitFor(() => expect(reads()).toBe(before + 1))
  })

  it('does not poll servers on the home page', async () => {
    const view = open({ runs: [run('InProgress')], nodes: [node({ maxConcurrency: 8 })] })
    const reads = () => view.requests.filter((request) => request.path === 'jobs/nodes').length

    await screen.findByText('1 running · 8 workers')
    const before = reads()

    await act(() => vi.advanceTimersByTimeAsync(45_000))
    expect(reads()).toBe(before)
  })
})
