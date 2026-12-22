import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import type { WorkflowCompensationItem, WorkflowDetail, WorkflowEventItem, WorkflowListItem } from '../src/workflows.ts'
import { now, open, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

function makeWorkflow(overrides: Partial<WorkflowListItem> = {}): WorkflowListItem {
  return {
    id: 'wf-0001',
    name: 'order-checkout',
    rootFunction: 'orders.reserve-stock',
    status: 'CompensationFailed',
    endReason: 'Failure',
    revision: 4,
    currentCompensationRound: 1,
    failedCompensationCount: 1,
    waivedCompensationCount: 1,
    createdAt: '2026-11-05T09:50:00Z',
    ...overrides,
  }
}

function makeDetail(overrides: Partial<WorkflowDetail> = {}): WorkflowDetail {
  return {
    id: 'wf-0001',
    name: 'order-checkout',
    rootFunction: 'orders.reserve-stock',
    status: 'CompensationFailed',
    endReason: 'Failure',
    revision: 4,
    createdAt: '2026-11-05T09:50:00Z',
    stepCounts: { Succeeded: 2, Failed: 1 },
    compensationStepCounts: { Failed: 1, Idle: 1 },
    availableActions: ['resume', 'skip', 'resolve'],
    failedCompensationJobIds: ['undo-1'],
    totalFailedCompensationCount: 1,
    hasMoreFailedCompensations: false,
    waivedCompensations: [
      {
        compensationJobId: 'undo-0',
        stepId: 'step-1',
        ordinal: 0,
        function: 'orders.release-hold',
        actor: 'alice@ops',
        reason: 'Manual hold already expired',
        waivedAt: '2026-11-05T09:54:00Z',
      },
    ],
    ...overrides,
  }
}

function makeCompensation(overrides: Partial<WorkflowCompensationItem> = {}): WorkflowCompensationItem {
  return {
    descriptorId: 'desc-1',
    stepId: 'step-2',
    stepName: 'capture-payment',
    ordinal: 1,
    function: 'orders.refund-payment',
    contractVersion: 'v1',
    isStatic: false,
    isArmed: true,
    state: 'Scheduled',
    round: 1,
    undoJobId: 'undo-1',
    undoStatus: 'Failed',
    retries: 2,
    retryCount: 2,
    failureFingerprint: 'fp-gateway-503',
    exceptionMessage: 'Refund gateway returned 503',
    createdAt: '2026-11-05T09:51:00Z',
    ...overrides,
  }
}

function makeEvent(revision: number, overrides: Partial<WorkflowEventItem> = {}): WorkflowEventItem {
  return {
    revision,
    kind: revision === 1 ? 'Enqueued' : 'CompensationFailed',
    status: revision === 1 ? 'Running' : 'CompensationFailed',
    occurredAt: `2026-11-05T09:5${revision}:00Z`,
    ...overrides,
  }
}

describe('jobs workflows view and repair panel', () => {
  it('lists workflows needing repair, pages past the first page, and opens detail with hidden payloads', async () => {
    const actor = user()
    const items = [
      makeWorkflow({ id: 'wf-0001', name: 'order-checkout-1' }),
      makeWorkflow({ id: 'wf-0002', name: 'order-checkout-2' }),
    ]
    const detail = makeDetail({ id: 'wf-0001', name: 'order-checkout-1' })
    const comp1 = makeCompensation({ descriptorId: 'desc-1', undoJobId: 'undo-1', function: 'orders.refund-payment' })
    const comp2 = makeCompensation({
      descriptorId: 'desc-2',
      undoJobId: 'undo-2',
      ordinal: 2,
      function: 'orders.release-stock',
      undoStatus: 'Idle',
    })
    const evt1 = makeEvent(1, { kind: 'Enqueued', status: 'Running' })
    const evt2 = makeEvent(2, { kind: 'CompensationFailed', status: 'CompensationFailed', endReason: 'Failure' })

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            if (!request.query?.after) {
              return {
                items: [items[0]],
                nextCursor: 'page-2',
                count: 2,
                countCapped: false,
                snapshotAt: now.toISOString(),
              }
            }
            return { items: [items[1]], count: 2, countCapped: false, snapshotAt: now.toISOString() }
          }

          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-0001') {
            return detail
          }

          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-0001/compensations') {
            if (!request.query?.after) {
              return { items: [comp1], nextCursor: 'c-2', snapshotAt: now.toISOString() }
            }
            return { items: [comp2], snapshotAt: now.toISOString() }
          }

          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-0001/events') {
            if (!request.query?.afterRevision) {
              return { items: [evt1], hasMore: true, nextAfterRevision: 1, snapshotAt: now.toISOString() }
            }
            return { items: [evt2], hasMore: false, nextAfterRevision: 2, snapshotAt: now.toISOString() }
          }

          return undefined
        },
      },
      { path: 'workflows?status=CompensationFailed' },
    )

    expect(await screen.findByRole('heading', { level: 1, name: 'Workflows needing repair' })).toBeTruthy()
    expect(await screen.findByRole('row', { name: /order-checkout-1/ })).toBeTruthy()

    // Page past the first page of workflows.
    await actor.click(screen.getByRole('button', { name: 'Load more' }))
    expect(await screen.findByRole('row', { name: /order-checkout-2/ })).toBeTruthy()

    // Open the first workflow detail panel.
    await actor.click(screen.getByRole('row', { name: /order-checkout-1/ }))
    const panel = await screen.findByRole('region', { name: 'Workflow wf-0001' })
    expect(within(panel).getByText('Undo payloads stay hidden in workflow views.')).toBeTruthy()
    expect(within(panel).getByText('orders.refund-payment')).toBeTruthy()

    // Page compensations past the first page.
    await actor.click(within(panel).getByRole('button', { name: 'Load more compensations' }))
    expect(await within(panel).findByText('orders.release-stock')).toBeTruthy()

    // Switch to Timeline tab and page past first page of events.
    await actor.click(within(panel).getByRole('tab', { name: /Timeline/ }))
    expect(await within(panel).findByText('Enqueued')).toBeTruthy()
    await actor.click(within(panel).getByRole('button', { name: 'Load more events' }))
    expect(await within(panel).findByText('Revision 2')).toBeTruthy()

    // Switch to Waivers tab and inspect waiver history.
    await actor.click(within(panel).getByRole('tab', { name: /Waivers/ }))
    expect(await within(panel).findByText('alice@ops')).toBeTruthy()
    expect(within(panel).getByText('Manual hold already expired')).toBeTruthy()

    // No payload route was ever fetched.
    expect(view.requests.some((request) => request.path === 'payload')).toBe(false)
  })

  it('submits resume, skip, and resolve actions with expectedRevision and handles 409 revision conflict', async () => {
    const actor = user()
    let currentDetail = makeDetail({ id: 'wf-repair', revision: 4 })
    const calls: { path: string; body: unknown }[] = []
    let failResumeWithConflict = true

    open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-repair') {
            return currentDetail
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-repair/compensations') {
            return { items: [makeCompensation({ undoJobId: 'undo-1' })], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-repair/events') {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          if (request.method === 'POST' && request.path === 'jobs/workflows/wf-repair/resume-compensation') {
            calls.push({ path: request.path, body: request.body })
            if (failResumeWithConflict) {
              failResumeWithConflict = false
              currentDetail = makeDetail({ id: 'wf-repair', revision: 5 })
              throw new DashboardApiError(409, 'Revision conflict')
            }
            currentDetail = makeDetail({
              id: 'wf-repair',
              revision: 6,
              status: 'Compensating',
              availableActions: [],
            })
            return { accepted: true, workflow: currentDetail }
          }
          if (request.method === 'POST' && request.path === 'jobs/workflows/wf-repair/compensations/undo-1/skip') {
            calls.push({ path: request.path, body: request.body })
            currentDetail = makeDetail({ id: 'wf-repair', revision: 6 })
            return { accepted: true, workflow: currentDetail }
          }
          if (request.method === 'POST' && request.path === 'jobs/workflows/wf-repair/resolve') {
            calls.push({ path: request.path, body: request.body })
            currentDetail = makeDetail({
              id: 'wf-repair',
              revision: 7,
              status: 'Resolved',
              availableActions: [],
            })
            return { accepted: true, workflow: currentDetail }
          }
          return undefined
        },
      },
      { path: 'workflows/wf-repair' },
    )

    const panel = await screen.findByRole('region', { name: 'Workflow wf-repair' })

    // First Resume hits 409 conflict and reloads latest revision 5.
    await actor.click(within(panel).getByRole('button', { name: 'Resume compensation' }))
    await actor.type(within(panel).getByLabelText('Reason'), 'Gateway recovered')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    expect(
      await within(panel).findByText(
        'Workflow state changed before your action was applied (revision conflict). Reloaded latest state.',
      ),
    ).toBeTruthy()

    // Skip uses reloaded revision 5.
    await actor.click(within(panel).getByRole('button', { name: 'Skip compensation' }))
    await actor.type(within(panel).getByLabelText('Reason'), 'Refunded manually in portal')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    expect(await within(panel).findByText('Waived compensation orders.refund-payment.')).toBeTruthy()

    // Resolve uses revision 6.
    await actor.click(within(panel).getByRole('button', { name: 'Resolve workflow' }))
    await actor.type(within(panel).getByLabelText('Reason'), 'Finance signed off')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    expect(await within(panel).findByText('Workflow marked Resolved.')).toBeTruthy()

    expect(calls).toEqual([
      {
        path: 'jobs/workflows/wf-repair/resume-compensation',
        body: { expectedRevision: 4, reason: 'Gateway recovered' },
      },
      {
        path: 'jobs/workflows/wf-repair/compensations/undo-1/skip',
        body: { expectedRevision: 5, reason: 'Refunded manually in portal' },
      },
      {
        path: 'jobs/workflows/wf-repair/resolve',
        body: { expectedRevision: 6, reason: 'Finance signed off' },
      },
    ])
  })

  it('hides repair actions for viewers and refreshes on live workflow SSE events', async () => {
    let status: WorkflowDetail['status'] = 'CompensationFailed'
    let revision = 4

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-live') {
            return makeDetail({ id: 'wf-live', status, revision })
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-live/compensations') {
            return { items: [makeCompensation()], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-live/events') {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          return undefined
        },
      },
      { path: 'workflows/wf-live', permissions: { canOperate: false } },
    )

    const panel = await screen.findByRole('region', { name: 'Workflow wf-live' })
    expect(within(panel).queryByRole('button', { name: 'Resume compensation' })).toBeNull()
    expect(within(panel).queryByRole('button', { name: 'Skip compensation' })).toBeNull()
    expect(within(panel).queryByRole('button', { name: 'Resolve workflow' })).toBeNull()

    // Live SSE workflow change refetches the workflow panel while connected.
    expect(view.stream.topics()).toContain('jobs.workflow')
    status = 'Compensated'
    revision = 5
    view.stream.push('change', { module: 'jobs', kind: 'updated', topic: 'jobs.workflow', id: 'wf-live', version: '5' })

    await waitFor(() => {
      expect(within(panel).getByText('Compensated')).toBeTruthy()
    })
  })

  it('captures expectedRevision across SSE updates, shows repair form on Timeline tab, and keeps off-page open selection', async () => {
    const actor = user()
    let revision = 4
    const submitted: Array<{ expectedRevision: number; reason: string }> = []

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return {
              items: [makeWorkflow({ id: 'wf-page-1', name: 'page-one' })],
              count: 2,
              nextCursor: 'cursor-2',
              snapshotAt: now.toISOString(),
            }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-page-2') {
            return makeDetail({ id: 'wf-page-2', name: 'page-two-workflow', revision })
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-page-2/compensations') {
            return { items: [makeCompensation()], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-page-2/events') {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          if (request.method === 'POST' && request.path === 'jobs/workflows/wf-page-2/resolve') {
            submitted.push(request.body as { expectedRevision: number; reason: string })
            return { accepted: true, workflow: makeDetail({ id: 'wf-page-2', status: 'Resolved', revision: 6 }) }
          }
          return undefined
        },
      },
      { path: 'workflows?open=wf-page-2' },
    )

    // Panel stays open for a workflow beyond page 1.
    const panel = await screen.findByRole('region', { name: 'Workflow wf-page-2' })

    // Switch to Timeline tab and open Resolve — form must render on the Timeline tab.
    await actor.click(within(panel).getByRole('tab', { name: /^Timeline/ }))
    await actor.click(within(panel).getByRole('button', { name: 'Resolve workflow' }))
    const reasonBox = await within(panel).findByLabelText('Reason')

    // SSE advances workflow to revision 5 while the form is open.
    revision = 5
    view.stream.push('change', {
      module: 'jobs',
      kind: 'updated',
      topic: 'jobs.workflow',
      id: 'wf-page-2',
      version: '5',
    })
    await within(panel).findByText(/moved to revision 5 while this form was open/i)

    // Confirming still submits the captured revision 4 (not silently upgraded to 5).
    await actor.type(reasonBox, 'Confirmed at rev 4')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    await waitFor(() => {
      expect(submitted).toEqual([{ expectedRevision: 4, reason: 'Confirmed at rev 4' }])
    })
  })
})
