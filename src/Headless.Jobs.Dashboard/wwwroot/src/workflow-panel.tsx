import { useDashboard, useModule } from '@headless/dashboard-sdk'
import {
  Actions,
  Banner,
  Button,
  DetailPanel,
  EmptyState,
  FieldGrid,
  FieldGroup,
  GridField,
  LoadError,
  Mono,
  QueryState,
  StatusMark,
  Tag,
  Text,
  TextInputField,
  Timestamp,
} from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@headless/dashboard-sdk/query'
import { Link } from '@headless/dashboard-sdk/router'
import { useStreamEvent, useTopics } from '@headless/dashboard-sdk/stream'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { normalizeGuid, runsTopic, statusLabel } from './runs.ts'
import {
  eventKindLabel,
  fetchWorkflow,
  fetchWorkflowCompensations,
  fetchWorkflowEvents,
  runWorkflowRepair,
  workflowStatusMark,
  workflowsTopic,
  type WaivedCompensation,
  type WorkflowCompensationItem,
  type WorkflowDetail,
  type WorkflowEventItem,
  type WorkflowRepair,
} from './workflows.ts'

const compensationsPageSize = 50
const eventsPageSize = 50
const needsOperatePermissionReason = 'Needs operate permission'

function formatCounts(counts: Record<string, number> | undefined, formatNumber: (value: number) => string) {
  if (!counts) {
    return 'None'
  }

  const entries = Object.entries(counts).filter(([, value]) => value > 0)
  if (entries.length === 0) {
    return 'None'
  }

  return entries.map(([status, value]) => `${status}: ${formatNumber(value)}`).join(' · ')
}

export function WorkflowPanel({
  workflowId,
  page,
  onMutated,
}: {
  workflowId: string
  page?: boolean
  onMutated?: () => void
}) {
  const { api } = useDashboard()
  const module = useModule()
  const { canOperate } = module
  const format = useFormat()
  const client = useQueryClient()
  const normalizedWorkflowId = normalizeGuid(workflowId)
  const [failedOnly, setFailedOnly] = useState(false)
  const [pendingRepair, setPendingRepair] = useState<WorkflowRepair | null>(null)
  const [reason, setReason] = useState('')
  const [repairFeedback, setRepairFeedback] = useState<{ tone: 'error' | 'ok'; message: string } | null>(null)
  const currentWorkflowIdRef = useRef(normalizedWorkflowId)
  currentWorkflowIdRef.current = normalizedWorkflowId
  const pendingDetailRefresh = useRef(false)
  const pendingCompRefresh = useRef(false)
  const pendingEventsRefresh = useRef(false)
  const detailFetchingRef = useRef(false)
  const compFetchingRef = useRef(false)
  const eventsFetchingRef = useRef(false)

  useEffect(() => {
    setPendingRepair(null)
    setReason('')
    setRepairFeedback(null)
    setFailedOnly(false)
    pendingDetailRefresh.current = false
    pendingCompRefresh.current = false
    pendingEventsRefresh.current = false
  }, [normalizedWorkflowId])

  const detail = useQuery({
    queryKey: ['jobs', 'workflow', normalizedWorkflowId],
    queryFn: () => fetchWorkflow(api, normalizedWorkflowId),
    staleTime: 0,
    refetchOnMount: 'always',
  })

  const compensations = useInfiniteQuery({
    queryKey: ['jobs', 'workflow-compensations', normalizedWorkflowId, failedOnly],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) =>
      fetchWorkflowCompensations(api, normalizedWorkflowId, {
        failedOnly,
        limit: compensationsPageSize,
        after: pageParam,
      }),
    getNextPageParam: (p) => p.nextCursor,
    staleTime: 0,
    refetchOnMount: 'always',
  })

  const events = useInfiniteQuery({
    queryKey: ['jobs', 'workflow-events', normalizedWorkflowId],
    initialPageParam: undefined as number | undefined,
    queryFn: ({ pageParam }) =>
      fetchWorkflowEvents(api, normalizedWorkflowId, {
        afterRevision: pageParam,
        limit: eventsPageSize,
      }),
    getNextPageParam: (p) => (p.hasMore ? p.nextAfterRevision : undefined),
    staleTime: 0,
    refetchOnMount: 'always',
  })

  detailFetchingRef.current = detail.isFetching
  compFetchingRef.current = compensations.isFetching
  eventsFetchingRef.current = events.isFetching

  const refreshAll = useCallback(() => {
    if (detailFetchingRef.current) {
      pendingDetailRefresh.current = true
    } else {
      void detail.refetch()
    }

    if (compFetchingRef.current) {
      pendingCompRefresh.current = true
    } else {
      void compensations.refetch()
    }

    if (eventsFetchingRef.current) {
      pendingEventsRefresh.current = true
    } else {
      void events.refetch()
    }
  }, [detail, compensations, events])

  useEffect(() => {
    if (!detail.isFetching && pendingDetailRefresh.current) {
      pendingDetailRefresh.current = false
      void detail.refetch()
    }
  }, [detail.isFetching, detail.refetch])

  useEffect(() => {
    if (!compensations.isFetching && pendingCompRefresh.current) {
      pendingCompRefresh.current = false
      void compensations.refetch()
    }
  }, [compensations.isFetching, compensations.refetch])

  useEffect(() => {
    if (!events.isFetching && pendingEventsRefresh.current) {
      pendingEventsRefresh.current = false
      void events.refetch()
    }
  }, [events.isFetching, events.refetch])

  const canonicalTargetId = detail.data ? normalizeGuid(detail.data.id) : normalizedWorkflowId

  // Stay fresh while connected: refresh whenever a workflow or member run change arrives or the stream reconnects.
  useTopics([workflowsTopic, runsTopic])
  useStreamEvent('subscribed', refreshAll)
  useStreamEvent('change', (change) => {
    if (change.topic === workflowsTopic && normalizeGuid(change.id) === canonicalTargetId) {
      refreshAll()
    } else if (change.topic === runsTopic) {
      const projection = change.projection as { workflowId?: string } | undefined
      if (projection?.workflowId && normalizeGuid(projection.workflowId) === canonicalTargetId) {
        refreshAll()
      }
    }
  })

  const repairMutation = useMutation({
    mutationFn: (input: { action: WorkflowRepair; text: string }) =>
      runWorkflowRepair(api, module.id, input.action, input.text),
    onSettled: (_data, _err, vars) => {
      const targetId = normalizeGuid(vars.action.workflowId)
      // Re-read after both successes and failures: a failed row can follow a store write whose reply was lost.
      void client.invalidateQueries({ queryKey: ['jobs', 'workflow', targetId] })
      void client.invalidateQueries({ queryKey: ['jobs', 'workflow-compensations', targetId] })
      void client.invalidateQueries({ queryKey: ['jobs', 'workflow-events', targetId] })
      void client.invalidateQueries({ queryKey: ['jobs', 'workflows'] })
      void client.invalidateQueries({ queryKey: ['shell', 'attention'] })
      void client.invalidateQueries({ queryKey: ['shell', 'counts'] })
      onMutated?.()
    },
    onSuccess: (_data, vars) => {
      if (currentWorkflowIdRef.current !== normalizeGuid(vars.action.workflowId)) {
        return
      }

      setPendingRepair(null)
      setReason('')
      const label =
        vars.action.kind === 'resume'
          ? 'Compensation resumed.'
          : vars.action.kind === 'skip'
            ? `Waived compensation ${vars.action.fn} (${vars.action.compensationJobId}).`
            : vars.action.kind === 'retry'
              ? 'Workflow reopened for retry.'
              : 'Workflow marked Resolved.'
      setRepairFeedback({ tone: 'ok', message: label })
    },
    onError: (err, vars) => {
      if (currentWorkflowIdRef.current !== normalizeGuid(vars.action.workflowId)) {
        return
      }

      if (err instanceof DashboardApiError && err.status === 409) {
        setRepairFeedback({
          tone: 'error',
          message: `${err.message} The latest state is shown.`,
        })
        setPendingRepair(null)
        setReason('')
        return
      }

      setRepairFeedback({
        tone: 'error',
        message: err instanceof Error ? err.message : 'Repair action failed.',
      })
    },
  })

  const compensationRows = useMemo<WorkflowCompensationItem[]>(() => {
    const pages = compensations.data?.pages
    if (!pages) {
      return []
    }

    const seen = new Set<string>()
    const merged: WorkflowCompensationItem[] = []
    for (const p of pages) {
      for (const item of p.items) {
        if (!seen.has(item.descriptorId)) {
          seen.add(item.descriptorId)
          merged.push(item)
        }
      }
    }

    return merged
  }, [compensations.data?.pages])

  const eventRows = useMemo<WorkflowEventItem[]>(() => {
    const pages = events.data?.pages
    if (!pages) {
      return []
    }

    const seen = new Set<number>()
    const merged: WorkflowEventItem[] = []
    for (const p of pages) {
      for (const item of p.items) {
        if (!seen.has(item.revision)) {
          seen.add(item.revision)
          merged.push(item)
        }
      }
    }

    return merged
  }, [events.data?.pages])

  // A read that finds the workflow gone keeps the data it read before, so the 404 wins over that data.
  const gone = detail.error instanceof DashboardApiError && detail.error.status === 404

  if (gone) {
    return (
      <DetailPanel label={`Workflow ${normalizedWorkflowId}`} name="Workflow" id={normalizedWorkflowId}>
        <EmptyState role="alert" title="This workflow no longer exists." />
      </DetailPanel>
    )
  }

  const compensationsTabLabel = compensations.data
    ? `Compensations (${format.number(compensationRows.length)}${compensations.hasNextPage ? '+' : ''})`
    : 'Compensations'

  const eventsTabLabel = events.data
    ? `Timeline (${format.number(eventRows.length)}${events.hasNextPage ? '+' : ''})`
    : 'Timeline'

  return (
    <QueryState query={detail} label="Loading workflow" rows={4}>
      {(workflow) => {
        const hasResumeAction = workflow.availableActions.includes('resume')
        const hasSkipAction = workflow.availableActions.includes('skip')
        const hasResolveAction = workflow.availableActions.includes('resolve')
        const hasRetryAction = workflow.availableActions.includes('retry')
        const operateDisabledReason = canOperate ? undefined : needsOperatePermissionReason
        const activePendingRepair = canOperate && pendingRepair?.workflowId === workflow.id ? pendingRepair : null

        const submitRepair = () => {
          const trimmed = reason.trim()
          if (!canOperate || !activePendingRepair || trimmed.length === 0) {
            return
          }

          setRepairFeedback(null)
          repairMutation.mutate({
            action: activePendingRepair,
            text: trimmed,
          })
        }

        const cancelRepair = () => {
          setPendingRepair(null)
          setReason('')
        }

        const repairControls = (
          <>
            {repairFeedback ? (
              repairFeedback.tone === 'error' ? (
                <Banner tone="error">
                  <span role="alert">{repairFeedback.message}</span>
                </Banner>
              ) : (
                <Banner role="status">{repairFeedback.message}</Banner>
              )
            ) : null}
            {activePendingRepair ? (
              <RepairReasonForm
                pendingRepair={activePendingRepair}
                currentRevision={workflow.revision}
                reason={reason}
                setReason={setReason}
                onCancel={cancelRepair}
                onSubmit={submitRepair}
                isSubmitting={repairMutation.isPending}
              />
            ) : null}
          </>
        )

        return (
          <DetailPanel
            label={`Workflow ${workflow.id}`}
            name={workflow.name}
            id={workflow.id}
            status={workflowStatusMark(workflow.status)}
            detachTo={page ? undefined : `/jobs/workflows/${encodeURIComponent(workflow.id)}`}
            actions={
              <>
                {hasResumeAction ? (
                  <Button
                    onPress={() => {
                      if (!canOperate) {
                        return
                      }

                      setRepairFeedback(null)
                      setReason('')
                      setPendingRepair({
                        kind: 'resume',
                        workflowId: workflow.id,
                        expectedRevision: workflow.revision,
                      })
                    }}
                    disabledReason={operateDisabledReason}
                    isDisabled={repairMutation.isPending}
                  >
                    Resume compensation
                  </Button>
                ) : null}
                {hasResolveAction ? (
                  <Button
                    onPress={() => {
                      if (!canOperate) {
                        return
                      }

                      setRepairFeedback(null)
                      setReason('')
                      setPendingRepair({
                        kind: 'resolve',
                        workflowId: workflow.id,
                        expectedRevision: workflow.revision,
                      })
                    }}
                    disabledReason={operateDisabledReason}
                    isDisabled={repairMutation.isPending}
                  >
                    Resolve workflow
                  </Button>
                ) : null}
                {hasRetryAction ? (
                  <Button
                    onPress={() => {
                      if (!canOperate) {
                        return
                      }

                      setRepairFeedback(null)
                      setReason('')
                      setPendingRepair({
                        kind: 'retry',
                        workflowId: workflow.id,
                        expectedRevision: workflow.revision,
                      })
                    }}
                    disabledReason={operateDisabledReason}
                    isDisabled={repairMutation.isPending}
                  >
                    Retry workflow
                  </Button>
                ) : null}
                <Button onPress={refreshAll} isDisabled={detail.isFetching}>
                  Refresh
                </Button>
              </>
            }
            defaultTab={workflow.status === 'CompensationFailed' ? 'compensations' : 'overview'}
            tabs={[
              {
                id: 'overview',
                label: 'Overview',
                content: (
                  <WorkflowOverviewTab
                    workflow={workflow}
                    formatNumber={format.number}
                    repairControls={repairControls}
                  />
                ),
              },
              {
                id: 'compensations',
                label: compensationsTabLabel,
                content: (
                  <FieldGroup>
                    {repairControls}
                    <Actions>
                      <Button onPress={() => setFailedOnly((current) => !current)}>
                        {failedOnly ? 'Showing failed only — show all' : 'Show failed only'}
                      </Button>
                      <Text tone="hint">Undo payloads stay hidden in workflow views.</Text>
                    </Actions>
                    {compensations.isError && compensations.data ? (
                      <LoadError
                        kept
                        message="Could not refresh compensations."
                        onRetry={() => void compensations.refetch()}
                      />
                    ) : null}
                    <QueryState query={compensations} label="Loading compensations" rows={3}>
                      {() =>
                        compensationRows.length === 0 ? (
                          <EmptyState title={failedOnly ? 'No failed compensations' : 'No compensations registered'}>
                            {failedOnly
                              ? 'No failed undo jobs match this filter. Show all to check pending, queued, or running undo jobs.'
                              : 'This workflow has no static or dynamic compensations.'}
                          </EmptyState>
                        ) : (
                          <FieldGroup>
                            {compensationRows.map((item) => {
                              const isFailedUndo =
                                item.state === 'Scheduled' &&
                                item.undoJobId !== undefined &&
                                item.undoStatus !== undefined &&
                                item.undoStatus !== 'Succeeded' &&
                                item.undoStatus !== 'DueDone' &&
                                item.undoStatus !== 'Idle' &&
                                item.undoStatus !== 'Queued' &&
                                item.undoStatus !== 'InProgress'

                              return (
                                <FieldGrid key={item.descriptorId} columns={2}>
                                  <GridField label="Undo function">
                                    <Mono>{item.function}</Mono> <Tag>{item.isStatic ? 'Static' : 'Dynamic'}</Tag>
                                  </GridField>
                                  <GridField label="State">
                                    <Tag>{item.state}</Tag>
                                    {item.undoStatus ? <> · {statusLabel(item.undoStatus)}</> : null}
                                  </GridField>
                                  <GridField label="Step">
                                    <Link to={`/jobs/runs/${encodeURIComponent(item.stepId)}`}>
                                      <Mono>{item.stepName ?? item.stepId}</Mono>
                                    </Link>
                                  </GridField>
                                  <GridField label="Order">
                                    Ordinal {item.ordinal}
                                    {item.round !== undefined ? ` · Round ${item.round}` : ''}
                                    {item.isArmed ? ' · Armed' : ' · Unarmed'}
                                  </GridField>
                                  <GridField label="Undo job">
                                    {item.undoJobId ? (
                                      <Link to={`/jobs/runs/${encodeURIComponent(item.undoJobId)}`}>
                                        <Mono>{item.undoJobId}</Mono>
                                      </Link>
                                    ) : (
                                      'Not scheduled'
                                    )}
                                  </GridField>
                                  <GridField label="Retries">
                                    {format.number(item.retryCount)} / {format.number(item.retries)}
                                  </GridField>
                                  {item.failureFingerprint || item.exceptionMessage ? (
                                    <GridField label="Failure" span={2}>
                                      {item.failureFingerprint ? <Mono>{item.failureFingerprint}</Mono> : null}
                                      {item.exceptionMessage ? <Text tone="hint">{item.exceptionMessage}</Text> : null}
                                    </GridField>
                                  ) : null}
                                  {item.waivedBy ? (
                                    <GridField label="Waived" span={2}>
                                      By <Mono>{item.waivedBy}</Mono>
                                      {item.waivedAt ? (
                                        <>
                                          {' '}
                                          at <Timestamp value={item.waivedAt} />
                                        </>
                                      ) : null}
                                      {item.waivedReason ? <> — {item.waivedReason}</> : null}
                                    </GridField>
                                  ) : null}
                                  {hasSkipAction && isFailedUndo && item.undoJobId ? (
                                    <GridField label="Action" span={2}>
                                      <Button
                                        aria-label={`Skip compensation ${item.function} (${item.undoJobId})`}
                                        onPress={() => {
                                          if (!canOperate) {
                                            return
                                          }

                                          setRepairFeedback(null)
                                          setReason('')
                                          setPendingRepair({
                                            kind: 'skip',
                                            workflowId: workflow.id,
                                            expectedRevision: workflow.revision,
                                            compensationJobId: item.undoJobId!,
                                            fn: item.function,
                                          })
                                        }}
                                        disabledReason={operateDisabledReason}
                                        isDisabled={repairMutation.isPending}
                                      >
                                        Skip compensation
                                      </Button>
                                    </GridField>
                                  ) : null}
                                </FieldGrid>
                              )
                            })}
                            {compensations.hasNextPage ? (
                              <Button
                                onPress={() => void compensations.fetchNextPage()}
                                isDisabled={compensations.isFetchingNextPage}
                              >
                                Load more compensations
                              </Button>
                            ) : null}
                          </FieldGroup>
                        )
                      }
                    </QueryState>
                  </FieldGroup>
                ),
              },
              {
                id: 'events',
                label: eventsTabLabel,
                content: (
                  <FieldGroup>
                    {repairControls}
                    {events.isError && events.data ? (
                      <LoadError kept message="Could not refresh timeline." onRetry={() => void events.refetch()} />
                    ) : null}
                    <QueryState query={events} label="Loading workflow timeline" rows={3}>
                      {() =>
                        eventRows.length === 0 ? (
                          <EmptyState title="No events recorded">
                            Lifecycle events appear here as the workflow transitions.
                          </EmptyState>
                        ) : (
                          <FieldGroup>
                            {eventRows.map((evt) => (
                              <FieldGrid key={evt.revision} columns={2}>
                                <GridField label={`Revision ${evt.revision}`}>{eventKindLabel(evt.kind)}</GridField>
                                <GridField label="Status">
                                  <StatusMark {...workflowStatusMark(evt.status)} />
                                </GridField>
                                <GridField label="Occurred">
                                  <Timestamp value={evt.occurredAt} />
                                </GridField>
                                <GridField label="Details">
                                  {evt.endReason ? `Cause: ${evt.endReason}` : '—'}
                                  {evt.compensationRound !== undefined ? ` · Round ${evt.compensationRound}` : ''}
                                </GridField>
                                {evt.actor ? (
                                  <GridField label="Actor">
                                    <Mono>{evt.actor}</Mono>
                                  </GridField>
                                ) : null}
                                {evt.reason ? <GridField label="Reason">{evt.reason}</GridField> : null}
                                {evt.diagnostics ? (
                                  <GridField label="Diagnostics" span={2}>
                                    <Text tone="hint">{evt.diagnostics}</Text>
                                  </GridField>
                                ) : null}
                              </FieldGrid>
                            ))}
                            {events.hasNextPage ? (
                              <Button
                                onPress={() => void events.fetchNextPage()}
                                isDisabled={events.isFetchingNextPage}
                              >
                                Load more events
                              </Button>
                            ) : null}
                          </FieldGroup>
                        )
                      }
                    </QueryState>
                  </FieldGroup>
                ),
              },
              {
                id: 'waivers',
                label: `Waivers (${format.number(workflow.waivedCompensations.length)})`,
                content: (
                  <FieldGroup>
                    {repairControls}
                    {workflow.waivedCompensations.length === 0 ? (
                      <EmptyState title="No waived compensations">
                        Compensations skipped by an operator appear here with actor, reason, and timestamp.
                      </EmptyState>
                    ) : (
                      <FieldGroup>
                        {workflow.waivedCompensations.map((w: WaivedCompensation) => (
                          <FieldGrid key={w.compensationJobId} columns={2}>
                            <GridField label="Undo function">
                              <Mono>{w.function}</Mono> (ordinal {w.ordinal})
                            </GridField>
                            <GridField label="Actor">
                              <Mono>{w.actor}</Mono>
                            </GridField>
                            <GridField label="Waived at">
                              <Timestamp value={w.waivedAt} />
                            </GridField>
                            <GridField label="Undo job">
                              <Link to={`/jobs/runs/${encodeURIComponent(w.compensationJobId)}`}>
                                <Mono>{w.compensationJobId}</Mono>
                              </Link>
                            </GridField>
                            <GridField label="Reason" span={2}>
                              {w.reason}
                            </GridField>
                          </FieldGrid>
                        ))}
                      </FieldGroup>
                    )}
                  </FieldGroup>
                ),
              },
            ]}
          />
        )
      }}
    </QueryState>
  )
}

function WorkflowOverviewTab({
  workflow,
  formatNumber,
  repairControls,
}: {
  workflow: WorkflowDetail
  formatNumber: (value: number) => string
  repairControls: React.ReactNode
}) {
  return (
    <FieldGroup>
      {repairControls}
      <FieldGrid label="Workflow" columns={2}>
        <GridField label="Root function">
          <Mono>{workflow.rootFunction}</Mono>
        </GridField>
        <GridField label="Revision">{formatNumber(workflow.revision)}</GridField>
        <GridField label="Cause">{workflow.endReason ?? 'None'}</GridField>
        {workflow.schedulePolicyName ? (
          <GridField label="Schedule policy">
            <Mono>{workflow.schedulePolicyName}</Mono>
          </GridField>
        ) : null}
        {workflow.requestedScheduledAt && workflow.requestedScheduledAt !== workflow.scheduledAt ? (
          <GridField label="Requested due">
            <Timestamp value={workflow.requestedScheduledAt} />
          </GridField>
        ) : null}
        <GridField label="Deadline">
          {workflow.deadlineAt ? <Timestamp value={workflow.deadlineAt} /> : 'None'}
        </GridField>
        <GridField label="Tenant">{workflow.tenantId ? <Mono>{workflow.tenantId}</Mono> : 'System'}</GridField>
        <GridField label="Created">
          <Timestamp value={workflow.createdAt} />
        </GridField>
        <GridField label="Completed">
          {workflow.completedAt ? <Timestamp value={workflow.completedAt} /> : 'Not completed'}
        </GridField>
        {workflow.purgeAfter ? (
          <GridField label="Purge after" span={2}>
            <Timestamp value={workflow.purgeAfter} />
          </GridField>
        ) : null}
        <GridField label="Forward steps" span={2}>
          {formatCounts(workflow.stepCounts, formatNumber)}
        </GridField>
        <GridField label="Compensation steps" span={2}>
          {formatCounts(workflow.compensationStepCounts, formatNumber)}
        </GridField>
        {workflow.totalFailedCompensationCount > 0 ? (
          <GridField label="Failed compensations" span={2}>
            {formatNumber(workflow.totalFailedCompensationCount)}
            {workflow.hasMoreFailedCompensations ? ' (truncated in summary — see Compensations tab)' : ''}
          </GridField>
        ) : null}
      </FieldGrid>
    </FieldGroup>
  )
}

function RepairReasonForm({
  pendingRepair,
  currentRevision,
  reason,
  setReason,
  onCancel,
  onSubmit,
  isSubmitting,
}: {
  pendingRepair: WorkflowRepair
  currentRevision: number
  reason: string
  setReason: (value: string) => void
  onCancel: () => void
  onSubmit: () => void
  isSubmitting: boolean
}) {
  const sectionRef = useRef<HTMLElement>(null)
  const targetKey =
    pendingRepair.kind === 'skip'
      ? `${pendingRepair.workflowId}:${pendingRepair.kind}:${pendingRepair.compensationJobId}`
      : `${pendingRepair.workflowId}:${pendingRepair.kind}`

  useEffect(() => {
    const input = sectionRef.current?.querySelector<HTMLInputElement>('input')
    input?.focus()
  }, [targetKey])

  const title =
    pendingRepair.kind === 'resume'
      ? 'Resume failed compensations'
      : pendingRepair.kind === 'skip'
        ? `Skip compensation ${pendingRepair.fn} (${pendingRepair.compensationJobId})`
        : pendingRepair.kind === 'retry'
          ? 'Retry failed workflow'
          : 'Resolve workflow (accept outstanding rollback risk)'

  const staleNotice =
    currentRevision !== pendingRepair.expectedRevision
      ? `Workflow moved to revision ${currentRevision} while this form was open; confirming submits against revision ${pendingRepair.expectedRevision} and will be rejected if state changed.`
      : null

  return (
    <section ref={sectionRef} aria-label={title}>
      <FieldGroup>
        <Text tone="hint">
          {title} — recorded with your signed-in operator identity at revision {pendingRepair.expectedRevision}. A
          reason is required.
        </Text>
        {pendingRepair.kind === 'skip' ? (
          <Text tone="hint">
            Target undo job: <Mono>{pendingRepair.compensationJobId}</Mono>
          </Text>
        ) : null}
        {staleNotice ? <Banner>{staleNotice}</Banner> : null}
        <TextInputField
          label="Reason"
          value={reason}
          onChange={setReason}
          description="Explain why this repair action is safe to apply"
          maxLength={1000}
        />
        <Actions>
          <Button onPress={onSubmit} isDisabled={isSubmitting || reason.trim().length === 0}>
            Confirm
          </Button>
          <Button onPress={onCancel} isDisabled={isSubmitting}>
            Cancel
          </Button>
        </Actions>
      </FieldGroup>
    </section>
  )
}
