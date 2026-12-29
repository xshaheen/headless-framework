import { Button } from '@headless/dashboard-sdk/components'
import { useOperations, type CommandDefinition } from '@headless/dashboard-sdk/commands'
import { DashboardApiError, listKey, useDashboardList, type ApiRequest } from '@headless/dashboard-sdk/data'
import { useQueryClient } from '@headless/dashboard-sdk/query'
import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import type { BootstrapState } from '../src/bootstrap.ts'
import { chunkUrl, moduleFiles, moduleManifest, shellState } from './fixtures/modules.tsx'
import { emptyAggregates, renderShell, type ApiHandler } from './harness.tsx'

const requeue: CommandDefinition = {
  id: 'requeue',
  label: 'Requeue',
  objectKind: 'run',
  permission: 'operate',
  confirmation: 'confirm',
  typedConfirmationAbove: 100,
  requiresReason: true,
  supportsFilter: true,
  arguments: { type: 'object', required: [], properties: {} },
  canRun: true,
}

function StartOperation() {
  const { start } = useOperations()

  return (
    <Button
      onPress={() => start({ module: 'diag', command: requeue, filter: { status: 'failed' }, noun: 'failed runs' })}
    >
      Requeue all failed runs
    </Button>
  )
}

/** Answers matchMedia as a window `width` pixels wide would. */
function atWidth(width: number) {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches: width <= Number(/max-width:\s*(\d+)px/.exec(query)?.[1] ?? Infinity),
    media: query,
    addEventListener: () => undefined,
    removeEventListener: () => undefined,
  }))
}

/** Jobs and Platform as two products, in the dashboard's product order, with the Jobs sidebar's state counts. */
function twoProducts(): BootstrapState {
  const jobs = moduleManifest('jobs', { displayName: 'Jobs', objectKinds: { run: {} } })
  const audit = moduleManifest('audit', { displayName: 'Audit' })

  return {
    ...shellState([jobs, audit]),
    products: [
      {
        id: 'jobs',
        label: 'Jobs',
        modules: ['jobs'],
        sections: [
          {
            module: 'jobs',
            label: 'States',
            entries: [
              {
                id: 'jobs.nav.failed',
                label: 'Failed',
                route: 'runs?status=Failed',
                state: 'fail',
                countKey: 'Failed',
              },
              { id: 'jobs.nav.queued', label: 'Queued', route: 'runs?status=Queued', state: 'enq', countKey: 'Queued' },
              { id: 'jobs.nav.runs', label: 'All runs', route: 'runs', icon: 'runs' },
            ],
          },
        ],
      },
      { id: 'platform', label: 'Platform', modules: ['audit'], sections: [{ module: 'audit', entries: [] }] },
    ],
  }
}

/** Jobs, Cluster, and Platform as three products, one module each, for the Attention popover's sections. */
function threeProducts(): BootstrapState {
  const jobs = moduleManifest('jobs', { displayName: 'Jobs' })
  const cluster = moduleManifest('cluster', { displayName: 'Cluster' })
  const audit = moduleManifest('audit', { displayName: 'Audit' })

  return {
    ...shellState([jobs, cluster, audit]),
    products: [
      { id: 'jobs', label: 'Jobs', modules: ['jobs'], sections: [{ module: 'jobs', entries: [] }] },
      { id: 'cluster', label: 'Cluster', modules: ['cluster'], sections: [{ module: 'cluster', entries: [] }] },
      { id: 'platform', label: 'Platform', modules: ['audit'], sections: [{ module: 'audit', entries: [] }] },
    ],
  }
}

/** One attention item as the server sends it; `kind` is left out unless the test names one. */
function attentionItem(id: string, title: string, overrides: Record<string, unknown> = {}) {
  return { id, groupKey: id, title, severity: 'warning', count: 1, capped: false, ...overrides }
}

/** The names of the Attention popover's regions, in order. */
async function attentionRegions(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: /^Attention/ }))
  const popover = await screen.findByRole('dialog', { name: 'Attention' })
  await within(popover).findAllByRole('region')

  return {
    popover,
    names: within(popover)
      .getAllByRole('region')
      .map((region) => region.getAttribute('aria-label')),
  }
}

afterEach(async () => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  await restoreRealTimers()
  localStorage.clear()
})

describe('shell layout', () => {
  it('keeps the Operation running across navigation, with Stop in view and the leave warning armed', async () => {
    const user = userEvent.setup()
    const modules = [moduleManifest('diag', { displayName: 'Diagnostics' })]
    const files = { ...moduleFiles(modules), [chunkUrl('diag', 'runs')]: { default: StartOperation } }
    let release: () => void = () => undefined
    let chunks = 0

    const shell = renderShell(shellState(modules), {
      path: '/diag/runs',
      files,
      api: async (request) => {
        if (request.path.endsWith('/confirm')) {
          return {
            operationId: 'op1',
            count: 3,
            confirmation: 'confirm',
            sample: [],
            token: 't',
            expiresAt: '',
            chunkSize: 1,
          }
        }

        if (request.path.endsWith('/chunks')) {
          chunks++

          if (chunks === 2) {
            // Hold the second chunk until the test has navigated away.
            await new Promise<void>((resolve) => {
              release = resolve
            })
          }

          return {
            operationId: 'op1',
            rows: [{ id: `r${chunks}`, outcome: 'done' }],
            nextCursor: chunks < 3 ? `c${chunks}` : null,
            done: chunks >= 3,
          }
        }

        return emptyAggregates(request)
      },
    })

    await user.click(await screen.findByRole('button', { name: 'Requeue all failed runs' }))
    await user.type(screen.getByRole('textbox', { name: /Reason/ }), 'card processor recovered')
    await user.click(screen.getByRole('button', { name: 'Count rows' }))
    await user.click(await screen.findByRole('button', { name: 'Requeue 3 failed runs' }))

    const panel = await screen.findByRole('group', { name: 'Requeue failed runs' })
    await waitFor(() => expect(chunks).toBe(2))

    const unload = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(unload)
    expect(unload.defaultPrevented).toBe(true)

    await user.click(within(screen.getByRole('navigation', { name: 'Jobs' })).getByRole('link', { name: 'Settings' }))
    expect(await screen.findByRole('heading', { name: 'Diagnostics settings view' })).toBeTruthy()
    expect(within(panel).getByRole('button', { name: 'Stop' })).toBeTruthy()

    release()
    await waitFor(() => expect(chunks).toBe(3))
    expect(
      await within(screen.getByRole('group', { name: /Requeue failed runs/ })).findByText(/Completed/),
    ).toBeTruthy()
    expect(shell.router.state.location.pathname).toBe('/diag/settings')
  })

  it('shows one tab per registered product, in the product order, the current one marked', async () => {
    renderShell(twoProducts(), { path: '/audit/runs', files: moduleFiles(twoProducts().modules) })

    const tabs = within(await screen.findByRole('navigation', { name: 'Products' })).getAllByRole('link')
    await waitFor(() =>
      expect(tabs.map((tab) => tab.textContent)).toEqual([
        'JobsJobs, nothing needs attention',
        'PlatformPlatform, nothing needs attention',
      ]),
    )
    expect(tabs[1]!.getAttribute('aria-current')).toBe('page')
    expect(tabs[0]!.getAttribute('aria-current')).toBeNull()
  })

  it('marks a development-only product’s tab with a DEV badge and says so in its name, and no other tab', async () => {
    const state = twoProducts()
    const inbox = moduleManifest('inbox', { displayName: 'Inbox' })
    const withInbox: BootstrapState = {
      ...state,
      modules: [...state.modules, inbox],
      products: [
        ...state.products,
        {
          id: 'dev-inbox',
          label: 'Dev inbox',
          developmentOnly: true,
          modules: ['inbox'],
          sections: [{ module: 'inbox', entries: [] }],
        },
      ],
    }
    renderShell(withInbox, { path: '/jobs/runs', files: moduleFiles(withInbox.modules) })

    const tab = await screen.findByRole('link', { name: 'Dev inbox, development only, nothing needs attention' })
    expect(tab.getAttribute('title')).toBe('Development only')
    const badge = within(tab).getByText('DEV')
    expect(badge.closest('[aria-hidden="true"]')).toBeTruthy()
    for (const name of ['Jobs, nothing needs attention', 'Platform, nothing needs attention']) {
      const other = screen.getByRole('link', { name })
      expect(within(other).queryByText('DEV')).toBeNull()
      expect(other.getAttribute('title')).toBeNull()
    }
  })

  it('says a development-only product is development only when its module did not answer', async () => {
    const state = twoProducts()
    const inbox = moduleManifest('inbox', { displayName: 'Inbox' })
    const withInbox: BootstrapState = {
      ...state,
      modules: [...state.modules, inbox],
      products: [
        ...state.products,
        {
          id: 'dev-inbox',
          label: 'Dev inbox',
          developmentOnly: true,
          modules: ['inbox'],
          sections: [{ module: 'inbox', entries: [] }],
        },
      ],
    }
    const api: ApiHandler = (request) =>
      request.path === 'needs-you'
        ? { modules: [{ id: 'inbox', displayName: 'Inbox', stale: true, items: [] }] }
        : emptyAggregates(request)
    renderShell(withInbox, { path: '/jobs/runs', files: moduleFiles(withInbox.modules), api })

    expect(await screen.findByRole('link', { name: 'Dev inbox, development only, did not answer' })).toBeTruthy()
  })

  it('draws an icon for every icon key a module may declare, and none for an unknown key', async () => {
    const keys = [
      'runs',
      'lock',
      'gauge',
      'repeat',
      'hash',
      'mail',
      'message',
      'bell',
      'activity',
      'heart-pulse',
      'nodes',
    ]
    const modules = [moduleManifest('diag', { displayName: 'Diagnostics' })]
    const entries = [...keys, 'no-such-icon'].map((key) => ({
      id: `diag.nav.${key}`,
      label: key,
      route: 'runs',
      icon: key,
    }))
    renderShell(shellState(modules, {}, { diag: entries }), { path: '/diag/settings', files: moduleFiles(modules) })

    const sidebar = await screen.findByRole('navigation', { name: 'Jobs' })
    const drawn = (label: string) =>
      within(sidebar).getByRole('link', { name: label }).querySelector('svg path')?.getAttribute('d') ?? ''
    expect(keys.filter((key) => drawn(key) === '')).toEqual([])
    expect(within(sidebar).getByRole('link', { name: 'no-such-icon' }).querySelector('svg')).toBeTruthy()
    expect(drawn('no-such-icon')).toBe('')
  })

  it('marks a product tab by its worst attention, in words as well as the dot', async () => {
    const api: ApiHandler = (request) =>
      request.path === 'needs-you'
        ? {
            modules: [
              {
                id: 'jobs',
                displayName: 'Jobs',
                stale: false,
                items: [
                  {
                    id: 'f',
                    groupKey: 'f',
                    title: 'CardException: declined',
                    severity: 'critical',
                    count: 23,
                    capped: false,
                  },
                ],
              },
            ],
          }
        : emptyAggregates(request)
    renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    const jobs = await screen.findByRole('link', { name: 'Jobs, 23 need attention' })
    expect(jobs.className).toContain('hd-tone-fail')
    expect(await screen.findByRole('button', { name: 'Attention 23' })).toBeTruthy()
  })

  it('shows a capped count as N+, and the current entry by aria-current', async () => {
    const api: ApiHandler = (request) =>
      request.path === 'counts'
        ? {
            product: 'jobs',
            counts: { Failed: { count: 10000, capped: true }, Queued: { count: 12, capped: false } },
            stale: [],
          }
        : emptyAggregates(request)
    renderShell(twoProducts(), { path: '/jobs/runs?status=Failed', files: moduleFiles(twoProducts().modules), api })

    const sidebar = await screen.findByRole('navigation', { name: 'Jobs' })
    const failed = within(sidebar).getByRole('link', { name: /Failed/ })
    await waitFor(() => expect(failed.textContent).toBe('Failed10,000+'))
    expect(within(sidebar).getByRole('link', { name: /Queued/ }).textContent).toBe('Queued12')
    expect(failed.getAttribute('aria-current')).toBe('page')
    expect(
      within(sidebar)
        .getByRole('link', { name: /All runs/ })
        .getAttribute('aria-current'),
    ).toBeNull()
  })

  it('shows a count that some sources did not answer as N+, naming them in its accessible name', async () => {
    const api: ApiHandler = (request) =>
      request.path === 'counts'
        ? {
            product: 'jobs',
            counts: {
              Failed: { count: 48120, capped: false, unavailable: ['outbox-2'] },
              Queued: { count: 12, capped: false },
            },
            stale: [],
          }
        : emptyAggregates(request)
    renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    const sidebar = await screen.findByRole('navigation', { name: 'Jobs' })
    const failed = await within(sidebar).findByRole('link', { name: /^Failed\s?48,120\+ · outbox-2 unavailable$/ })
    expect(failed.querySelector(':scope > span:last-child > [aria-hidden="true"]')?.textContent).toBe('48,120+')
    expect(within(sidebar).getByRole('link', { name: /Queued/ }).textContent).toBe('Queued12')
    expect(within(sidebar).queryByRole('status')?.textContent ?? '').toBe('')
  })

  it('shows an en dash in each count when the counts request fails, and announces it once', async () => {
    const api: ApiHandler = (request) => {
      if (request.path === 'counts') {
        throw new DashboardApiError(503, 'Unavailable')
      }

      return emptyAggregates(request)
    }
    renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    const sidebar = await screen.findByRole('navigation', { name: 'Jobs' })
    await waitFor(() => expect(within(sidebar).getByRole('status').textContent).toBe('Jobs counts did not load.'))
    expect(within(sidebar).getByRole('link', { name: /Failed/ }).textContent).toBe('Failed–')
    expect(within(sidebar).getByRole('link', { name: /Queued/ }).textContent).toBe('Queued–')
  })

  it('refetches the counts on a change of the product’s topics, at most once every 5 s', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const shell = renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules) })
    const counted = () => shell.requests.filter((request) => request.path === 'counts').length

    await waitFor(() => expect(counted()).toBe(1))
    expect(shell.stream.topics()).toContain('jobs.run')

    for (let index = 0; index < 3; index++) {
      shell.stream.push('change', { module: 'jobs', kind: 'run', id: `r${index}`, topic: 'jobs.run', version: '1' })
    }

    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })
    await waitFor(() => expect(counted()).toBe(2))
  })

  it('holds run changes while paused and shows how many wait, while the operator’s own command still updates its row', async () => {
    const server = [
      { id: 'r1', version: '1', status: 'Failed' },
      { id: 'r2', version: '1', status: 'Failed' },
      { id: 'r3', version: '1', status: 'Failed' },
    ]

    function Runs() {
      const client = useQueryClient()
      const list = useDashboardList({
        topic: 'jobs.run',
        fetch: async () => ({ items: server.map((row) => ({ ...row })) }),
      })

      return (
        <>
          <ul aria-label="Runs">
            {list.data?.items.map((row) => (
              <li key={row.id}>{`${row.id} ${row.status}`}</li>
            ))}
          </ul>
          <Button
            onPress={() => {
              // A command's result comes back through the API; the view refetches, as the Jobs views do after one.
              server[0]!.status = 'Queued'
              void client.invalidateQueries({ queryKey: listKey('jobs.run') })
            }}
          >
            Requeue r1
          </Button>
        </>
      )
    }

    const modules = [moduleManifest('jobs')]
    const shell = renderShell(shellState(modules), {
      path: '/jobs/runs',
      files: { ...moduleFiles(modules), [chunkUrl('jobs', 'runs')]: { default: Runs } },
    })
    const user = userEvent.setup()
    const rows = async () => (await screen.findAllByRole('listitem')).map((row) => row.textContent)

    expect(await rows()).toEqual(['r1 Failed', 'r2 Failed', 'r3 Failed'])
    await user.click(screen.getByRole('button', { name: 'Pause live updates' }))

    for (const id of ['r1', 'r2', 'r3']) {
      shell.stream.push('change', {
        module: 'jobs',
        kind: 'run',
        id,
        topic: 'jobs.run',
        version: '2',
        projection: { status: 'Succeeded' },
      })
    }

    expect(screen.getByText('Paused · 3 updates')).toBeTruthy()
    expect(await rows()).toEqual(['r1 Failed', 'r2 Failed', 'r3 Failed'])

    await user.click(screen.getByRole('button', { name: 'Requeue r1' }))
    await waitFor(async () => expect(await rows()).toEqual(['r1 Queued', 'r2 Failed', 'r3 Failed']))

    await user.click(screen.getByRole('button', { name: 'Resume live updates' }))

    expect(await rows()).toEqual(['r1 Succeeded', 'r2 Succeeded', 'r3 Succeeded'])
    expect(screen.queryByText(/Paused/)).toBeNull()
  })

  it('applies a session end at once while paused', async () => {
    const user = userEvent.setup()
    const ended = vi.fn()
    const { withSessionEnd } = await import('../src/app.tsx')
    // Resolve answers 401, as it would once the cookie expired; everything else answers as usual.
    const api = withSessionEnd(
      {
        request: async <T,>(request: ApiRequest) => {
          if (request.path === 'resolve') {
            throw new DashboardApiError(401, 'Unauthorized')
          }

          return (await emptyAggregates(request)) as T
        },
      },
      ended,
    )
    const modules = [moduleManifest('jobs')]
    renderShell(shellState(modules), {
      path: '/jobs/runs',
      files: moduleFiles(modules),
      api: (request) => api.request(request),
    })

    await user.click(await screen.findByRole('button', { name: 'Pause live updates' }))
    await user.click(screen.getByRole('textbox', { name: 'Go to id' }))
    await user.paste('run-401')

    await waitFor(() => expect(ended).toHaveBeenCalledOnce())
    expect(screen.getByRole('button', { name: 'Resume live updates' })).toBeTruthy()
  })

  it('does not permanently latch withSessionEnd when the handler defers navigation', async () => {
    const { withSessionEnd } = await import('../src/app.tsx')
    let calls = 0
    const api = withSessionEnd(
      {
        request: async () => {
          throw new DashboardApiError(401, 'Unauthorized')
        },
      },
      (() => {
        calls += 1
        return calls > 1
      }) as () => void,
    )

    await expect(api.request({ method: 'GET', path: 'x' })).rejects.toThrow()
    await expect(api.request({ method: 'GET', path: 'x' })).rejects.toThrow()
    await expect(api.request({ method: 'GET', path: 'x' })).rejects.toThrow()

    expect(calls).toBe(2)
  })

  it('keeps Operation progress visible and disarms beforeunload when session expires mid-Operation', async () => {
    const user = userEvent.setup()
    const { withSessionEnd } = await import('../src/app.tsx')
    const { createSessionGate } = await import('../src/session-gate.ts')
    const { useOperations } = await import('@headless/dashboard-sdk/commands')

    const redirect = vi.fn()
    const sessionGate = createSessionGate(redirect)
    let chunkCall = 0
    const api = withSessionEnd(
      {
        request: async <T,>(request: ApiRequest) => {
          if (request.path === 'jobs/commands/jobs.requeue/confirm') {
            return {
              operationId: 'op-1',
              count: 2,
              confirmation: 'confirm',
              sample: [],
              token: 'tok',
              expiresAt: '2026-12-28T00:00:00Z',
              chunkSize: 1,
            } as T
          }

          if (request.path === 'jobs/commands/jobs.requeue/chunks') {
            chunkCall += 1

            if (chunkCall === 1) {
              return {
                operationId: 'op-1',
                rows: [{ id: 'r-1', outcome: 'skipped', reason: 'already succeeded' }],
                nextCursor: 'c-1',
                done: false,
              } as T
            }

            throw new DashboardApiError(401, 'Unauthorized')
          }

          return (await emptyAggregates(request)) as T
        },
      },
      () => sessionGate.end('session-ended'),
    )

    function StarterView() {
      const operations = useOperations()

      return (
        <button
          type="button"
          onClick={() =>
            operations.start({
              module: 'jobs',
              command: { ...requeue, id: 'jobs.requeue' },
              filter: { status: 'failed' },
              noun: 'failed runs',
            })
          }
        >
          Start bulk requeue
        </button>
      )
    }

    const modules = [moduleManifest('jobs')]
    const files = { ...moduleFiles(modules), [chunkUrl('jobs', 'runs')]: { default: StarterView } }
    renderShell(shellState(modules), {
      path: '/jobs/runs',
      files,
      api: (request) => api.request(request),
      sessionGate,
    })

    await user.click(await screen.findByRole('button', { name: 'Start bulk requeue' }))
    await user.type(await screen.findByRole('textbox', { name: /Reason/ }), 'retry after outage')
    await user.click(screen.getByRole('button', { name: 'Count rows' }))
    await user.click(await screen.findByRole('button', { name: 'Requeue 2 failed runs' }))

    await waitFor(() => expect(screen.getByText(/Your session ended/)).toBeTruthy())
    expect(redirect).not.toHaveBeenCalled()
    expect(screen.getByText('already succeeded')).toBeTruthy()

    const unload = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(unload)
    expect(unload.defaultPrevented).toBe(false)

    await user.click(screen.getByRole('button', { name: 'Sign in' }))
    expect(redirect).toHaveBeenCalledWith('session-ended')
  })

  it('reads a stale module’s counts as en dashes, and announces it once', async () => {
    const api: ApiHandler = (request) =>
      request.path === 'counts'
        ? { product: 'jobs', counts: {}, stale: [{ id: 'jobs', displayName: 'Jobs' }] }
        : emptyAggregates(request)
    renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    const sidebar = await screen.findByRole('navigation', { name: 'Jobs' })
    await waitFor(() => expect(within(sidebar).getByRole('status').textContent).toBe('Jobs counts did not load.'))
    expect(within(sidebar).getByRole('link', { name: /Failed/ }).textContent).toBe('Failed–')
  })

  it('owes a counts refetch that falls due while the tab is hidden, and pays it when the tab shows', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    let visibility: DocumentVisibilityState = 'visible'
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility)
    const shell = renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules) })
    const counted = () => shell.requests.filter((request) => request.path === 'counts').length

    await waitFor(() => expect(counted()).toBe(1))
    visibility = 'hidden'
    shell.stream.push('change', { module: 'jobs', kind: 'run', id: 'r1', topic: 'jobs.run', version: '1' })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })
    expect(counted()).toBe(1)

    visibility = 'visible'
    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })
    await waitFor(() => expect(counted()).toBe(2))
  })

  it('resets the counts debounce timer when switching products so the new product refetches its own live changes', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime })
    const base = twoProducts()
    const state: BootstrapState = {
      ...base,
      modules: base.modules.map((module) => (module.id === 'audit' ? { ...module, objectKinds: { run: {} } } : module)),
      products: base.products.map((product) =>
        product.id === 'platform'
          ? {
              ...product,
              sections: [
                {
                  module: 'audit',
                  label: 'Audit',
                  entries: [{ id: 'audit.nav.runs', label: 'Runs', route: 'runs', countKey: 'audit.runs' }],
                },
              ],
            }
          : product,
      ),
    }
    const shell = renderShell(state, { path: '/jobs/runs', files: moduleFiles(state.modules) })
    const countsFor = (product: string) =>
      shell.requests.filter((request) => request.path === 'counts' && request.query?.product === product).length

    await waitFor(() => expect(countsFor('jobs')).toBe(1))

    // Arm the 5 s debounce timer on Jobs, then switch to Platform before it fires.
    shell.stream.push('change', { module: 'jobs', kind: 'run', id: 'r1', topic: 'jobs.run', version: '1' })
    await user.click(screen.getByRole('link', { name: /^Platform/ }))
    await waitFor(() => expect(countsFor('platform')).toBe(1))

    // A live change arrives on Platform while Jobs's old timer would still be pending.
    shell.stream.push('change', { module: 'audit', kind: 'run', id: 'a1', topic: 'audit.run', version: '1' })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })

    await waitFor(() => expect(countsFor('platform')).toBe(2))
    expect(countsFor('jobs')).toBe(1)
  })

  it('holds a counts refetch armed before Pause until Resume', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime })
    const shell = renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules) })
    const counted = () => shell.requests.filter((request) => request.path === 'counts').length

    await waitFor(() => expect(counted()).toBe(1))
    shell.stream.push('change', { module: 'jobs', kind: 'run', id: 'r1', topic: 'jobs.run', version: '1' })
    await user.click(screen.getByRole('button', { name: 'Pause live updates' }))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })
    expect(counted()).toBe(1)

    await user.click(screen.getByRole('button', { name: 'Resume live updates' }))
    await waitFor(() => expect(counted()).toBe(2))
  })

  it('refetches the counts on a stream reset, a topic that became live, and a return to the product', async () => {
    const shell = renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules) })
    const counted = () => shell.requests.filter((request) => request.path === 'counts').length

    await waitFor(() => expect(counted()).toBe(1))
    act(() => shell.stream.push('reset', {}))
    await waitFor(() => expect(counted()).toBe(2))

    act(() => shell.stream.push('subscribed', { topics: ['jobs.run'], added: ['jobs.run'] }))
    await waitFor(() => expect(counted()).toBe(3))

    await act(() => shell.router.navigate('/audit/runs'))
    await act(() => shell.router.navigate('/jobs/runs'))
    await waitFor(() => expect(counted()).toBe(4))
  })

  it('reads Attention as unknown, not all clear, while it loads, after it fails, and for a module that did not answer', async () => {
    let answer: () => unknown = () => new Promise(() => undefined)
    const api: ApiHandler = (request) => (request.path === 'needs-you' ? answer() : emptyAggregates(request))
    const first = renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    expect((await screen.findByRole('button', { name: 'Attention' })).className).toContain('hd-tone-off')
    expect(screen.getByRole('link', { name: 'Jobs, attention not loaded' })).toBeTruthy()
    first.unmount()

    answer = () => {
      throw new DashboardApiError(503, 'Unavailable')
    }
    const second = renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    expect(await screen.findByRole('link', { name: 'Jobs, attention not loaded' })).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Attention' }).className).toContain('hd-tone-off')
    second.unmount()

    answer = () => ({ modules: [{ id: 'jobs', displayName: 'Jobs', stale: true, items: [] }] })
    renderShell(twoProducts(), { path: '/jobs/runs', files: moduleFiles(twoProducts().modules), api })

    const jobs = await screen.findByRole('link', { name: 'Jobs did not answer' })
    expect(jobs.className).toContain('hd-tone-off')
    expect(screen.getByRole('button', { name: 'Attention' }).className).toContain('hd-tone-off')
    expect(screen.getByRole('link', { name: 'Platform, nothing needs attention' }).className).toContain('hd-tone-ok')
  })

  it('lists health checks after the products, each led by its module, and leaves out a module with only health checks', async () => {
    const user = userEvent.setup()
    const health = { kind: 'health-check' }
    const api: ApiHandler = (request) =>
      request.path === 'needs-you'
        ? {
            modules: [
              {
                id: 'jobs',
                displayName: 'Jobs',
                stale: false,
                items: [attentionItem('j1', 'Runs failed', { kind: 'work' })],
              },
              {
                id: 'cluster',
                displayName: 'Cluster',
                stale: false,
                items: [
                  attentionItem('c1', 'Node lost its lease'),
                  attentionItem('c2', 'Store did not answer', { ...health, severity: 'critical' }),
                ],
              },
              {
                id: 'audit',
                displayName: 'Audit',
                stale: false,
                items: [attentionItem('c1', 'Audit store slow', health)],
              },
            ],
          }
        : emptyAggregates(request)
    renderShell(threeProducts(), { path: '/jobs/runs', files: moduleFiles(threeProducts().modules), api })

    const { popover, names } = await attentionRegions(user)

    expect(names).toEqual(['Jobs', 'Cluster', 'Health checks'])
    const cluster = within(popover).getByRole('region', { name: 'Cluster' })
    expect(
      within(cluster)
        .getAllByRole('listitem')
        .map((row) => row.textContent),
    ).toEqual(['Warning: Node lost its lease1 item'])
    const checks = within(popover).getByRole('region', { name: 'Health checks' })
    expect(
      within(checks)
        .getAllByRole('listitem')
        .map((row) => row.textContent),
    ).toEqual(['Critical: ClusterStore did not answer1 item', 'Warning: AuditAudit store slow1 item'])
    // A health check counts toward the pill, its dot, and its product's tab as any item does.
    const pill = screen.getByRole('button', { name: 'Attention 4' })
    expect(pill.className).toContain('hd-tone-fail')
    expect(screen.getByRole('link', { name: 'Cluster, 2 need attention' }).className).toContain('hd-tone-fail')
    expect(screen.getByRole('link', { name: 'Platform, 1 need attention' })).toBeTruthy()
  })

  it('keeps a module that did not answer in its own region, and reads a missing or unknown kind as work', async () => {
    const user = userEvent.setup()
    const api: ApiHandler = (request) =>
      request.path === 'needs-you'
        ? {
            modules: [
              { id: 'jobs', displayName: 'Jobs', stale: true, items: [] },
              {
                id: 'cluster',
                displayName: 'Cluster',
                stale: false,
                items: [attentionItem('c1', 'Node lost its lease'), attentionItem('c2', 'Disk full', { kind: 'disk' })],
              },
            ],
          }
        : emptyAggregates(request)
    renderShell(threeProducts(), { path: '/jobs/runs', files: moduleFiles(threeProducts().modules), api })

    const { popover, names } = await attentionRegions(user)

    expect(names).toEqual(['Jobs', 'Cluster'])
    const jobs = within(popover).getByRole('region', { name: 'Jobs' })
    expect(within(jobs).getByText(/Jobs did not answer/)).toBeTruthy()
    expect(within(jobs).getByRole('button', { name: 'Retry' })).toBeTruthy()
    expect(within(within(popover).getByRole('region', { name: 'Cluster' })).getAllByRole('listitem')).toHaveLength(2)
  })

  it('keeps a stale module’s health checks out of the Health checks section', async () => {
    const user = userEvent.setup()
    const api: ApiHandler = (request) =>
      request.path === 'needs-you'
        ? {
            modules: [
              {
                id: 'cluster',
                displayName: 'Cluster',
                stale: true,
                items: [attentionItem('c1', 'Store did not answer', { kind: 'health-check' })],
              },
              { id: 'jobs', displayName: 'Jobs', stale: false, items: [attentionItem('j1', 'Runs failed')] },
            ],
          }
        : emptyAggregates(request)
    renderShell(threeProducts(), { path: '/jobs/runs', files: moduleFiles(threeProducts().modules), api })

    const { popover, names } = await attentionRegions(user)

    expect(names).toEqual(['Cluster', 'Jobs'])
    expect(within(popover).queryByText('Store did not answer')).toBeNull()
  })

  it('keeps the clock out of any live region, and announces going stale once', async () => {
    const modules = [moduleManifest('jobs')]
    const shell = renderShell(shellState(modules), { path: '/jobs/runs', files: moduleFiles(modules) })

    const clock = (await screen.findByRole('banner')).querySelector('time')!
    expect(clock.closest('[aria-live], [role="status"]')).toBeNull()

    shell.stream.setStatus('stale')

    // The live indicator can mount after the top bar under load, and then reads the stale status on its own render,
    // so the announcement is awaited rather than read once.
    await waitFor(() => {
      const announced = screen
        .getAllByRole('status')
        .map((region) => region.textContent)
        .filter((text) => text === 'Live updates stopped. What you see may be out of date.')
      expect(announced).toHaveLength(1)
    })
  })

  it('folds the zone and clock into the account menu at 1024 px', async () => {
    atWidth(1024)
    const user = userEvent.setup()
    const modules = [moduleManifest('jobs')]
    renderShell(shellState(modules), { path: '/jobs/runs', files: moduleFiles(modules) })

    const bar = await screen.findByRole('banner')
    expect(within(bar).queryByRole('button', { name: /Display time zone/ })).toBeNull()
    expect(bar.querySelector('time')).toBeNull()
    expect(within(bar).getByRole('button', { name: 'Pause live updates' })).toBeTruthy()

    await user.click(screen.getByRole('button', { name: 'Account: Mona Haddad' }))

    const menu = screen.getByRole('dialog', { name: 'Account' })
    expect(within(menu).getByRole('combobox', { name: 'Time zone' })).toBeTruthy()
    expect(menu.querySelector('time')).toBeTruthy()
  })

  it('closes the sidebar behind a Menu button at 400 px', async () => {
    atWidth(400)
    const user = userEvent.setup()
    const modules = [moduleManifest('jobs')]
    renderShell(shellState(modules), { path: '/jobs/runs', files: moduleFiles(modules) })

    const menu = await screen.findByRole('button', { name: 'Menu' })
    expect(screen.queryByRole('navigation', { name: 'Jobs' })).toBeNull()
    expect(menu.getAttribute('aria-expanded')).toBe('false')

    await user.click(menu)
    await user.click(within(screen.getByRole('navigation', { name: 'Jobs' })).getByRole('link', { name: 'Settings' }))

    expect(await screen.findByRole('heading', { name: 'Module jobs settings view' })).toBeTruthy()
    expect(screen.queryByRole('navigation', { name: 'Jobs' })).toBeNull()
  })

  it('offers no Sign out in the account menu when the dashboard is anonymous', async () => {
    const user = userEvent.setup()
    renderShell(shellState([], { authMode: 'anonymous', session: { authenticated: true } }))

    await user.click(await screen.findByRole('button', { name: /^Account/ }))

    expect(screen.getByRole('dialog', { name: 'Account' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: 'Sign out' })).toBeNull()
  })

  it('shows Sign-out failed beside Sign out in the account menu, and the operator stays signed in', async () => {
    const user = userEvent.setup()
    renderShell(shellState([]), {
      signOut: async () => {
        throw new Error('503')
      },
    })

    await user.click(await screen.findByRole('button', { name: 'Account: Mona Haddad' }))
    await user.click(screen.getByRole('button', { name: 'Sign out' }))

    expect((await screen.findByRole('alert')).textContent).toContain('Sign-out failed')
    expect(screen.getByRole('button', { name: 'Sign out' })).toBeTruthy()
    expect(screen.getByText('Mona Haddad')).toBeTruthy()
  })

  it('shows a viewer operate entries disabled with Needs operate permission, and View only', async () => {
    const modules = [moduleManifest('diag', { displayName: 'Diagnostics', canOperate: false })]
    renderShell(shellState(modules), { files: moduleFiles(modules), path: '/diag/runs' })

    const sidebar = await screen.findByRole('navigation', { name: 'Jobs' })
    const settings = within(sidebar).getByRole('link', { name: /Settings/ })
    expect(settings.getAttribute('aria-disabled')).toBe('true')
    expect(settings.getAttribute('href')).toBeNull()
    expect(settings.getAttribute('aria-describedby')).toBeTruthy()
    expect(document.getElementById(settings.getAttribute('aria-describedby')!)?.textContent).toBe(
      'Needs operate permission',
    )
    expect(screen.getByText('View only')).toBeTruthy()
  })

  it('keeps the zone chosen in the top bar after a reload', async () => {
    const user = userEvent.setup()
    const first = renderShell(shellState([]))

    await user.click(await screen.findByRole('button', { name: 'Display time zone: UTC' }))
    await user.selectOptions(screen.getByLabelText('Time zone'), 'Africa/Cairo')
    expect(screen.getByRole('button', { name: 'Display time zone: Africa/Cairo' })).toBeTruthy()

    first.unmount()
    renderShell(shellState([]))

    expect(await screen.findByRole('button', { name: 'Display time zone: Africa/Cairo' })).toBeTruthy()
  })

  it('merges same-label sidebar sections across modules under one heading while keeping each entry module permission', async () => {
    const rateLimits = moduleManifest('rate-limiting', { displayName: 'Rate limits', canOperate: true })
    const leases = moduleManifest('leases', { displayName: 'Leases', canOperate: false })
    const state: BootstrapState = {
      ...shellState([rateLimits, leases]),
      products: [
        {
          id: 'platform',
          label: 'Platform',
          modules: ['rate-limiting', 'leases'],
          sections: [
            {
              module: 'rate-limiting',
              label: 'Operations',
              entries: [{ id: 'rl.nav', label: 'Rate limits', route: '', icon: 'gauge' }],
            },
            {
              module: 'leases',
              label: 'Operations',
              entries: [{ id: 'leases.nav', label: 'Leases', route: '', icon: 'lock', requires: 'operate' }],
            },
          ],
        },
      ],
    }

    renderShell(state, { path: '/rate-limiting', files: moduleFiles([rateLimits, leases]) })

    const sidebar = await screen.findByRole('navigation', { name: 'Platform' })
    expect(within(sidebar).getAllByRole('heading', { name: 'Operations' })).toHaveLength(1)
    expect(within(sidebar).getByRole('link', { name: 'Rate limits' }).getAttribute('aria-disabled')).toBeNull()
    expect(within(sidebar).getByRole('link', { name: 'Leases' }).getAttribute('aria-disabled')).toBe('true')
  })

  it('renders Attention as an icon button on phone when zero items need attention', async () => {
    atWidth(400)
    const modules = [moduleManifest('jobs')]
    renderShell(shellState(modules), { path: '/jobs/runs', files: moduleFiles(modules) })

    const attention = await screen.findByRole('button', { name: 'Attention' })
    expect(attention.className).toContain('hd-icon')
  })

  it('determines View only from the active module in a multi-module product rather than its first module', async () => {
    const leases = moduleManifest('leases', { displayName: 'Leases', canOperate: false })
    const rateLimits = moduleManifest('rate-limiting', { displayName: 'Rate limits', canOperate: true })
    const state: BootstrapState = {
      ...shellState([leases, rateLimits]),
      products: [
        {
          id: 'platform',
          label: 'Platform',
          modules: ['leases', 'rate-limiting'],
          sections: [
            { module: 'leases', entries: [{ id: 'leases.nav', label: 'Leases', route: '' }] },
            { module: 'rate-limiting', entries: [{ id: 'rl.nav', label: 'Rate limits', route: '' }] },
          ],
        },
      ],
    }

    const first = renderShell(state, { path: '/rate-limiting', files: moduleFiles([leases, rateLimits]) })
    await screen.findByRole('navigation', { name: 'Platform' })
    expect(screen.queryByText('View only')).toBeNull()
    first.unmount()

    const reversed: BootstrapState = {
      ...state,
      modules: [
        moduleManifest('leases', { displayName: 'Leases', canOperate: true }),
        moduleManifest('rate-limiting', { displayName: 'Rate limits', canOperate: false }),
      ],
    }
    renderShell(reversed, { path: '/rate-limiting', files: moduleFiles(reversed.modules) })
    await screen.findByRole('navigation', { name: 'Platform' })
    expect(screen.getByText('View only')).toBeTruthy()
  })
})
