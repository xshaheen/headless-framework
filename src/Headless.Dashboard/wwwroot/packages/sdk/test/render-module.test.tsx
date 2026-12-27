import { screen, waitFor, within } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { defineModule } from '../src/define-module.ts'
import { renderModule } from '../src/testing/render-module.tsx'

const diagnostics = defineModule({
  id: 'diag',
  product: 'platform',
  routes: [{ path: 'runs', lazy: () => import('./fixtures/runs-view.tsx') }],
})

const runs = {
  items: [
    { id: 'r1', version: '1', title: 'billing.charge #1', status: 'Queued' },
    { id: 'r2', version: '1', title: 'billing.charge #2', status: 'Queued' },
  ],
}

describe('renderModule', () => {
  it('mounts a module route, and a pushed change event updates its rendered row', async () => {
    const view = renderModule(diagnostics, { path: 'runs', api: () => runs })

    const row = await screen.findByRole('row', { name: /billing.charge #1/ })
    expect(within(row).getByText('Queued')).toBeTruthy()
    expect(view.stream.topics()).toEqual(['diag.run'])

    view.stream.push('change', {
      module: 'diag',
      kind: 'run',
      id: 'r1',
      topic: 'diag.run',
      version: '2',
      projection: { status: 'Failed' },
    })

    await waitFor(() => expect(within(screen.getByRole('row', { name: /billing.charge #1/ })).getByText('Failed')).toBeTruthy())
    expect(view.requests.filter((request) => request.path === 'diag/runs')).toHaveLength(1)
  })

  const newRowsText = 'New rows arrived. Show them with the new rows button.'

  it('announces new rows through a live region instead of moving the list', async () => {
    const view = renderModule(diagnostics, { path: 'runs', api: () => runs })
    await screen.findByRole('row', { name: /billing.charge #1/ })

    view.stream.push('change', { module: 'diag', kind: 'run', id: 'r3', topic: 'diag.run', version: '1', projection: { status: 'Failed' } })

    expect(screen.getByRole('button', { name: '1 new' })).toBeTruthy()
    expect(screen.getAllByRole('status').some((region) => region.textContent === newRowsText)).toBe(true)
    expect(screen.queryByRole('row', { name: /r3/ })).toBeNull()
  })

  it('reads 500+ new once more rows arrived than the notice keeps', async () => {
    const view = renderModule(diagnostics, { path: 'runs', api: () => runs })
    await screen.findByRole('row', { name: /billing.charge #1/ })

    for (let index = 0; index < 501; index++) {
      view.stream.push('change', {
        module: 'diag',
        kind: 'run',
        id: `n${index}`,
        topic: 'diag.run',
        version: '1',
        projection: { status: 'Failed' },
      })
    }

    expect(screen.getByRole('button', { name: '500+ new' })).toBeTruthy()
    // The count lives on the button; the region keeps one sentence, so 501 arrivals are announced once, not 501 times.
    expect(screen.getAllByRole('status').filter((region) => region.textContent === newRowsText)).toHaveLength(1)
  })

  it('renders a viewer’s actions disabled with the reason', async () => {
    renderModule(diagnostics, { path: 'runs', api: () => runs, permissions: { canOperate: false } })
    const action = await screen.findByRole('button', { name: 'Requeue' })

    expect(action.getAttribute('aria-disabled')).toBe('true')
    expect(action.getAttribute('aria-describedby')).toBeTruthy()
    expect(document.getElementById(action.getAttribute('aria-describedby')!)?.textContent).toBe('Needs operate permission')
  })

  it('answers an unhandled API call with 404', async () => {
    renderModule(diagnostics, { path: 'runs' })

    expect((await screen.findByRole('alert')).textContent).toBe('No API handler for GET diag/runs.')
  })

  it('tracks pause state on the fake stream', () => {
    const view = renderModule(diagnostics, { path: 'runs', api: () => runs })
    expect(view.stream.isPaused?.()).toBe(false)

    view.stream.setPaused(true)
    expect(view.stream.isPaused?.()).toBe(true)

    view.stream.setPaused(false)
    expect(view.stream.isPaused?.()).toBe(false)
  })

  it('drops unsubscribed topic changes and queues held events while paused until resume', async () => {
    const view = renderModule(diagnostics, { path: 'runs', api: () => runs })
    await screen.findByRole('row', { name: /billing.charge #1/ })

    // Change for an unsubscribed topic must not reach handlers.
    const seenOther: unknown[] = []
    view.stream.on('change', (change) => {
      if (change.topic === 'other.item') {
        seenOther.push(change)
      }
    })
    view.stream.push('change', {
      module: 'other',
      kind: 'item',
      id: 'x1',
      topic: 'other.item',
      version: '1',
      projection: { status: 'Failed' },
    })
    expect(seenOther).toEqual([])

    // While paused, a change on a subscribed topic waits until setPaused(false).
    view.stream.setPaused(true)
    view.stream.push('change', {
      module: 'diag',
      kind: 'run',
      id: 'r1',
      topic: 'diag.run',
      version: '2',
      projection: { status: 'Failed' },
    })
    expect(within(screen.getByRole('row', { name: /billing.charge #1/ })).getByText('Queued')).toBeTruthy()

    view.stream.setPaused(false)
    await waitFor(() => expect(within(screen.getByRole('row', { name: /billing.charge #1/ })).getByText('Failed')).toBeTruthy())
  })
})
