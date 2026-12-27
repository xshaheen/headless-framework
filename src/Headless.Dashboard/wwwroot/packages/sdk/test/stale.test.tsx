import { act, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { defineModule } from '../src/define-module.ts'
import { renderModule } from '../src/testing/render-module.tsx'

const diagnostics = defineModule({
  id: 'diag',
  product: 'platform',
  routes: [
    { path: '', lazy: async () => ({ default: () => <p>Home</p> }) },
    { path: 'health', lazy: () => import('./fixtures/stale-view.tsx') },
  ],
})

const moduleNotice = 'Stale. Live updates stopped, so these runs may be out of date.'

function nodeNotice(node: string) {
  return `Stale. Live updates stopped, so ${node}'s runs may be out of date.`
}

// Navigating inside act() runs the view's effects before the next push, so the notices already listen to the store.
// A view the router opens at mount commits outside act(), in a transition whose effects React runs in a later task,
// and findByRole('main') can resolve before them: a report pushed then shows only once the notices subscribe and read
// the store. Those tests await the first notice instead of reading it at once.
async function openHealth(view: ReturnType<typeof renderModule>) {
  await act(() => view.navigate('health'))
  await screen.findByRole('main')
}

describe('stale state', () => {
  it('reads a module stale on a view mounted after the report', async () => {
    const view = renderModule(diagnostics)
    await screen.findByText('Home')

    view.stream.push('module.stale', { module: 'diag', stale: true })
    await openHealth(view)

    expect(screen.getByText(moduleNotice)).toBeTruthy()
  })

  it('clears a module on stale: false and keeps the sources it could not reach', async () => {
    const view = renderModule(diagnostics, { path: 'health' })
    await screen.findByRole('main')

    view.stream.push('module.stale', { module: 'diag', stale: true })
    expect(await screen.findByText(moduleNotice)).toBeTruthy()

    view.stream.push('module.stale', { module: 'diag', stale: false, unavailable: ['archive'] })
    expect(screen.queryByText(moduleNotice)).toBeNull()
    expect(screen.getByText('Unavailable: archive')).toBeTruthy()
  })

  it('ignores another module’s report', async () => {
    const view = renderModule(diagnostics)
    await screen.findByText('Home')

    view.stream.push('module.stale', { module: 'other', stale: true })
    view.stream.push('node.stale', { module: 'other', node: 'node-a', stale: true })
    await openHealth(view)

    expect(screen.queryByText(moduleNotice)).toBeNull()
    expect(screen.queryByText(nodeNotice('node-a'))).toBeNull()
  })

  it('keeps node staleness per node, and clears it on stale: false', async () => {
    const view = renderModule(diagnostics)
    await screen.findByText('Home')
    view.stream.subscribe(['diag.run@node-b'])

    view.stream.push('node.stale', { module: 'diag', node: 'node-b', stale: true })
    await openHealth(view)

    expect(screen.getByText(nodeNotice('node-b'))).toBeTruthy()
    expect(screen.queryByText(nodeNotice('node-a'))).toBeNull()
    expect(screen.queryByText(moduleNotice)).toBeNull()

    view.stream.push('node.reset', { module: 'diag', node: 'node-b' })
    expect(screen.getByText(nodeNotice('node-b'))).toBeTruthy()

    view.stream.push('node.stale', { module: 'diag', node: 'node-b', stale: false })
    expect(screen.queryByText(nodeNotice('node-b'))).toBeNull()
  })

  it('clears a node report on a new connection that no longer replays it', async () => {
    const view = renderModule(diagnostics, { path: 'health' })
    await screen.findByRole('main')
    view.stream.subscribe(['diag.run@node-b'])

    view.stream.push('node.stale', { module: 'diag', node: 'node-b', stale: true })
    expect(await screen.findByText(nodeNotice('node-b'))).toBeTruthy()

    view.stream.push('subscribed', { topics: ['diag.run'], added: [] })
    expect(screen.queryByText(nodeNotice('node-b'))).toBeNull()
  })

  it('keeps a module report the new connection replays after subscribed', async () => {
    const view = renderModule(diagnostics, { path: 'health' })
    await screen.findByRole('main')

    view.stream.push('module.stale', { module: 'diag', stale: true })
    view.stream.push('subscribed', { topics: ['diag.run'], added: [] })
    view.stream.push('module.stale', { module: 'diag', stale: true })

    expect(await screen.findByText(moduleNotice)).toBeTruthy()
  })

  it('starts the next page from no reports', async () => {
    const first = renderModule(diagnostics, { path: 'health' })
    await screen.findByRole('main')
    first.stream.push('module.stale', { module: 'diag', stale: true })
    first.unmount()

    renderModule(diagnostics, { path: 'health' })
    await screen.findByRole('main')

    expect(screen.queryByText(moduleNotice)).toBeNull()
  })
})
