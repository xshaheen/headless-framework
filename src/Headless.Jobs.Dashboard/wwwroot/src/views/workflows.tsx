import { useDashboard } from '@headless/dashboard-sdk'
import {
  Banner,
  Button,
  FilterSelect,
  FilterToolbar,
  Mono,
  PageFrame,
  PageHeader,
  QueryState,
  StatusMark,
  Timestamp,
  usePageFrame,
} from '@headless/dashboard-sdk/components'
import { RunsIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useInfiniteQuery, useQueryClient } from '@headless/dashboard-sdk/query'
import { useSearchParams } from '@headless/dashboard-sdk/router'
import { useStreamEvent, useTopics } from '@headless/dashboard-sdk/stream'
import { DataTable } from '@headless/dashboard-sdk/table'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { CellText, JobsStats, StaleNotice } from '../parts.tsx'
import { isRemovalChange } from '../runs.ts'
import { WorkflowPanel } from '../workflow-panel.tsx'
import {
  fetchWorkflows,
  normalizeWorkflowId,
  workflowStatusLabel,
  workflowStatusMark,
  workflowStatuses,
  workflowsTopic,
  type WorkflowList,
  type WorkflowListItem,
  type WorkflowStatus,
} from '../workflows.ts'

const workflowsPageLimit = 50

interface WorkflowInfiniteData {
  pages: WorkflowList[]
  pageParams: unknown[]
}

function parseStatus(raw: string | null): WorkflowStatus | undefined {
  if (!raw) {
    return undefined
  }

  return workflowStatuses.find((candidate) => candidate.toLowerCase() === raw.toLowerCase())
}

export default function WorkflowsView() {
  const { api } = useDashboard()
  const format = useFormat()
  const client = useQueryClient()
  const [params, setParams] = useSearchParams()
  const statusFilter = parseStatus(params.get('status'))
  const queryKey = useMemo(() => ['jobs', 'workflows', statusFilter ?? 'all'] as const, [statusFilter])
  const pendingRefresh = useRef(false)
  const isFetchingRef = useRef(false)
  const [newWorkflowIds, setNewWorkflowIds] = useState<ReadonlySet<string>>(() => new Set())

  const workflows = useInfiniteQuery({
    queryKey,
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) =>
      fetchWorkflows(api, {
        status: statusFilter,
        limit: workflowsPageLimit,
        after: pageParam,
      }),
    getNextPageParam: (page) => page.nextCursor,
    staleTime: 0,
    refetchOnMount: 'always',
  })

  isFetchingRef.current = workflows.isFetching

  useEffect(() => {
    setNewWorkflowIds(new Set())
    pendingRefresh.current = false
  }, [statusFilter])

  const requestRefresh = useCallback(() => {
    if (isFetchingRef.current) {
      pendingRefresh.current = true
    } else {
      setNewWorkflowIds(new Set())
      void workflows.refetch()
    }
  }, [workflows])

  useEffect(() => {
    if (!workflows.isFetching && pendingRefresh.current) {
      pendingRefresh.current = false
      setNewWorkflowIds(new Set())
      void workflows.refetch()
    }
  }, [workflows.isFetching, workflows.refetch])

  useTopics([workflowsTopic])
  useStreamEvent('subscribed', requestRefresh)
  useStreamEvent('change', (change) => {
    if (change.topic !== workflowsTopic) {
      return
    }

    const canonicalId = normalizeWorkflowId(change.id)
    const cached = client.getQueryData<WorkflowInfiniteData>(queryKey)

    // Cold initial GET still in flight: queue one follow-up read so a final transition arriving mid-fetch is never lost.
    if (!cached || isFetchingRef.current) {
      pendingRefresh.current = true
      return
    }

    if (isRemovalChange(change)) {
      setNewWorkflowIds((current) => {
        if (!current.has(canonicalId)) {
          return current
        }

        const next = new Set(current)
        next.delete(canonicalId)
        return next
      })
      client.setQueryData<WorkflowInfiniteData>(queryKey, (existing) => {
        if (!existing) {
          return existing
        }

        let removed = false
        const pages = existing.pages.map((page) => {
          const filtered = page.items.filter((item) => normalizeWorkflowId(item.id) !== canonicalId)
          if (filtered.length !== page.items.length) {
            removed = true
            return { ...page, items: filtered }
          }
          return page
        })

        if (!removed) {
          return existing
        }

        const adjustedPages = pages.map((page, index) =>
          index === 0 && page.count !== undefined ? { ...page, count: Math.max(0, page.count - 1) } : page,
        )
        return { ...existing, pages: adjustedPages }
      })
      return
    }

    const projection = change.projection as Partial<WorkflowListItem> | undefined
    const hasRow = cached.pages.some((page) => page.items.some((item) => normalizeWorkflowId(item.id) === canonicalId))

    if (projection && typeof projection.id === 'string' && typeof projection.status === 'string') {
      const matchesFilter = !statusFilter || projection.status === statusFilter
      if (hasRow) {
        client.setQueryData<WorkflowInfiniteData>(queryKey, (existing) => {
          if (!existing) {
            return existing
          }

          let removedFromFilter = false
          const pages = existing.pages.map((page) => {
            const nextItems: WorkflowListItem[] = []
            for (const item of page.items) {
              if (normalizeWorkflowId(item.id) !== canonicalId) {
                nextItems.push(item)
                continue
              }

              if (typeof projection.revision === 'number' && projection.revision < item.revision) {
                nextItems.push(item)
                continue
              }

              if (!matchesFilter) {
                removedFromFilter = true
                continue
              }

              nextItems.push({
                ...item,
                ...projection,
                currentCompensationRound:
                  projection.currentCompensationRound && projection.currentCompensationRound > 0
                    ? projection.currentCompensationRound
                    : item.currentCompensationRound,
              })
            }
            return { ...page, items: nextItems }
          })

          if (!removedFromFilter) {
            return { ...existing, pages }
          }

          const adjustedPages = pages.map((page, index) =>
            index === 0 && page.count !== undefined ? { ...page, count: Math.max(0, page.count - 1) } : page,
          )
          return { ...existing, pages: adjustedPages }
        })
        return
      }

      if (matchesFilter) {
        setNewWorkflowIds((current) => {
          if (current.has(canonicalId)) {
            return current
          }

          const next = new Set(current)
          next.add(canonicalId)
          return next
        })
      }

      return
    }

    // Bare workflow notification without a projection: refresh only if the changed row is already loaded,
    // otherwise announce a new matching row without reloading every loaded page.
    if (hasRow) {
      requestRefresh()
    } else {
      setNewWorkflowIds((current) => {
        if (current.has(canonicalId)) {
          return current
        }

        const next = new Set(current)
        next.add(canonicalId)
        return next
      })
    }
  })

  const pages = workflows.data?.pages
  const firstPage = pages?.[0]
  const rows = useMemo<WorkflowListItem[]>(() => {
    if (!pages) {
      return []
    }

    const seen = new Set<string>()
    const merged: WorkflowListItem[] = []

    for (const page of pages) {
      for (const item of page.items) {
        if (!seen.has(item.id)) {
          seen.add(item.id)
          merged.push(item)
        }
      }
    }

    return merged
  }, [pages])

  const frame = usePageFrame({ viewId: 'jobs.workflows', rows })

  const clearOpenParam = useCallback(() => {
    setParams(
      (current) => {
        if (!current.has('open')) {
          return current
        }

        const next = new URLSearchParams(current)
        next.delete('open')
        return next
      },
      { replace: true },
    )
  }, [setParams])

  const setStatus = (nextStatus: string) => {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        if (!nextStatus) {
          next.delete('status')
        } else {
          next.set('status', nextStatus)
        }
        next.delete('open')
        return next
      },
      { replace: true },
    )
  }

  const headerCount =
    firstPage?.count !== undefined
      ? format.count({ value: firstPage.count, capped: Boolean(firstPage.countCapped) })
      : workflows.data
        ? format.count({ value: rows.length, capped: Boolean(workflows.hasNextPage) })
        : undefined

  return (
    <PageFrame
      frame={frame}
      stats={<JobsStats />}
      header={
        <PageHeader
          title={statusFilter === 'CompensationFailed' ? 'Workflows needing repair' : 'Workflows'}
          count={headerCount}
          description={
            statusFilter === 'CompensationFailed'
              ? 'Workflows halted in CompensationFailed awaiting operator resume, skip, or resolve.'
              : 'Durable job workflows with rollback status, event timeline, and operator repair controls.'
          }
          actions={
            <>
              {workflows.hasNextPage ? (
                <Button onPress={() => void workflows.fetchNextPage()} isDisabled={workflows.isFetchingNextPage}>
                  Load more
                </Button>
              ) : null}
              <Button onPress={requestRefresh} isDisabled={workflows.isFetching}>
                Refresh
              </Button>
            </>
          }
        />
      }
      panel={
        frame.openId ? (
          <WorkflowPanel
            key={normalizeWorkflowId(frame.openId)}
            workflowId={normalizeWorkflowId(frame.openId)}
            onMutated={requestRefresh}
            onNotFound={clearOpenParam}
          />
        ) : undefined
      }
    >
      <FilterToolbar label="Filter workflows">
        <FilterSelect
          label="Status"
          value={statusFilter ?? ''}
          onChange={setStatus}
          options={[
            { value: '', label: 'All statuses' },
            { value: 'CompensationFailed', label: 'Compensation failed (needs repair)' },
            ...workflowStatuses
              .filter((s) => s !== 'CompensationFailed')
              .map((s) => ({ value: s, label: workflowStatusLabel(s) })),
          ]}
        />
      </FilterToolbar>
      {newWorkflowIds.size > 0 ? (
        <Banner>
          <span>
            {newWorkflowIds.size === 1
              ? '1 new workflow arrived.'
              : `${format.number(newWorkflowIds.size)} new workflows arrived.`}
          </span>{' '}
          <Button onPress={requestRefresh} isDisabled={workflows.isFetching}>
            Show new workflows
          </Button>
        </Banner>
      ) : null}
      <StaleNotice what="these workflows" onRefresh={requestRefresh} failed={workflows.isError} />
      <QueryState query={workflows} label="Loading workflows" rows={4} shape="table">
        {() => (
          <DataTable
            label="Workflows"
            frame={frame}
            rows={rows}
            hasMore={Boolean(workflows.hasNextPage)}
            isLoadingMore={workflows.isFetchingNextPage}
            onLoadMore={() => void workflows.fetchNextPage()}
            emptyIcon={RunsIcon}
            emptyTitle={
              statusFilter === 'CompensationFailed' ? 'No workflows need repair' : 'No workflows match this filter'
            }
            emptyState={
              statusFilter === 'CompensationFailed'
                ? 'Workflows whose rollback hits a failed undo job appear here for operator action.'
                : 'Enqueued durable job workflows appear here.'
            }
            columns={[
              {
                id: 'name',
                header: 'Workflow',
                cell: (row) => (
                  <CellText title={row.name}>
                    <Mono preserveWhitespace>{row.name}</Mono>
                  </CellText>
                ),
                isRowHeader: true,
                kind: 'id',
                width: '1.5fr',
              },
              {
                id: 'status',
                header: 'Status',
                cell: (row) => <StatusMark {...workflowStatusMark(row.status)} />,
                width: '1.2fr',
              },
              {
                id: 'rootFunction',
                header: 'Root function',
                cell: (row) => (
                  <CellText title={row.rootFunction}>
                    <Mono>{row.rootFunction}</Mono>
                  </CellText>
                ),
                width: '1.5fr',
              },
              {
                id: 'cause',
                header: 'Cause',
                cell: (row) => <CellText>{row.endReason ?? '—'}</CellText>,
                width: '0.9fr',
              },
              {
                id: 'deadlineAt',
                header: 'Deadline',
                kind: 'time',
                cell: (row) => (row.deadlineAt ? <Timestamp value={row.deadlineAt} /> : <CellText>—</CellText>),
                width: '1.1fr',
              },
              {
                id: 'failedUndos',
                header: 'Failed undos',
                cell: (row) => (
                  <CellText>
                    {row.failedCompensationCount > 0 ? format.number(row.failedCompensationCount) : '—'}
                  </CellText>
                ),
                width: '0.8fr',
              },
              {
                id: 'createdAt',
                header: 'Created',
                cell: (row) => <Timestamp value={row.createdAt} />,
                width: '1.1fr',
              },
            ]}
          />
        )}
      </QueryState>
    </PageFrame>
  )
}
