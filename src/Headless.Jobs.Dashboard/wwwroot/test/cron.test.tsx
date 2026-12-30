import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import type { CronJob } from '../src/cron.ts'
import { change, cronJob, jobFunction, now, open, run, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
})

const fires = [
  '2026-11-06T01:00:00Z',
  '2026-11-07T01:00:00Z',
  '2026-11-08T01:00:00Z',
  '2026-11-09T01:00:00Z',
  '2026-11-10T01:00:00Z',
]

function described(button: HTMLElement) {
  return document.getElementById(button.getAttribute('aria-describedby')!)?.textContent
}

describe('jobs cron job page', () => {
  it('lists five next fires in the scheduler zone', async () => {
    const job = cronJob({ nextFires: fires })
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}` })

    const list = await screen.findByRole('list', { name: 'Next fires, Europe/Berlin' })
    expect(
      within(list)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual([
      'Nov 6, 2026, 02:00:00 GMT+01:00 Europe/Berlin',
      'Nov 7, 2026, 02:00:00 GMT+01:00 Europe/Berlin',
      'Nov 8, 2026, 02:00:00 GMT+01:00 Europe/Berlin',
      'Nov 9, 2026, 02:00:00 GMT+01:00 Europe/Berlin',
      'Nov 10, 2026, 02:00:00 GMT+01:00 Europe/Berlin',
    ])
  })

  it('keeps cached next fires after an off-page change, reads them again on reopen, and sends one read on first open', async () => {
    const job = cronJob({ nextFires: fires })
    const updatedFires = [
      '2026-11-06T03:00:00Z',
      '2026-11-07T03:00:00Z',
      '2026-11-08T03:00:00Z',
      '2026-11-09T03:00:00Z',
      '2026-11-10T03:00:00Z',
    ]
    let current: CronJob = job
    let resolveReload: ((value: CronJob) => void) | undefined
    let reads = 0
    const view = open(
      {
        cronJobs: [job],
        extra: (request) => {
          if (request.method === 'GET' && request.path === `jobs/cron-jobs/${job.id}`) {
            reads += 1

            if (reads === 2) {
              return new Promise<CronJob>((resolve) => {
                resolveReload = resolve
              })
            }

            return current
          }

          return undefined
        },
      },
      { path: `cron-jobs/${job.id}` },
    )

    const initialList = await screen.findByRole('list', { name: 'Next fires, Europe/Berlin' })
    expect(within(initialList).getAllByRole('listitem')).toHaveLength(5)
    expect(reads).toBe(1)

    await act(() => view.navigate('cron-jobs'))
    await screen.findByRole('row', { name: /reports\.nightly/ })

    current = { ...job, expression: '0 4 * * *', reading: 'At 04:00', nextFires: updatedFires, version: '2' }
    const projection: Record<string, unknown> = { ...current }
    delete projection.nextFires
    act(() =>
      view.stream.push('change', {
        module: 'jobs',
        kind: 'cron-job',
        id: job.id,
        topic: 'jobs.cron-job',
        version: '2',
        projection,
      }),
    )

    await act(() => view.navigate(`cron-jobs/${job.id}`))

    // Cached fires appear immediately while the page re-reads the updated schedule.
    const cachedList = await screen.findByRole('list', { name: 'Next fires, Europe/Berlin' })
    expect(within(cachedList).getAllByRole('listitem')[0]?.textContent).toBe(
      'Nov 6, 2026, 02:00:00 GMT+01:00 Europe/Berlin',
    )
    await waitFor(() => expect(reads).toBe(2))

    act(() => resolveReload?.(current))

    await waitFor(() =>
      expect(
        within(screen.getByRole('list', { name: 'Next fires, Europe/Berlin' })).getAllByRole('listitem')[0]
          ?.textContent,
      ).toBe('Nov 6, 2026, 04:00:00 GMT+01:00 Europe/Berlin'),
    )
  })

  it('shows a resumed cron job’s next fires as loading, then as unread, and never as none', async () => {
    const actor = user()
    const paused = cronJob({ isPaused: true })
    const resumed: CronJob = { ...paused, isPaused: false, nextFires: fires, version: '2' }
    let failReread: ((reason: Error) => void) | undefined
    let reads = 0
    const view = open(
      {
        cronJobs: [paused],
        extra: (request) => {
          if (request.method === 'GET' && request.path === `jobs/cron-jobs/${paused.id}`) {
            reads += 1

            if (reads === 2) {
              return new Promise<CronJob>((_, reject) => {
                failReread = reject
              })
            }

            return reads === 1 ? paused : resumed
          }

          return undefined
        },
      },
      { path: `cron-jobs/${paused.id}` },
    )

    await screen.findByText('No fires scheduled. Resume the cron job to schedule its next fires.')

    const projection: Record<string, unknown> = { ...resumed }
    delete projection.nextFires
    act(() =>
      view.stream.push('change', {
        module: 'jobs',
        kind: 'cron-job',
        id: paused.id,
        topic: 'jobs.cron-job',
        version: '2',
        projection,
      }),
    )

    expect(await screen.findByRole('status', { name: 'Loading the next fires' })).toBeTruthy()
    expect(screen.queryByText('No fires scheduled.')).toBeNull()

    await act(async () => failReread?.(new DashboardApiError(500, 'Store unavailable')))

    expect(await screen.findByText('The next fires could not be read.')).toBeTruthy()
    expect(screen.queryByText('No fires scheduled.')).toBeNull()

    await actor.click(screen.getByRole('button', { name: 'Retry' }))

    const list = await screen.findByRole('list', { name: 'Next fires, Europe/Berlin' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(5)
  })

  it('shows the scheduler zone in an editable cron job’s Time zone when it stores none of its own', async () => {
    const job = cronJob({ timeZoneId: '' })
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}` })

    const zone = await screen.findByRole('textbox', { name: 'Time zone' })
    await waitFor(() => expect(zone).toHaveProperty('value', 'Europe/Berlin'))
  })

  it('disables Run now on a paused cron job with the server’s reason, and lists no fires', async () => {
    const job = cronJob({ isPaused: true })
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}` })

    const runNow = await screen.findByRole('button', { name: 'Run now' })
    await waitFor(() => expect(described(runNow)).toBe('Paused — resume first'))
    expect(runNow.getAttribute('aria-disabled')).toBe('true')
    expect(screen.getByText('No fires scheduled. Resume the cron job to schedule its next fires.')).toBeTruthy()
  })

  it('shows a typed expression’s reading and next fires without committing it', async () => {
    const actor = user()
    const job = cronJob({ nextFires: fires })
    const view = open(
      {
        cronJobs: [job],
        extra: (request) =>
          request.path === 'jobs/cron-preview' && request.query?.expression === '*/5 * * * *'
            ? {
                timeZoneId: 'Europe/Berlin',
                reading: 'Every 5 minutes',
                nextFires: ['2026-11-05T10:05:00Z', '2026-11-05T10:10:00Z'],
              }
            : undefined,
      },
      { path: `cron-jobs/${job.id}` },
    )

    const field = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(field)
    await actor.type(field, '*/5 * * * *')

    expect(await screen.findByText('Every 5 minutes')).toBeTruthy()
    expect(screen.getByText('Nov 5, 2026, 11:05:00 GMT+01:00 Europe/Berlin')).toBeTruthy()
    expect(view.requests.some((request) => request.method === 'POST')).toBe(false)
  })

  it('shows the server’s message for an invalid expression and does not commit it', async () => {
    const actor = user()
    const job = cronJob()
    const view = open(
      {
        cronJobs: [job],
        extra: (request) =>
          request.path === 'jobs/cron-preview' && request.query?.expression === '61 * * * *'
            ? { timeZoneId: 'Europe/Berlin', nextFires: [], validationMessage: 'Minute 61 is out of range (0-59).' }
            : undefined,
      },
      { path: `cron-jobs/${job.id}` },
    )

    const field = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(field)
    await actor.type(field, '61 * * * *')
    expect(await screen.findByText('Minute 61 is out of range (0-59).')).toBeTruthy()

    await actor.keyboard('{Enter}')

    expect((await screen.findByRole('alert')).textContent).toBe('Minute 61 is out of range (0-59).')
    expect(view.requests.some((request) => request.method === 'POST')).toBe(false)
  })

  it('commits a valid expression through Edit schedule on Enter', async () => {
    const actor = user()
    const job = cronJob()
    const view = open(
      {
        cronJobs: [job],
        extra: (request) =>
          request.method === 'POST' && request.path === 'jobs/commands/jobs.edit-cron'
            ? { rows: [{ id: job.id, outcome: 'done' }] }
            : undefined,
      },
      { path: `cron-jobs/${job.id}` },
    )

    const field = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(field)
    await actor.type(field, '0 3 * * *{Enter}')

    await waitFor(() =>
      expect(view.requests.find((request) => request.path === 'jobs/commands/jobs.edit-cron')?.body).toMatchObject({
        ids: [job.id],
        arguments: { expression: '0 3 * * *' },
      }),
    )
  })

  it('locks the expression and zone of a cron job defined in code', async () => {
    const job = cronJob({ definedInCode: true })
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}` })

    expect(await screen.findByText('Defined in code')).toBeTruthy()
    expect(screen.queryByRole('textbox', { name: 'Expression' })).toBeNull()
    expect(screen.queryByRole('textbox', { name: 'Time zone' })).toBeNull()
  })
})

describe('jobs recurring jobs list', () => {
  it('says how recurring jobs get there when there are none', async () => {
    open({}, { path: 'cron-jobs' })

    expect(await screen.findByText('No recurring jobs')).toBeTruthy()
    expect(screen.getByText('Declare one with a [Job] cron attribute, or add one here.')).toBeTruthy()
  })

  it('lists each job’s function, schedule with its reading, and next run, and tags a paused one', async () => {
    const paused = cronJob({
      id: 'c0000000-0000-0000-0000-000000000002',
      function: 'export.ledger',
      description: 'Nightly ledger export',
      isPaused: true,
    })
    // Half an hour past the whole hour, so the floored age reads the same however long the render takes.
    open({ cronJobs: [cronJob({ nextDueAt: '2026-11-06T01:30:00Z' }), paused] }, { path: 'cron-jobs' })

    const active = await screen.findByRole('row', { name: /reports\.nightly/ })
    expect(active.textContent).toContain('0 2 * * *')
    expect(active.textContent).toContain('At 02:00')
    expect(active.textContent).toContain('in 15 hr.')
    expect(screen.getByRole('row', { name: /export\.ledger/ }).textContent).toContain('Paused')
  })

  it('shows each job’s last run as its status and when it ended, the status opening that run', async () => {
    const actor = user()
    const ended = run('Succeeded', { kind: 'CronJobOccurrence', cronJobId: 'c0000000-0000-0000-0000-000000000001' })
    const view = open(
      {
        runs: [ended],
        cronJobs: [
          // Half a minute past the whole minute, so the floored age reads the same however long the render takes.
          cronJob({ lastRun: { id: ended.id, status: 'Succeeded', executedAt: '2026-11-05T09:47:30Z' } }),
          cronJob({
            id: 'c0000000-0000-0000-0000-000000000002',
            function: 'export.ledger',
            isPaused: true,
            lastRun: {
              id: '0c000000-0000-0000-0000-000000000002',
              status: 'Failed',
              executedAt: '2026-11-05T07:30:00Z',
            },
          }),
          // A run in progress has no end yet, so its status shows alone.
          cronJob({
            id: 'c0000000-0000-0000-0000-000000000003',
            function: 'mail.send',
            lastRun: { id: '0c000000-0000-0000-0000-000000000003', status: 'InProgress' },
          }),
        ],
      },
      { path: 'cron-jobs' },
    )

    expect(await screen.findByRole('columnheader', { name: 'Last run' })).toBeTruthy()
    const nightly = screen.getByRole('row', { name: /reports\.nightly/ })
    const succeeded = within(nightly).getByRole('link', { name: 'Last run of reports.nightly: Succeeded' })
    expect(succeeded.closest('[role="gridcell"]')?.textContent).toBe('Succeeded · 12 min. ago')
    expect(succeeded.getAttribute('href')).toBe(`/jobs/runs/${ended.id}`)

    // A paused job keeps its last run.
    const failed = within(screen.getByRole('row', { name: /export\.ledger/ })).getByRole('link', {
      name: 'Last run of export.ledger: Failed',
    })
    expect(failed.closest('[role="gridcell"]')?.textContent).toBe('Failed · 2 hr. ago')
    const running = within(screen.getByRole('row', { name: /mail\.send/ })).getByRole('link', {
      name: 'Last run of mail.send: In progress',
    })
    expect(running.closest('[role="gridcell"]')?.textContent).toBe('In progress')

    await actor.click(succeeded)

    await waitFor(() => expect(view.location().pathname).toBe(`/jobs/runs/${ended.id}`))
  })

  it('shows a recurring workflow’s last run as the workflow’s status, opening the workflow', async () => {
    const workflow = 'f0000000-0000-0000-0000-000000000001'
    open(
      {
        cronJobs: [
          cronJob({
            startsWorkflow: true,
            lastRun: {
              id: '0c000000-0000-0000-0000-000000000004',
              status: 'Succeeded',
              executedAt: '2026-11-05T09:47:30Z',
              workflowInstanceId: workflow,
              workflowStatus: 'Running',
            },
          }),
        ],
      },
      { path: 'cron-jobs' },
    )

    const row = await screen.findByRole('row', { name: /reports\.nightly/ })
    const last = within(row).getByRole('link', { name: 'Last run of reports.nightly: Running' })
    expect(last.getAttribute('href')).toBe(`/jobs/workflows/${workflow}`)
    expect(row.textContent).toContain('Workflow')
  })

  it('offers the workflow that Run now on a recurring workflow started', async () => {
    const actor = user()
    const job = cronJob({ startsWorkflow: true })
    const occurrence = '0c000000-0000-0000-0000-000000000005'
    const workflow = 'f0000000-0000-0000-0000-000000000002'
    open(
      {
        cronJobs: [job],
        extra: (request) =>
          request.method === 'POST' && request.path === 'jobs/commands/jobs.run-now'
            ? {
                rows: [
                  {
                    id: job.id,
                    outcome: 'done',
                    reason: occurrence,
                    created: { module: 'jobs', kind: 'workflow', id: workflow },
                  },
                ],
              }
            : undefined,
      },
      { path: `cron-jobs/${job.id}` },
    )

    const runNow = await screen.findByRole('button', { name: 'Run now' })
    await waitFor(() => expect(runNow.getAttribute('aria-disabled')).toBeNull())
    await actor.click(runNow)

    const link = await screen.findByRole('link', { name: 'Open the new workflow' })
    expect(link.getAttribute('href')).toBe(`/jobs/workflows/${workflow}`)
    expect(screen.queryByRole('link', { name: 'Open the new run' })).toBeNull()
  })

  it('leaves the last run blank for a job that never ran', async () => {
    open({ cronJobs: [cronJob()] }, { path: 'cron-jobs' })

    const row = await screen.findByRole('row', { name: /reports\.nightly/ })
    expect(screen.getByRole('columnheader', { name: 'Last run' })).toBeTruthy()
    expect(within(row).queryByRole('link', { name: /^Last run of/ })).toBeNull()
    expect(row.textContent).not.toMatch(/Succeeded|Failed|In progress|ago/)
  })

  it('reads the list again once an occurrence ends, and shows the new last run', async () => {
    const job = cronJob()
    const running = run('InProgress', { kind: 'CronJobOccurrence', cronJobId: job.id })
    const cronJobs: CronJob[] = [{ ...job, lastRun: { id: running.id, status: 'InProgress' } }]
    const view = open({ cronJobs }, { path: 'cron-jobs' })

    const row = await screen.findByRole('row', { name: /reports\.nightly/ })
    expect(within(row).getByRole('link', { name: 'Last run of reports.nightly: In progress' })).toBeTruthy()

    cronJobs[0] = { ...job, lastRun: { id: running.id, status: 'Succeeded', executedAt: '2026-11-05T09:47:30Z' } }
    act(() => view.stream.push('change', change({ ...running, status: 'Succeeded', version: '2' })))
    await act(() => vi.advanceTimersByTimeAsync(1_000))

    const succeeded = await within(row).findByRole('link', { name: 'Last run of reports.nightly: Succeeded' })
    expect(succeeded.closest('[role="gridcell"]')?.textContent).toBe('Succeeded · 12 min. ago')
  })

  it('reads recurring jobs once on first visit and refreshes Last run after returning from Dashboard', async () => {
    const job = cronJob()
    const running = run('InProgress', { kind: 'CronJobOccurrence', cronJobId: job.id })
    const cronJobs: CronJob[] = [{ ...job, lastRun: { id: running.id, status: 'InProgress' } }]
    const view = open({ cronJobs }, { path: 'cron-jobs' })

    const row = await screen.findByRole('row', { name: /reports\.nightly/ })
    expect(within(row).getByRole('link', { name: 'Last run of reports.nightly: In progress' })).toBeTruthy()
    expect(view.requests.filter((request) => request.path === 'jobs/cron-jobs')).toHaveLength(1)

    // Dashboard keeps jobs.cron-job subscribed, so returning does not trigger a topic resubscribe.
    await act(() => view.navigate(''))
    await screen.findByRole('heading', { level: 1, name: 'Dashboard' })

    cronJobs[0] = { ...job, lastRun: { id: running.id, status: 'Succeeded', executedAt: '2026-11-05T09:47:30Z' } }

    await act(() => view.navigate('cron-jobs'))
    const returnedRow = await screen.findByRole('row', { name: /reports\.nightly/ })
    const succeeded = await within(returnedRow).findByRole('link', { name: 'Last run of reports.nightly: Succeeded' })
    expect(succeeded.closest('[role="gridcell"]')?.textContent).toBe('Succeeded · 12 min. ago')
  })

  it('does not read the list again for a run change that moves no last run', async () => {
    const job = cronJob()
    const running = run('InProgress', { kind: 'CronJobOccurrence', cronJobId: job.id })
    const view = open(
      { cronJobs: [{ ...job, lastRun: { id: running.id, status: 'InProgress' } }] },
      { path: 'cron-jobs' },
    )

    await screen.findByRole('row', { name: /reports\.nightly/ })
    const listed = () => view.requests.filter((request) => request.path === 'jobs/cron-jobs').length
    const before = listed()

    act(() => {
      // The shown occurrence reporting progress, an occurrence still waiting, and a time job.
      view.stream.push('change', change({ ...running, progressPercent: 40, version: '2' }))
      view.stream.push('change', change(run('Idle', { kind: 'CronJobOccurrence', cronJobId: job.id })))
      view.stream.push('change', change(run('Succeeded')))
    })
    await act(() => vi.advanceTimersByTimeAsync(1_100))

    expect(listed()).toBe(before)
  })

  it('shows how each job’s function ran in the last 24 hours, its failed runs opening that function’s failed list', async () => {
    const actor = user()
    const view = open(
      {
        cronJobs: [
          cronJob(),
          cronJob({ id: 'c0000000-0000-0000-0000-000000000002', function: 'mail.send' }),
          cronJob({ id: 'c0000000-0000-0000-0000-000000000003', function: 'export.ledger' }),
          // No live node registers this one's function, so the server serves no counts for it.
          cronJob({ id: 'c0000000-0000-0000-0000-000000000004', function: 'legacy.sweep' }),
        ],
        functions: [
          jobFunction({ name: 'reports.nightly', succeeded: 1234, failed: 2 }),
          jobFunction({ name: 'mail.send', failed: 3 }),
          jobFunction({ name: 'export.ledger' }),
        ],
      },
      { path: 'cron-jobs' },
    )

    // The counts cover every run of the function, so the header names the function, never this recurring job.
    expect(await screen.findByRole('columnheader', { name: 'Function runs, 24 h' })).toBeTruthy()
    const nightly = screen.getByRole('row', { name: /reports\.nightly/ })
    const failed = await within(nightly).findByRole('link', { name: '2 failed runs of reports.nightly' })
    expect(failed.closest('[title]')?.textContent).toBe('1,234 succeeded · 2 failed')
    expect(failed.getAttribute('href')).toBe('/jobs/runs?status=Failed&function=reports.nightly')

    // A zero part is left out, and a function with no run in the window, or no served counts, shows nothing.
    const mail = within(screen.getByRole('row', { name: /mail\.send/ })).getByRole('link', {
      name: '3 failed runs of mail.send',
    })
    expect(mail.closest('[title]')?.textContent).toBe('3 failed')
    expect(screen.getByRole('row', { name: /export\.ledger/ }).textContent).not.toMatch(/succeeded|failed/)
    expect(screen.getByRole('row', { name: /legacy\.sweep/ }).textContent).not.toMatch(/succeeded|failed/)

    await actor.click(failed)

    await waitFor(() =>
      expect(`${view.location().pathname}${view.location().search}`).toBe(
        '/jobs/runs?status=Failed&function=reports.nightly',
      ),
    )
  })

  it('leaves the function runs blank when the functions do not answer, with no error in the list', async () => {
    const view = open(
      {
        cronJobs: [cronJob()],
        extra: (request) => {
          if (request.path === 'jobs/functions') {
            throw new DashboardApiError(503, 'The Jobs store did not answer. Try again.')
          }

          return undefined
        },
      },
      { path: 'cron-jobs' },
    )

    const row = await screen.findByRole('row', { name: /reports\.nightly/ })
    await waitFor(() => expect(view.requests.some((request) => request.path === 'jobs/functions')).toBe(true))
    await act(() => vi.advanceTimersByTimeAsync(50))

    expect(screen.getByRole('columnheader', { name: 'Function runs, 24 h' })).toBeTruthy()
    expect(row.textContent).not.toMatch(/succeeded|failed/)
    expect(screen.queryByRole('alert')).toBeNull()
  })

  it('opens a job in the docked panel, with Run now on a paused job disabled with the server’s reason', async () => {
    const actor = user()
    const job = cronJob({ isPaused: true })
    const view = open({ cronJobs: [job] }, { path: 'cron-jobs' })

    await actor.click(await screen.findByRole('row', { name: /reports\.nightly/ }))

    const panel = await screen.findByRole('region', { name: `Cron job ${job.id}` })
    expect(view.location().search).toBe(`?open=${job.id}`)
    const runNow = within(panel).getByRole('button', { name: 'Run now' })
    await waitFor(() => expect(described(runNow)).toBe('Paused — resume first'))
    expect(runNow.getAttribute('aria-disabled')).toBe('true')
    expect(within(panel).getByRole('button', { name: 'Resume' })).toBeTruthy()
  })

  it('draws the cron job’s occurrences per day over the occurrence list, each running one with its progress', async () => {
    const actor = user()
    const job = cronJob()
    const occurrences = [
      run('InProgress', {
        kind: 'CronJobOccurrence',
        cronJobId: job.id,
        scheduledAt: '2026-11-05T09:30:00Z',
        progressPercent: 62.5,
        progressMessage: 'step 25 of 40',
      }),
      run('Failed', { kind: 'CronJobOccurrence', cronJobId: job.id, scheduledAt: '2026-11-05T08:30:00Z' }),
    ]
    const view = open({ cronJobs: [job], runs: occurrences }, { path: `cron-jobs?open=${job.id}` })

    await actor.click(await screen.findByRole('tab', { name: 'Occurrences' }))
    const panel = screen.getByRole('region', { name: `Cron job ${job.id}` })

    // The fake server counts no occurrence in the range, so the chart says so instead of drawing empty axes.
    expect(await within(panel).findByText('No occurrences in this range')).toBeTruthy()
    expect(view.requests.find((request) => request.path === 'jobs/series/daily')?.query).toEqual({
      from: '2026-10-30',
      to: '2026-11-12',
      zone: 'UTC',
      cronJobId: job.id,
    })
    const list = within(panel).getByRole('region', { name: 'Occurrences' })
    expect(
      within(list)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual([expect.stringContaining('In progress'), expect.stringContaining('Failed')])
    expect(
      within(list).getByRole('progressbar', { name: 'Progress of billing.charge' }).getAttribute('aria-valuetext'),
    ).toBe('62.5 % · step 25 of 40')
    const read = view.requests.find((request) => request.path === 'jobs/runs' && request.query?.from)
    expect(read?.query).toMatchObject({ cronJobId: job.id, from: expect.stringMatching(/^2026-11-04T10:00:/) })
  })

  it('disables Delete while an occurrence runs, with the server’s reason', async () => {
    const job = cronJob()
    open(
      { cronJobs: [job], runs: [run('InProgress', { kind: 'CronJobOccurrence', cronJobId: job.id })] },
      { path: `cron-jobs/${job.id}` },
    )

    const remove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(described(remove)).toBe('Running — wait or cancel the occurrence'))
    expect(remove.getAttribute('aria-disabled')).toBe('true')
  })

  it('disables Delete for a viewer with the permission it needs', async () => {
    const job = cronJob()
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}`, permissions: { canOperate: false } })

    const remove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(described(remove)).toBe('Needs operate permission'))
  })

  it.each([
    ['page', (id: string) => `cron-jobs/${id}`],
    ['docked panel', (id: string) => `cron-jobs?open=${id}`],
  ])(
    'confirms a delete on the %s with the stored occurrence count, and shows how many went with it',
    async (_, path) => {
      const actor = user()
      const job = cronJob()
      const cronJobs = [job]
      const view = open(
        {
          cronJobs,
          runs: [
            run('Succeeded', { kind: 'CronJobOccurrence', cronJobId: job.id }),
            run('Idle', { kind: 'CronJobOccurrence', cronJobId: job.id }),
          ],
          extra: (request) =>
            request.method === 'POST' && request.path === 'jobs/commands/jobs.delete-cron'
              ? (cronJobs.splice(0),
                { rows: [{ id: job.id, outcome: 'done', reason: '12 stored occurrences removed' }] })
              : undefined,
        },
        { path: path(job.id) },
      )

      const remove = await screen.findByRole('button', { name: 'Delete' })
      await waitFor(() => expect(remove.getAttribute('aria-disabled')).toBeNull())
      await actor.click(remove)
      const dialog = await screen.findByRole('alertdialog')
      expect(within(dialog).getByText('2 stored occurrences go with it')).toBeTruthy()
      await actor.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Replaced by a new schedule')
      await actor.click(within(dialog).getByRole('button', { name: 'Delete cron job' }))

      expect(await screen.findByText('Deleted: 12 stored occurrences removed')).toBeTruthy()

      // The server announces the removal; the page then finds the job gone and still says what went with it.
      view.stream.push('change', {
        module: 'jobs',
        kind: 'cron-job',
        id: job.id,
        topic: 'jobs.cron-job',
        version: '9223372036854775807',
        projection: null,
      })
      expect(await screen.findByText('This recurring job no longer exists.')).toBeTruthy()
      expect(screen.getByText('Deleted: 12 stored occurrences removed')).toBeTruthy()
      expect(view.requests.find((request) => request.path === 'jobs/commands/jobs.delete-cron')?.body).toMatchObject({
        ids: [job.id],
        reason: 'Replaced by a new schedule',
      })
    },
  )

  it('says the open recurring job no longer exists once it is deleted', async () => {
    const job = cronJob()
    const cronJobs = [job]
    const view = open({ cronJobs }, { path: `cron-jobs?open=${job.id}` })
    await screen.findByRole('tab', { name: 'Occurrences' })

    cronJobs.length = 0
    act(() =>
      view.stream.push('change', {
        module: 'jobs',
        kind: 'cron-job',
        id: job.id,
        topic: 'jobs.cron-job',
        version: '9223372036854775807',
        projection: null,
      }),
    )

    expect(await screen.findByText('This recurring job no longer exists.')).toBeTruthy()
  })

  it('counts the stored occurrences again after a run change that carries no projection', async () => {
    const actor = user()
    const job = cronJob()
    const runs = [run('Succeeded', { kind: 'CronJobOccurrence', cronJobId: job.id })]
    const view = open({ cronJobs: [job], runs }, { path: `cron-jobs/${job.id}` })

    const remove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(remove.getAttribute('aria-disabled')).toBeNull())
    const counted = () =>
      view.requests.filter((request) => request.path === 'jobs/runs' && request.query?.limit === '1').length
    const before = counted()

    // The stream drops the projection when the row must be read again, so nothing names the cron job it belongs to.
    const added = run('Idle', { kind: 'CronJobOccurrence', cronJobId: job.id })
    runs.push(added)
    act(() => view.stream.push('change', { ...change(added), projection: null }))
    await act(() => vi.advanceTimersByTimeAsync(1_000))
    await waitFor(() => expect(counted()).toBeGreaterThan(before))

    await actor.click(remove)
    expect(within(await screen.findByRole('alertdialog')).getByText('2 stored occurrences go with it')).toBeTruthy()
  })

  it('holds runs live on the Schedule tab and re-reads stored occurrences on first visit once and on return', async () => {
    const actor = user()
    const job = cronJob()
    const runs = [run('Succeeded', { kind: 'CronJobOccurrence', cronJobId: job.id })]
    const view = open({ cronJobs: [job], runs }, { path: `cron-jobs/${job.id}` })

    const remove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(remove.getAttribute('aria-disabled')).toBeNull())
    const counted = () =>
      view.requests.filter(
        (request) =>
          request.path === 'jobs/runs' && request.query?.cronJobId === job.id && request.query?.limit === '1',
      ).length
    expect(counted()).toBe(1)
    expect(view.stream.topics()).toContain('jobs.run')

    // While staying on the default Schedule tab, a new occurrence updates the delete dialog count.
    const second = run('Succeeded', { kind: 'CronJobOccurrence', cronJobId: job.id })
    runs.push(second)
    act(() => view.stream.push('change', change(second)))
    await act(() => vi.advanceTimersByTimeAsync(1_000))

    await actor.click(remove)
    const firstDialog = await screen.findByRole('alertdialog')
    expect(within(firstDialog).getByText('2 stored occurrences go with it')).toBeTruthy()
    await actor.click(within(firstDialog).getByRole('button', { name: 'Back' }))

    // Leave the cron job page while another occurrence is stored, then return: Delete shows the fresh count.
    await act(() => view.navigate('nodes'))
    runs.push(run('Succeeded', { kind: 'CronJobOccurrence', cronJobId: job.id }))
    await act(() => view.navigate(`cron-jobs/${job.id}`))

    const backRemove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(backRemove.getAttribute('aria-disabled')).toBeNull())
    await actor.click(backRemove)
    expect(within(await screen.findByRole('alertdialog')).getByText('3 stored occurrences go with it')).toBeTruthy()
  })

  it('counts the stored occurrences once for a burst of run changes, after it settles', async () => {
    const job = cronJob()
    const view = open({ cronJobs: [job], runs: [] }, { path: `cron-jobs/${job.id}` })

    const remove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(remove.getAttribute('aria-disabled')).toBeNull())
    const counted = () =>
      view.requests.filter(
        (request) =>
          request.path === 'jobs/runs' && request.query?.cronJobId === job.id && request.query?.limit === '1',
      ).length
    const before = counted()

    act(() => {
      for (let index = 0; index < 5; index++) {
        view.stream.push('change', change(run('Idle', { kind: 'CronJobOccurrence', cronJobId: job.id })))
      }
    })
    await act(() => vi.advanceTimersByTimeAsync(900))
    expect(counted()).toBe(before)

    await act(() => vi.advanceTimersByTimeAsync(100))
    await waitFor(() => expect(counted()).toBe(before + 1))
  })

  it('does not count the stored occurrences again for another cron job’s run', async () => {
    const job = cronJob()
    const view = open({ cronJobs: [job], runs: [] }, { path: `cron-jobs/${job.id}` })

    const remove = await screen.findByRole('button', { name: 'Delete' })
    await waitFor(() => expect(remove.getAttribute('aria-disabled')).toBeNull())
    const counted = () =>
      view.requests.filter(
        (request) =>
          request.path === 'jobs/runs' && request.query?.cronJobId === job.id && request.query?.limit === '1',
      ).length
    const before = counted()

    act(() => view.stream.push('change', change(run('Idle', { kind: 'CronJobOccurrence', cronJobId: 'another' }))))
    await act(() => vi.advanceTimersByTimeAsync(50))

    expect(counted()).toBe(before)
  })

  it('does not carry an expression typed for one job into the next one opened', async () => {
    const actor = user()
    const first = cronJob({ description: 'Nightly report' })
    const second = cronJob({
      id: 'c0000000-0000-0000-0000-000000000002',
      function: 'reports.cleanup',
      description: 'Nightly cleanup',
    })
    const view = open(
      {
        cronJobs: [first, second],
        extra: (request) =>
          request.path === 'jobs/cron-preview' && request.query?.expression === '61 * * * *'
            ? { timeZoneId: 'Europe/Berlin', nextFires: [], validationMessage: 'Minute 61 is out of range (0-59).' }
            : undefined,
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('row', { name: /reports\.nightly/ }))
    const field = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(field)
    await actor.type(field, '61 * * * *')
    await actor.click(screen.getByRole('row', { name: /reports\.cleanup/ }))

    await screen.findByRole('region', { name: `Cron job ${second.id}` })
    expect((screen.getByRole('textbox', { name: 'Expression' }) as HTMLInputElement).value).toBe('0 2 * * *')
    expect(view.requests.some((request) => request.method === 'POST')).toBe(false)
  })

  it('opens the add recurring job form in the panel and opens the job it created', async () => {
    const actor = user()
    const jobs: CronJob[] = []
    const created = cronJob({ id: 'c0000000-0000-0000-0000-00000000000a' })
    const view = open(
      {
        cronJobs: jobs,
        extra: (request) => {
          if (request.method === 'POST' && request.path === 'jobs/cron-jobs') {
            jobs.push(created)

            return { id: created.id }
          }

          return undefined
        },
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('button', { name: 'Add recurring job' }))
    const form = await screen.findByRole('region', { name: 'Add recurring job' })
    await actor.selectOptions(within(form).getByRole('combobox', { name: 'Function' }), 'billing.charge')
    await actor.type(within(form).getByRole('textbox', { name: /Expression/ }), '0 2 * * *')
    await actor.click(within(form).getByRole('button', { name: 'Create recurring job' }))

    expect(await screen.findByRole('region', { name: `Cron job ${created.id}` })).toBeTruthy()
    expect(view.location().search).toBe(`?open=${created.id}`)
  })

  it('sends the retries and retry delays chosen for a recurring job', async () => {
    const actor = user()
    const jobs: CronJob[] = []
    const created = cronJob({ id: 'c0000000-0000-0000-0000-00000000000b' })
    const view = open(
      {
        cronJobs: jobs,
        extra: (request) => {
          if (request.method === 'POST' && request.path === 'jobs/cron-jobs') {
            jobs.push(created)

            return { id: created.id }
          }

          return undefined
        },
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('button', { name: 'Add recurring job' }))
    const form = await screen.findByRole('region', { name: 'Add recurring job' })
    await actor.selectOptions(within(form).getByRole('combobox', { name: 'Function' }), 'billing.charge')
    await actor.type(within(form).getByRole('textbox', { name: /Expression/ }), '0 2 * * *')
    const retries = within(form).getByRole('textbox', { name: 'Retries' })
    await actor.clear(retries)
    await actor.type(retries, '2')
    await actor.type(within(form).getByRole('textbox', { name: /Retry delays/ }), '15, 45')
    await actor.click(within(form).getByRole('button', { name: 'Create recurring job' }))

    await screen.findByRole('region', { name: `Cron job ${created.id}` })
    expect(
      view.requests.find((request) => request.path === 'jobs/cron-jobs' && request.method === 'POST')?.body,
    ).toMatchObject({
      retries: 2,
      retryDelaySeconds: [15, 45],
    })
  })

  it('shows culture and UI culture on a cron job page when configured', async () => {
    const job = cronJob({ culture: 'de-DE', uiCulture: 'ar-EG' })
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}` })

    expect(await screen.findByText('de-DE')).toBeTruthy()
    expect(screen.getByText('ar-EG')).toBeTruthy()
  })

  it('opens a cron job whose time zone the browser does not know, keeps its id visible, and renders its fires', async () => {
    const job = cronJob({ timeZoneId: 'Egypt Standard Time', nextFires: fires })
    open({ cronJobs: [job] }, { path: `cron-jobs/${job.id}` })

    const zone = await screen.findByRole('textbox', { name: 'Time zone' })
    expect(zone).toHaveProperty('value', 'Egypt Standard Time')
    const list = await screen.findByRole('list', { name: 'Next fires, Egypt Standard Time' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(5)
  })

  it('previews a recurring job in the add form when the server returns a time zone the browser does not know', async () => {
    const actor = user()
    open(
      {
        extra: (request) =>
          request.path === 'jobs/cron-preview'
            ? {
                timeZoneId: 'Egypt Standard Time',
                reading: 'At 02:00',
                nextFires: ['2026-11-06T00:00:00Z'],
              }
            : undefined,
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('button', { name: 'Add recurring job' }))
    const form = await screen.findByRole('region', { name: 'Add recurring job' })
    await actor.type(within(form).getByRole('textbox', { name: /Expression/ }), '0 2 * * *')

    const list = await within(form).findByRole('list', { name: 'Next fires, Egypt Standard Time' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(1)
  })

  it('commits a valid zone with the stored expression after an invalid expression was refused', async () => {
    const actor = user()
    const job = cronJob({ timeZoneId: 'Europe/Berlin' })
    const view = open(
      {
        cronJobs: [job],
        extra: (request) => {
          if (request.path === 'jobs/cron-preview' && request.query?.expression === '61 * * * *') {
            return {
              timeZoneId: 'Europe/Berlin',
              nextFires: [],
              validationMessage: 'Minute 61 is out of range (0-59).',
            }
          }

          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.edit-cron') {
            return { rows: [{ id: job.id, outcome: 'done' }] }
          }

          return undefined
        },
      },
      { path: `cron-jobs/${job.id}` },
    )

    const expression = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(expression)
    await actor.type(expression, '61 * * * *{Enter}')
    expect((await screen.findByRole('alert')).textContent).toBe('Minute 61 is out of range (0-59).')

    const zone = screen.getByRole('textbox', { name: 'Time zone' })
    await actor.clear(zone)
    await actor.type(zone, 'UTC{Enter}')

    await waitFor(() =>
      expect(view.requests.find((request) => request.path === 'jobs/commands/jobs.edit-cron')?.body).toMatchObject({
        ids: [job.id],
        arguments: { expression: '0 2 * * *', timeZoneId: 'UTC' },
      }),
    )
  })

  it('keeps both sequential edits before stream arrival and preserves another operator’s expression', async () => {
    const actor = user()
    const stored = cronJob({ expression: '0 2 * * *', timeZoneId: 'Europe/Berlin' })
    const edits: unknown[] = []
    open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === `jobs/cron-jobs/${stored.id}`) {
            return { ...stored }
          }

          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.edit-cron') {
            const args = (request.body as { arguments: { expression: string; timeZoneId?: string } }).arguments
            edits.push(args)
            stored.expression = args.expression
            stored.timeZoneId = args.timeZoneId ?? ''

            return { rows: [{ id: stored.id, outcome: 'done' }] }
          }

          return undefined
        },
      },
      { path: `cron-jobs/${stored.id}` },
    )

    const expression = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(expression)
    await actor.type(expression, '0 3 * * *{Enter}')
    await waitFor(() => expect(edits).toHaveLength(1))

    // Commit a zone edit before the first edit's stream change arrives.
    const zone = screen.getByRole('textbox', { name: 'Time zone' })
    await actor.clear(zone)
    await actor.type(zone, 'UTC{Enter}')
    await waitFor(() => expect(edits).toHaveLength(2))
    expect(edits[1]).toEqual({ expression: '0 3 * * *', timeZoneId: 'UTC' })

    // Another operator changes the expression on the server before we edit the zone.
    stored.expression = '*/10 * * * *'
    await actor.clear(zone)
    await actor.type(zone, 'America/New_York{Enter}')
    await waitFor(() => expect(edits).toHaveLength(3))
    expect(edits[2]).toEqual({ expression: '*/10 * * * *', timeZoneId: 'America/New_York' })
  })

  it('re-requests previews for repeated expressions and reports preview failures in the form and inline fields', async () => {
    const actor = user()
    let failPreview = false
    const view = open(
      {
        cronJobs: [cronJob({ timeZoneId: 'Europe/Berlin' })],
        extra: (request) => {
          if (request.path === 'jobs/cron-preview') {
            if (failPreview) {
              throw new DashboardApiError(500, 'Preview service unavailable.')
            }

            return {
              timeZoneId: 'Europe/Berlin',
              reading: `Reading ${request.query?.expression}`,
              nextFires: ['2026-11-06T01:00:00Z'],
            }
          }

          return undefined
        },
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('button', { name: 'Add recurring job' }))
    const form = await screen.findByRole('region', { name: 'Add recurring job' })
    const expression = within(form).getByRole('textbox', { name: /Expression/ })

    await actor.type(expression, '0 2 * * *')
    await within(form).findByText('Reading 0 2 * * *')
    await actor.clear(expression)
    await actor.type(expression, '0 3 * * *')
    await within(form).findByText('Reading 0 3 * * *')
    await actor.clear(expression)
    await actor.type(expression, '0 2 * * *')
    await waitFor(() =>
      expect(
        view.requests.filter(
          (request) => request.path === 'jobs/cron-preview' && request.query?.expression === '0 2 * * *',
        ).length,
      ).toBe(2),
    )

    failPreview = true
    await actor.clear(expression)
    await actor.type(expression, '0 4 * * *')
    expect(await within(form).findByText('Preview service unavailable.')).toBeTruthy()

    failPreview = false
    await actor.click(within(form).getByRole('button', { name: 'Retry' }))
    expect(await within(form).findByText('Reading 0 4 * * *')).toBeTruthy()

    // Inline field preview also reports a 500 failure instead of staying blank.
    await actor.click(within(form).getByRole('button', { name: 'Cancel' }))
    await actor.click(await screen.findByRole('row', { name: /reports\.nightly/ }))
    failPreview = true
    const inlineExpression = await screen.findByRole('textbox', { name: 'Expression' })
    await actor.clear(inlineExpression)
    await actor.type(inlineExpression, '0 5 * * *')
    await act(() => vi.advanceTimersByTimeAsync(300))
    expect(await screen.findByText('Preview service unavailable.')).toBeTruthy()
  })

  it('shows a kept error and retry in the recurring jobs panel when the detail read fails with a 500', async () => {
    const actor = user()
    const job = cronJob({ nextFires: fires.slice(0, 2) })
    let failDetail = true

    open(
      {
        cronJobs: [job],
        extra: (request) => {
          if (request.method === 'GET' && request.path === `jobs/cron-jobs/${job.id}`) {
            if (failDetail) {
              throw new DashboardApiError(500, 'Store unavailable')
            }
            return job
          }
          return undefined
        },
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('row', { name: /reports\.nightly/ }))
    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toContain('Store unavailable')
    expect(alert.textContent).toContain('What is shown is from the last successful read.')

    const panel = screen.getByRole('region', { name: `Cron job ${job.id}` })
    expect(within(panel).getByText('Nightly report')).toBeTruthy()
    expect(within(panel).getByText('The next fires could not be read.')).toBeTruthy()
    expect(within(panel).queryByText('No fires scheduled.')).toBeNull()

    failDetail = false
    await actor.click(screen.getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    expect(within(panel).queryByText('The next fires could not be read.')).toBeNull()
    expect(within(panel).getAllByRole('listitem')).toHaveLength(2)
  })

  it('follows live stream changes on a cron job page opened with uppercase GUID and matches undashed ?open= in the list', async () => {
    const canonicalId = 'c0000000-0000-0000-0000-000000000001'
    const upperId = canonicalId.toUpperCase()
    const undashedId = canonicalId.replaceAll('-', '')
    let current = cronJob({ id: canonicalId, isPaused: false, nextFires: fires.slice(0, 2), version: '1' })

    const view = open(
      {
        cronJobs: [current],
        extra: (request) => {
          if (
            request.method === 'GET' &&
            (request.path === `jobs/cron-jobs/${canonicalId}` ||
              request.path === `jobs/cron-jobs/${upperId}` ||
              request.path === `jobs/cron-jobs/${undashedId}`)
          ) {
            return current
          }
          return undefined
        },
      },
      { path: `cron-jobs/${upperId}` },
    )

    const page = await screen.findByRole('region', { name: `Cron job ${canonicalId}` })
    expect(within(page).getByText('Active')).toBeTruthy()

    // Live change arrives with canonical lowercase dashed GUID.
    current = { ...current, isPaused: true, version: '2' }
    act(() =>
      view.stream.push('change', {
        module: 'jobs',
        kind: 'cron-job',
        topic: 'jobs.cron-job',
        id: canonicalId,
        version: '2',
        projection: { ...current, nextFires: undefined },
      }),
    )

    await waitFor(() => expect(within(page).getAllByText('Paused').length).toBeGreaterThan(0))

    // Opening the list with an undashed ?open= id matches the row in the list and requests the canonical id.
    await act(() => view.navigate(`cron-jobs?open=${undashedId}`))
    const panel = await screen.findByRole('region', { name: `Cron job ${canonicalId}` })
    expect(within(panel).getByText('Nightly report')).toBeTruthy()
    expect(view.requests.some((request) => request.path === `jobs/cron-jobs/${undashedId}`)).toBe(false)
  })
})
