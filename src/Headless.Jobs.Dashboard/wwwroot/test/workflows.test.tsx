import { act, screen, waitFor, within } from '@testing-library/react'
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
  it('shows a workflow skipped for lateness and filters the list by that status', async () => {
    const view = open(
      {
        extra: (request) =>
          request.method === 'GET' && request.path === 'jobs/workflows'
            ? {
                items: [makeWorkflow({ name: 'order-late', status: 'Skipped', endReason: 'MaxLateness' })],
                count: 1,
                countCapped: false,
                snapshotAt: now.toISOString(),
              }
            : undefined,
      },
      { path: 'workflows?status=Skipped' },
    )

    const row = await screen.findByRole('row', { name: /order-late/ })

    expect(within(row).getByText('Skipped')).toBeTruthy()
    expect(within(row).getByText('MaxLateness')).toBeTruthy()
    expect(
      view.requests.some((request) => request.path === 'jobs/workflows' && request.query?.status === 'Skipped'),
    ).toBe(true)
  })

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
    expect(await within(panel).findByRole('alert')).toHaveProperty(
      'textContent',
      'Revision conflict The latest state is shown.',
    )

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
            return { rows: [{ id: workflowId, outcome: 'done' }] }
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

    expect(await within(panel).findByRole('alert')).toHaveProperty(
      'textContent',
      'Workflow revision changed. The latest state is shown.',
    )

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

  it('refreshes the list, attention items, and counts when a repair finishes after switching to another workflow', async () => {
    const actor = user()
    const wfA = makeWorkflow({ id: 'wf-switch-a', name: 'order-switch-a' })
    const wfB = makeWorkflow({ id: 'wf-switch-b', name: 'order-switch-b' })
    let releaseRepair: ((value: unknown) => void) | undefined

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return { items: [wfA, wfB], count: 2, countCapped: false, snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-switch-a') {
            return makeDetail({ id: 'wf-switch-a', name: 'order-switch-a' })
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-switch-b') {
            return makeDetail({ id: 'wf-switch-b', name: 'order-switch-b' })
          }
          if (request.method === 'GET' && /^jobs\/workflows\/wf-switch-[ab]\/compensations$/.test(request.path)) {
            return { items: [], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && /^jobs\/workflows\/wf-switch-[ab]\/events$/.test(request.path)) {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.resolve-workflow') {
            return new Promise((resolve) => {
              releaseRepair = resolve
            })
          }
          return undefined
        },
      },
      { path: '' },
    )

    // Visit Dashboard first so shell attention and counts are cached under staleTime: Infinity.
    await waitFor(() => {
      expect(view.requests.some((r) => r.path === 'needs-you')).toBe(true)
      expect(view.requests.some((r) => r.path === 'counts')).toBe(true)
    })

    await act(() => view.navigate('workflows'))
    await actor.click(await screen.findByRole('row', { name: /order-switch-a/ }))
    const panelA = await screen.findByRole('region', { name: 'Workflow wf-switch-a' })
    await actor.click(within(panelA).getByRole('button', { name: 'Resolve workflow' }))
    await actor.type(await within(panelA).findByLabelText('Reason'), 'Confirmed out of band')
    await actor.click(within(panelA).getByRole('button', { name: 'Confirm' }))
    await waitFor(() => expect(releaseRepair).toBeDefined())

    // Switch to workflow B before the repair finishes.
    await actor.click(screen.getByRole('row', { name: /order-switch-b/ }))
    await screen.findByRole('region', { name: 'Workflow wf-switch-b' })

    const listBefore = view.requests.filter((r) => r.method === 'GET' && r.path === 'jobs/workflows').length
    const countsBefore = view.requests.filter((r) => r.method === 'GET' && r.path === 'counts').length
    const attentionBefore = view.requests.filter((r) => r.method === 'GET' && r.path === 'needs-you').length

    releaseRepair!({ rows: [{ id: 'wf-switch-a', outcome: 'done' }] })

    await waitFor(() => {
      expect(view.requests.filter((r) => r.method === 'GET' && r.path === 'jobs/workflows').length).toBeGreaterThan(
        listBefore,
      )
      expect(view.requests.filter((r) => r.method === 'GET' && r.path === 'counts').length).toBeGreaterThan(
        countsBefore,
      )
    })

    // Return to Dashboard: invalidated attention cache must re-read needs-you.
    await act(() => view.navigate(''))
    await waitFor(() => {
      expect(view.requests.filter((r) => r.method === 'GET' && r.path === 'needs-you').length).toBeGreaterThan(
        attentionBefore,
      )
    })
  })

  it('reports a failed repair row as an alert, keeps the reason form, refreshes state, and succeeds on retry', async () => {
    const actor = user()
    const wf = makeWorkflow({ id: 'wf-fail-row', name: 'order-fail-row' })
    let detail = makeDetail({ id: 'wf-fail-row', name: 'order-fail-row', revision: 4 })
    let attempts = 0

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return { items: [wf], count: 1, countCapped: false, snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-fail-row') {
            return detail
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-fail-row/compensations') {
            return { items: [], snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-fail-row/events') {
            return { items: [makeEvent(1)], hasMore: false, nextAfterRevision: 1, snapshotAt: now.toISOString() }
          }
          if (request.method === 'POST' && request.path === 'jobs/commands/jobs.resolve-workflow') {
            attempts += 1
            if (attempts === 1) {
              return { rows: [{ id: 'wf-fail-row', outcome: 'failed', reason: 'Store timed out before committing.' }] }
            }
            detail = makeDetail({
              id: 'wf-fail-row',
              name: 'order-fail-row',
              revision: 5,
              status: 'Resolved',
              availableActions: [],
            })
            return { rows: [{ id: 'wf-fail-row', outcome: 'done' }] }
          }
          return undefined
        },
      },
      { path: 'workflows' },
    )

    await actor.click(await screen.findByRole('row', { name: /order-fail-row/ }))
    const panel = await screen.findByRole('region', { name: 'Workflow wf-fail-row' })
    await actor.click(within(panel).getByRole('button', { name: 'Resolve workflow' }))
    const reasonBox = await within(panel).findByLabelText('Reason')
    await actor.type(reasonBox, 'Finance signed off')

    const listBefore = view.requests.filter((r) => r.method === 'GET' && r.path === 'jobs/workflows').length
    const detailBefore = view.requests.filter(
      (r) => r.method === 'GET' && r.path === 'jobs/workflows/wf-fail-row',
    ).length

    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))

    // Failed row must appear as an alert, never as success, keep the typed reason, and re-read workflow and list.
    const alert = await within(panel).findByRole('alert')
    expect(alert.textContent).toContain('Store timed out before committing.')
    expect(within(panel).queryByText('Workflow marked Resolved.')).toBeNull()
    expect((within(panel).getByLabelText('Reason') as HTMLInputElement).value).toBe('Finance signed off')
    await waitFor(() => {
      expect(view.requests.filter((r) => r.method === 'GET' && r.path === 'jobs/workflows').length).toBeGreaterThan(
        listBefore,
      )
      expect(
        view.requests.filter((r) => r.method === 'GET' && r.path === 'jobs/workflows/wf-fail-row').length,
      ).toBeGreaterThan(detailBefore)
    })

    // Confirming again with the preserved reason succeeds and closes the form.
    await actor.click(within(panel).getByRole('button', { name: 'Confirm' }))
    const doneBanner = await within(panel).findByText('Workflow marked Resolved.')
    expect(doneBanner.closest('[role="status"]')).toBeTruthy()
    expect(within(panel).queryByLabelText('Reason')).toBeNull()
  })

  it('keeps the panel open with a gone message on 404 for ?open= and when an open workflow disappears', async () => {
    const actor = user()
    const present = makeWorkflow({ id: 'wf-present', name: 'order-present' })
    let presentDeleted = false

    open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            return { items: [present], count: 1, countCapped: false, snapshotAt: now.toISOString() }
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-missing') {
            throw new DashboardApiError(404, 'Not found')
          }
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-present') {
            if (presentDeleted) {
              throw new DashboardApiError(404, 'Not found')
            }
            return makeDetail({ id: 'wf-present', name: 'order-present' })
          }
          if (request.method === 'GET' && /\/(compensations|events)$/.test(request.path)) {
            return { items: [], hasMore: false, snapshotAt: now.toISOString() }
          }
          return undefined
        },
      },
      { path: 'workflows?open=wf-missing' },
    )

    // Unknown ?open= id keeps the panel open with the gone message until closed.
    const missingPanel = await screen.findByRole('region', { name: 'Workflow wf-missing' })
    expect(await within(missingPanel).findByRole('alert')).toHaveProperty(
      'textContent',
      'This workflow no longer exists.',
    )

    await actor.click(within(missingPanel).getByRole('button', { name: 'Close details' }))
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Workflow wf-missing' })).toBeNull())

    // Opening a workflow that then disappears replaces the panel body with the gone message.
    await actor.click(await screen.findByRole('row', { name: /order-present/ }))
    const presentPanel = await screen.findByRole('region', { name: 'Workflow wf-present' })
    expect(within(presentPanel).getByText('order-present')).toBeTruthy()

    presentDeleted = true
    await actor.click(within(presentPanel).getByRole('button', { name: 'Refresh' }))
    await waitFor(() => {
      const updatedPanel = screen.getByRole('region', { name: 'Workflow wf-present' })
      expect(within(updatedPanel).getByRole('alert')).toHaveProperty('textContent', 'This workflow no longer exists.')
    })
  })

  it('shows only one error alert when a refresh fails on the workflow page', async () => {
    const actor = user()
    let failNext = false

    open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows/wf-page-err') {
            if (failNext) {
              throw new DashboardApiError(500, 'Store unavailable')
            }
            return makeDetail({ id: 'wf-page-err', name: 'order-page-err' })
          }
          if (request.method === 'GET' && /\/(compensations|events)$/.test(request.path)) {
            return { items: [], hasMore: false, snapshotAt: now.toISOString() }
          }
          return undefined
        },
      },
      { path: 'workflows/wf-page-err' },
    )

    const panel = await screen.findByRole('region', { name: 'Workflow wf-page-err' })
    failNext = true
    await actor.click(within(panel).getByRole('button', { name: 'Refresh' }))

    await waitFor(() => {
      const alerts = screen.getAllByRole('alert')
      expect(alerts).toHaveLength(1)
      expect(alerts[0]!.textContent).toContain('Store unavailable')
      expect(alerts[0]!.textContent).toContain('What is shown is from the last successful read.')
    })
  })

  it('preserves a capped header count on row removal and filter exit while still decrementing an exact count', async () => {
    const cap1 = makeWorkflow({ id: 'wf-cap-1', name: 'order-cap-1', status: 'Running' })
    const cap2 = makeWorkflow({ id: 'wf-cap-2', name: 'order-cap-2', status: 'Running' })
    const exact1 = makeWorkflow({ id: 'wf-exact-1', name: 'order-exact-1', status: 'Failed' })
    const exact2 = makeWorkflow({ id: 'wf-exact-2', name: 'order-exact-2', status: 'Failed' })

    const view = open(
      {
        extra: (request) => {
          if (request.method === 'GET' && request.path === 'jobs/workflows') {
            if (request.query?.status === 'Running') {
              return { items: [cap1, cap2], count: 10_000, countCapped: true, snapshotAt: now.toISOString() }
            }
            if (request.query?.status === 'Failed') {
              return { items: [exact1, exact2], count: 2, countCapped: false, snapshotAt: now.toISOString() }
            }
            return { items: [], count: 0, countCapped: false, snapshotAt: now.toISOString() }
          }
          return undefined
        },
      },
      { path: 'workflows?status=Running' },
    )

    await screen.findByRole('row', { name: /order-cap-1/ })
    expect(screen.getByText('10,000+')).toBeTruthy()

    // Row leaves the active filter: capped count stays at 10,000+.
    view.stream.push('change', {
      module: 'jobs',
      kind: 'workflow',
      topic: 'jobs.workflow',
      id: 'wf-cap-1',
      version: '5',
      projection: { ...cap1, status: 'Succeeded', revision: 5 },
    })
    await waitFor(() => expect(screen.queryByRole('row', { name: /order-cap-1/ })).toBeNull())
    expect(screen.getByText('10,000+')).toBeTruthy()

    // Row is removed: capped count still stays at 10,000+.
    view.stream.push('change', {
      module: 'jobs',
      kind: 'workflow',
      topic: 'jobs.workflow',
      id: 'wf-cap-2',
      version: '9223372036854775807',
      projection: null,
    })
    await waitFor(() => expect(screen.queryByRole('row', { name: /order-cap-2/ })).toBeNull())
    expect(screen.getByText('10,000+')).toBeTruthy()

    // Switch to an uncapped filter: exact count still decrements by one.
    await act(() => view.navigate('workflows?status=Failed'))
    await screen.findByRole('row', { name: /order-exact-1/ })
    expect(screen.getByRole('heading', { level: 1, name: 'Workflows' }).parentElement?.textContent).toContain('2')

    view.stream.push('change', {
      module: 'jobs',
      kind: 'workflow',
      topic: 'jobs.workflow',
      id: 'wf-exact-1',
      version: '9223372036854775807',
      projection: null,
    })
    await waitFor(() => expect(screen.queryByRole('row', { name: /order-exact-1/ })).toBeNull())
    expect(screen.getByRole('heading', { level: 1, name: 'Workflows' }).parentElement?.textContent).toContain('1')
  })
})
