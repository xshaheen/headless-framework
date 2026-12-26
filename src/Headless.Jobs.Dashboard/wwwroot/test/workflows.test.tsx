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

  it('submits resume, skip, and resolve via shell commands with expectedRevision and handles 409 revision conflict', async () => {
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
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.resume-compensation') {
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
            return { rows: [{ id: 'wf-repair', outcome: 'done' }] }
          }
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.skip-compensation') {
            calls.push({ path: request.path, body: request.body })
            currentDetail = makeDetail({ id: 'wf-repair', revision: 6 })
            return { rows: [{ id: 'wf-repair', outcome: 'done' }] }
          }
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.resolve-workflow') {
            calls.push({ path: request.path, body: request.body })
            currentDetail = makeDetail({
              id: 'wf-repair',
              revision: 7,
              status: 'Resolved',
              availableActions: [],
            })
            return { rows: [{ id: 'wf-repair', outcome: 'done' }] }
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

    // Skip uses reloaded revision 5 and exposes target undo job ID in accessible name & confirmation.
    await actor.click(within(panel).getByRole('button', { name: 'Skip compensation orders.refund-payment (undo-1)' }))
    await actor.type(within(panel).getByLabelText('Reason'), 'Refunded manually in portal')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    expect(await within(panel).findByText('Waived compensation orders.refund-payment (undo-1).')).toBeTruthy()

    // Resolve uses revision 6.
    await actor.click(within(panel).getByRole('button', { name: 'Resolve workflow' }))
    await actor.type(within(panel).getByLabelText('Reason'), 'Finance signed off')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    expect(await within(panel).findByText('Workflow marked Resolved.')).toBeTruthy()

    expect(calls).toEqual([
      {
        path: 'jobs/commands/jobs.resume-compensation',
        body: {
          ids: ['wf-repair'],
          arguments: { expectedRevision: 4 },
          reason: 'Gateway recovered',
          confirmed: true,
        },
      },
      {
        path: 'jobs/commands/jobs.skip-compensation',
        body: {
          ids: ['wf-repair'],
          arguments: { expectedRevision: 5, compensationJobId: 'undo-1' },
          reason: 'Refunded manually in portal',
          confirmed: true,
        },
      },
      {
        path: 'jobs/commands/jobs.resolve-workflow',
        body: {
          ids: ['wf-repair'],
          arguments: { expectedRevision: 6 },
          reason: 'Finance signed off',
          confirmed: true,
        },
      },
    ])
  })

  it('shows disabled repair controls with operate-permission reason for viewers and matches canonical SSE IDs', async () => {
    const rawGuid = '11111111222233334444555555555555'
    const canonicalGuid = '11111111-2222-3333-4444-555555555555'
    let status: WorkflowDetail['status'] = 'CompensationFailed'
    let revision = 4
    let postCount = 0

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === `jobs/workflows/${canonicalGuid}`) {
            return makeDetail({ id: canonicalGuid, status, revision })
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${canonicalGuid}/compensations`) {
            return { items: [makeCompensation({ undoJobId: 'undo-1' })], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${canonicalGuid}/events`) {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          if (request.method === 'POST') {
            postCount++
          }
          return undefined
        },
      },
      { path: `workflows/${rawGuid}`, permissions: { canOperate: false } },
    )

    const panel = await screen.findByRole('region', { name: `Workflow ${canonicalGuid}` })
    const resumeBtn = within(panel).getByRole('button', { name: 'Resume compensation' })
    const resolveBtn = within(panel).getByRole('button', { name: 'Resolve workflow' })
    const skipBtn = within(panel).getByRole('button', { name: 'Skip compensation orders.refund-payment (undo-1)' })
    expect(resumeBtn.getAttribute('aria-disabled')).toBe('true')
    expect(resolveBtn.getAttribute('aria-disabled')).toBe('true')
    expect(skipBtn.getAttribute('aria-disabled')).toBe('true')
    expect(within(panel).getAllByText('Needs operate permission').length).toBeGreaterThanOrEqual(3)
    expect(postCount).toBe(0)

    // Canonical dashed SSE workflow change refreshes an undashed/uppercase deep-linked workflow panel.
    expect(view.stream.topics()).toContain('jobs.workflow')
    status = 'Compensated'
    revision = 5
    view.stream.push('change', {
      module: 'jobs',
      kind: 'updated',
      topic: 'jobs.workflow',
      id: canonicalGuid,
      version: '5',
    })

    await waitFor(() => {
      expect(within(panel).getByText('Compensated')).toBeTruthy()
    })
  })

  it('captures expectedRevision across SSE updates, shows repair form on Timeline tab, and keeps off-page open selection', async () => {
    const actor = user()
    let revision = 4
    const submitted: Array<unknown> = []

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
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.resolve-workflow') {
            submitted.push(request.body)
            return { rows: [{ id: 'wf-page-2', outcome: 'done' }] }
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
      expect(submitted).toEqual([
        {
          ids: ['wf-page-2'],
          arguments: { expectedRevision: 4 },
          reason: 'Confirmed at rev 4',
          confirmed: true,
        },
      ])
    })
  })

  it('queues SSE refreshes during cold first GET, ignores unrelated run events, and patches/announces workflows cleanly', async () => {
    const actor = user()
    let listRequests = 0
    let releaseFirstGet: ((value: unknown) => void) | undefined
    const failedWf = makeWorkflow({ id: 'wf-cold', name: 'cold-failed-wf', revision: 2 })

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            listRequests++
            if (listRequests === 1) {
              return new Promise((resolve) => {
                releaseFirstGet = resolve
              })
            }
            return {
              items: [failedWf],
              count: 1,
              countCapped: false,
              snapshotAt: now.toISOString(),
            }
          }
          return undefined
        },
      },
      { path: 'workflows?status=CompensationFailed' },
    )

    // Wait until the initial cold GET is in flight.
    await waitFor(() => expect(releaseFirstGet).toBeDefined())

    // Final failure SSE arrives while initial GET is still pending.
    view.stream.push('change', {
      module: 'jobs',
      kind: 'updated',
      topic: 'jobs.workflow',
      id: 'wf-cold',
      version: '2',
      projection: { ...failedWf },
    })

    // First GET resolves with stale empty snapshot -> queued refresh immediately fetches the committed row.
    releaseFirstGet!({ items: [], count: 0, countCapped: false, snapshotAt: now.toISOString() })
    expect(await screen.findByRole('row', { name: /cold-failed-wf/ })).toBeTruthy()
    const requestsAfterColdDrain = listRequests

    // Unrelated standalone run SSE event must trigger ZERO workflow list requests.
    view.stream.push('change', {
      module: 'jobs',
      kind: 'updated',
      topic: 'jobs.run',
      id: 'standalone-run-99',
      version: '10',
    })
    expect(listRequests).toBe(requestsAfterColdDrain)

    // A new matching workflow announces via banner without reloading the loaded table.
    const arrivedWf = makeWorkflow({ id: 'wf-new-2', name: 'arrived-later-wf', revision: 1 })
    view.stream.push('change', {
      module: 'jobs',
      kind: 'updated',
      topic: 'jobs.workflow',
      id: 'wf-new-2',
      version: '1',
      projection: { ...arrivedWf },
    })
    expect(await screen.findByText('1 new workflow arrived.')).toBeTruthy()
    expect(listRequests).toBe(requestsAfterColdDrain)

    // Clicking "Show new workflows" performs the explicit reload.
    await actor.click(screen.getByRole('button', { name: 'Show new workflows' }))
    await waitFor(() => expect(listRequests).toBe(requestsAfterColdDrain + 1))
  })

  it('distinguishes duplicate-function failed undos on Skip, fixes empty failed-only copy, and omits unloaded tab counts', async () => {
    const actor = user()
    let releaseEvents: ((value: unknown) => void) | undefined
    const postedBodies: unknown[] = []
    const compA = makeCompensation({
      descriptorId: 'desc-a',
      undoJobId: 'undo-a',
      ordinal: 1,
      function: 'orders.refund-payment',
      undoStatus: 'Failed',
    })
    const compB = makeCompensation({
      descriptorId: 'desc-b',
      undoJobId: 'undo-b',
      ordinal: 2,
      function: 'orders.refund-payment',
      undoStatus: 'Failed',
    })

    open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-dup') {
            return makeDetail({ id: 'wf-dup', revision: 4, failedCompensationJobIds: ['undo-a', 'undo-b'] })
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-dup/compensations') {
            if (request.query?.failedOnly === 'true') {
              return { items: [], snapshotAt: now.toISOString() }
            }
            return { items: [compA, compB], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-dup/events') {
            return new Promise((resolve) => {
              releaseEvents = resolve
            })
          }
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.skip-compensation') {
            postedBodies.push(request.body)
            return { rows: [{ id: 'wf-dup', outcome: 'done' }] }
          }
          return undefined
        },
      },
      { path: 'workflows/wf-dup' },
    )

    const panel = await screen.findByRole('region', { name: 'Workflow wf-dup' })

    // Timeline tab has no data yet -> must not display "(0)".
    expect(within(panel).getByRole('tab', { name: 'Timeline' })).toBeTruthy()
    expect(within(panel).queryByRole('tab', { name: 'Timeline (0)' })).toBeNull()

    // Select the second duplicate-function failed undo and verify confirmation shows undo-b, focuses Reason, and posts undo-b.
    await actor.click(within(panel).getByRole('button', { name: 'Skip compensation orders.refund-payment (undo-b)' }))
    const reasonInput = await within(panel).findByLabelText('Reason')
    expect(document.activeElement).toBe(reasonInput)
    expect(within(panel).getByText(/Skip compensation orders\.refund-payment \(undo-b\)/)).toBeTruthy()
    await actor.type(reasonInput, 'Waive second branch refund')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    await waitFor(() => {
      expect(postedBodies).toEqual([
        {
          ids: ['wf-dup'],
          arguments: { expectedRevision: 4, compensationJobId: 'undo-b' },
          reason: 'Waive second branch refund',
          confirmed: true,
        },
      ])
    })

    // Empty failedOnly filter must not claim all scheduled undos completed/waived.
    await actor.click(within(panel).getByRole('button', { name: 'Show failed only' }))
    expect(
      await within(panel).findByText(
        'No failed undo jobs match this filter. Show all to check pending, queued, or running undo jobs.',
      ),
    ).toBeTruthy()

    releaseEvents?.({ items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() })
  })

  it('shows deadline, Deadline cause, DeadlineExceeded timeline label, and refreshes live on SSE expiry', async () => {
    const actor = user()
    const workflowId = '22222222-3333-4444-5555-666666666666'
    const deadlineAt = '2026-11-05T10:05:00Z'
    let currentItem = makeWorkflow({
      id: workflowId,
      name: 'order-deadline-watch',
      status: 'Running',
      endReason: undefined,
      deadlineAt,
      revision: 1,
      failedCompensationCount: 0,
      waivedCompensationCount: 0,
    })
    let currentDetail = makeDetail({
      id: workflowId,
      name: 'order-deadline-watch',
      status: 'Running',
      endReason: undefined,
      deadlineAt,
      revision: 1,
      availableActions: ['cancel'],
      failedCompensationJobIds: [],
      totalFailedCompensationCount: 0,
      waivedCompensations: [],
    })
    let currentEvents: WorkflowEventItem[] = [makeEvent(1, { kind: 'Enqueued', status: 'Running' })]

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return { items: [currentItem], count: 1, countCapped: false, snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}`) {
            return currentDetail
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}/compensations`) {
            return { items: [], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}/events`) {
            return {
              items: currentEvents,
              hasMore: false,
              nextAfterRevision: currentEvents[currentEvents.length - 1]?.revision,
              snapshotAt: now.toISOString(),
            }
          }
          return undefined
        },
      },
      { path: 'workflows' },
    )

    // List renders the Deadline column header and the running row.
    expect(await screen.findByRole('columnheader', { name: 'Deadline' })).toBeTruthy()
    const row = await screen.findByRole('row', { name: /order-deadline-watch/ })
    expect(within(row).getByText('Running')).toBeTruthy()

    // Open detail panel and verify Deadline is rendered on Overview.
    await actor.click(row)
    const panel = await screen.findByRole('region', { name: `Workflow ${workflowId}` })
    expect(within(panel).getByText('Deadline')).toBeTruthy()

    // Push live SSE transition when deadline expires: both list row and open detail panel update without manual reload.
    currentItem = {
      ...currentItem,
      status: 'Failed',
      endReason: 'Deadline',
      revision: 3,
      completedAt: '2026-11-05T10:05:01Z',
    }
    currentDetail = {
      ...currentDetail,
      status: 'Failed',
      endReason: 'Deadline',
      revision: 3,
      completedAt: '2026-11-05T10:05:01Z',
      availableActions: [],
    }
    currentEvents = [
      makeEvent(1, { kind: 'Enqueued', status: 'Running' }),
      makeEvent(2, { kind: 'DeadlineExceeded', status: 'Running', endReason: 'Deadline' }),
      makeEvent(3, { kind: 'Completed', status: 'Failed', endReason: 'Deadline' }),
    ]

    view.stream.push('change', {
      module: 'jobs',
      kind: 'updated',
      topic: 'jobs.workflow',
      id: workflowId,
      version: '3',
      projection: { ...currentItem },
    })

    await waitFor(() => {
      expect(within(row).getByText('Failed')).toBeTruthy()
      expect(within(row).getByText('Deadline')).toBeTruthy()
    })

    await waitFor(() => {
      expect(within(panel).getByText('Failed')).toBeTruthy()
    })

    await actor.click(within(panel).getByRole('tab', { name: /Timeline/ }))
    expect(await within(panel).findByText('Deadline exceeded')).toBeTruthy()
    expect(within(panel).getAllByText('Cause: Deadline').length).toBeGreaterThanOrEqual(2)
  })

  it('offers Retry workflow for eligible Failed workflows, submits jobs.retry-workflow with reason, handles 409, and shows Workflow retried in Timeline', async () => {
    const actor = user()
    const workflowId = '33333333-4444-5555-6666-777777777777'
    let currentItem = makeWorkflow({
      id: workflowId,
      name: 'order-retryable',
      status: 'Failed',
      endReason: 'Failure',
      revision: 2,
      currentCompensationRound: 0,
      failedCompensationCount: 0,
      waivedCompensationCount: 0,
      completedAt: '2026-11-05T09:55:00Z',
    })
    let currentDetail = makeDetail({
      id: workflowId,
      name: 'order-retryable',
      status: 'Failed',
      endReason: 'Failure',
      revision: 2,
      completedAt: '2026-11-05T09:55:00Z',
      stepCounts: { Succeeded: 1, Failed: 1, Skipped: 1 },
      compensationStepCounts: {},
      availableActions: ['retry'],
      failedCompensationJobIds: [],
      totalFailedCompensationCount: 0,
      waivedCompensations: [],
    })
    let currentEvents: WorkflowEventItem[] = [
      makeEvent(1, { kind: 'Enqueued', status: 'Running' }),
      makeEvent(2, { kind: 'Completed', status: 'Failed', endReason: 'Failure' }),
    ]
    let retryCalls = 0
    let failFirstWithConflict = true

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return { items: [currentItem], count: 1, countCapped: false, snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}`) {
            return currentDetail
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}/compensations`) {
            return { items: [], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}/events`) {
            return {
              items: currentEvents,
              hasMore: false,
              nextAfterRevision: currentEvents[currentEvents.length - 1]?.revision,
              snapshotAt: now.toISOString(),
            }
          }
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.retry-workflow') {
            retryCalls += 1
            if (failFirstWithConflict) {
              failFirstWithConflict = false
              currentItem = { ...currentItem, revision: 3 }
              currentDetail = { ...currentDetail, revision: 3 }
              throw new DashboardApiError(409, 'Workflow revision changed.')
            }

            currentItem = {
              ...currentItem,
              status: 'Running',
              endReason: undefined,
              revision: 4,
              completedAt: undefined,
            }
            currentDetail = {
              ...currentDetail,
              status: 'Running',
              endReason: undefined,
              revision: 4,
              completedAt: undefined,
              availableActions: ['cancel'],
            }
            currentEvents = [
              ...currentEvents,
              makeEvent(4, {
                kind: 'WorkflowRetried',
                status: 'Running',
                actor: 'ops@acme',
                reason: 'Gateway recovered',
                diagnostics: 'Reset 2 step(s) from 1 frontier root(s).',
              }),
            ]
            return { rows: [{ id: workflowId, outcome: 'Done' }] }
          }
          return undefined
        },
      },
      { path: 'workflows' },
    )

    const row = await screen.findByRole('row', { name: /order-retryable/ })
    await actor.click(row)
    const panel = await screen.findByRole('region', { name: `Workflow ${workflowId}` })

    // Retry button is shown on eligible Failed workflow; compensation buttons are absent.
    expect(within(panel).getByRole('button', { name: 'Retry workflow' })).toBeTruthy()
    expect(within(panel).queryByRole('button', { name: 'Resume compensation' })).toBeNull()
    expect(within(panel).queryByRole('button', { name: 'Resolve workflow' })).toBeNull()

    // First attempt hits 409 revision conflict and reloads revision 3.
    await actor.click(within(panel).getByRole('button', { name: 'Retry workflow' }))
    const reasonInput = await within(panel).findByRole('textbox', { name: 'Reason' })
    await actor.type(reasonInput, 'Gateway recovered')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))

    expect(
      await within(panel).findByText(
        'Workflow state changed before your action was applied (revision conflict). Reloaded latest state.',
      ),
    ).toBeTruthy()

    // Second attempt submits against reloaded revision 3 and succeeds.
    await actor.click(within(panel).getByRole('button', { name: 'Retry workflow' }))
    const retryReasonInput = await within(panel).findByRole('textbox', { name: 'Reason' })
    await actor.type(retryReasonInput, 'Gateway recovered')
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))

    expect(await within(panel).findByText('Workflow reopened for retry.')).toBeTruthy()
    expect(retryCalls).toBe(2)

    const lastRetryCall = view.requests.filter((r) => r.path === 'jobs/commands/jobs.retry-workflow').at(-1)
    expect(lastRetryCall?.body).toEqual({
      ids: [workflowId],
      arguments: { expectedRevision: 3 },
      reason: 'Gateway recovered',
      confirmed: true,
    })

    // Timeline renders Workflow retried with actor, reason, and diagnostics.
    await actor.click(within(panel).getByRole('tab', { name: /Timeline/ }))
    expect(await within(panel).findByText('Workflow retried')).toBeTruthy()
    expect(within(panel).getByText('ops@acme')).toBeTruthy()
    expect(within(panel).getByText('Gateway recovered')).toBeTruthy()
  })

  it('disables Retry workflow for viewers without operate permission', async () => {
    const actor = user()
    const workflowId = '44444444-5555-6666-7777-888888888888'
    const item = makeWorkflow({
      id: workflowId,
      name: 'order-retry-viewer',
      status: 'Failed',
      endReason: 'Failure',
      revision: 2,
      failedCompensationCount: 0,
      waivedCompensationCount: 0,
    })
    const detail = makeDetail({
      id: workflowId,
      name: 'order-retry-viewer',
      status: 'Failed',
      endReason: 'Failure',
      revision: 2,
      availableActions: ['retry'],
      failedCompensationJobIds: [],
      totalFailedCompensationCount: 0,
      waivedCompensations: [],
    })

    open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return { items: [item], count: 1, countCapped: false, snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}`) {
            return detail
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}/compensations`) {
            return { items: [], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === `jobs/workflows/${workflowId}/events`) {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          return undefined
        },
      },
      { path: 'workflows', permissions: { canOperate: false } },
    )

    const row = await screen.findByRole('row', { name: /order-retry-viewer/ })
    await actor.click(row)
    const panel = await screen.findByRole('region', { name: `Workflow ${workflowId}` })
    const retryButton = within(panel).getByRole('button', { name: 'Retry workflow' })
    expect(retryButton.getAttribute('aria-disabled')).toBe('true')
  })

  it('removes a loaded workflow in place on a server removal change and ignores an off-page removal without notice', async () => {
    const items = [
      makeWorkflow({ id: 'wf-0001', name: 'order-checkout-1' }),
      makeWorkflow({ id: 'wf-0002', name: 'order-checkout-2' }),
    ]
    let listRequests = 0

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            listRequests += 1
            return { items, count: items.length, countCapped: false, snapshotAt: now.toISOString() }
          }

          return undefined
        },
      },
      { path: 'workflows' },
    )

    await screen.findByRole('row', { name: /order-checkout-1/ })
    await screen.findByRole('row', { name: /order-checkout-2/ })
    const before = listRequests

    // Off-page workflow removal arrives with kind 'workflow', projection null, and RemovedVersion.
    view.stream.push('change', {
      module: 'jobs',
      kind: 'workflow',
      topic: 'jobs.workflow',
      id: 'wf-off-page',
      version: '9223372036854775807',
      projection: null,
    })

    await vi.advanceTimersByTimeAsync(50)
    expect(screen.queryByText(/new workflow/i)).toBeNull()
    expect(listRequests).toBe(before)

    // Loaded workflow removal drops the row in place without reloading the list or announcing a new workflow.
    view.stream.push('change', {
      module: 'jobs',
      kind: 'workflow',
      topic: 'jobs.workflow',
      id: 'wf-0001',
      version: '9223372036854775807',
      projection: null,
    })

    await waitFor(() => expect(screen.queryByRole('row', { name: /order-checkout-1/ })).toBeNull())
    expect(screen.getByRole('row', { name: /order-checkout-2/ })).toBeTruthy()
    expect(screen.queryByText(/new workflow/i)).toBeNull()
    expect(listRequests).toBe(before)
  })
})
