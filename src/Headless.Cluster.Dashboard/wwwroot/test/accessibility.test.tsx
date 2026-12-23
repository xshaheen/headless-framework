import { act, screen } from '@testing-library/react'
import { axeViolations } from '@headless/dashboard-sdk/testing/axe'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { check, duty, node, now, open, result } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

describe('cluster accessibility', () => {
  const fake = {
    nodes: [
      node({ id: 'orders-api-0@14', isLocal: true }),
      node({ id: 'orders-worker-1@5', state: 'Suspected' as const }),
    ],
    duties: [
      duty('jobs.stall-reclaim', [
        { id: 'orders-api-0@14', isHolder: true, lastProgressAt: '2026-11-27T09:50:00Z' },
        { id: 'orders-worker-1@5', state: 'Suspected' as const, lastProgressAt: '2026-11-27T09:59:00Z' },
      ]),
    ],
    checks: [check('jobs-scheduler', { latest: result('Degraded') }), check('sandbox-dependency')],
  }

  it.each([
    ['', ['Nodes', 'Duties']],
    ['health', ['Health checks']],
    ['?open=orders-worker-1%405', ['Nodes', 'Duties']],
    ['health?open=jobs-scheduler', ['Health checks']],
  ])('the %s view breaks no WCAG A or AA rule axe checks', async (path, grids) => {
    open(fake, { path })

    await screen.findByRole('heading', { level: 1 })

    for (const name of grids) {
      await screen.findByRole('grid', { name })
    }

    expect(await axeViolations()).toEqual([])
  })

  it('the open node’s duties break no WCAG A or AA rule axe checks', async () => {
    open(fake, { path: '?open=orders-api-0%4014' })

    const tab = await screen.findByRole('tab', { name: 'Duties' })
    act(() => tab.click())
    await screen.findByRole('region', { name: 'Declared duties' })
    expect(await axeViolations()).toEqual([])
  })
})
