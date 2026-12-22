import { useDashboard } from '@headless/dashboard-sdk'
import {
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
import { useInfiniteQuery } from '@headless/dashboard-sdk/query'
import { useSearchParams } from '@headless/dashboard-sdk/router'
import { useStreamEvent, useTopics } from '@headless/dashboard-sdk/stream'
import { DataTable } from '@headless/dashboard-sdk/table'
import { useCallback, useEffect, useMemo, useRef } from 'react'
import { CellText, JobsStats, StaleNotice } from '../parts.tsx'
import { runsTopic } from '../runs.ts'
import { WorkflowPanel } from '../workflow-panel.tsx'
import {
  fetchWorkflows,
  workflowStatusLabel,
  workflowStatusMark,
  workflowStatuses,
  workflowsTopic,
  type WorkflowListItem,
  type WorkflowStatus,
} from '../workflows.ts'

const workflowsPageLimit = 50

function parseStatus(raw: string | null): WorkflowStatus | undefined {
  if (!raw) {
    return undefined
  }

  return workflowStatuses.find((candidate) => candidate.toLowerCase() === raw.toLowerCase())
}

export default function WorkflowsView() {
  const { api } = useDashboard()
  const format = useFormat()
  const [params, setParams] = useSearchParams()
  const statusFilter = parseStatus(params.get('status'))
  const pendingRefresh = useRef(false)

  const workflows = useInfiniteQuery({
    queryKey: ['jobs', 'workflows', statusFilter ?? 'all'],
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

  const requestRefresh = useCallback(() => {
    if (workflows.isFetchingNextPage) {
      pendingRefresh.current = true
    } else {
      void workflows.refetch()
    }
  }, [workflows])

  useEffect(() => {
    if (!workflows.isFetchingNextPage && pendingRefresh.current) {
      pendingRefresh.current = false
      void workflows.refetch()
    }
  }, [workflows])

  useTopics([workflowsTopic, runsTopic])
  useStreamEvent('subscribed', requestRefresh)
  useStreamEvent('change', (change) => {
    if (change.topic === workflowsTopic || change.topic === runsTopic) {
      requestRefresh()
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
              <Button onPress={() => void workflows.refetch()} isDisabled={workflows.isFetching}>
                Refresh
              </Button>
            </>
          }
        />
      }
      panel={
        frame.openId ? (
          <WorkflowPanel
            key={frame.openId}
            workflowId={frame.openId}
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
      <StaleNotice what="these workflows" onRefresh={() => void workflows.refetch()} failed={workflows.isError} />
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
