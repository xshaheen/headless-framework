import { useDashboard } from '@headless/dashboard-sdk'
import {
  Button,
  DetailPanel,
  FieldGrid,
  GridField,
  Mono,
  PageFrame,
  PageHeader,
  QueryState,
  Tag,
  Text,
  Timestamp,
  usePageFrame,
} from '@headless/dashboard-sdk/components'
import { ScheduledIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useInfiniteQuery } from '@headless/dashboard-sdk/query'
import { useSearchParams } from '@headless/dashboard-sdk/router'
import { useStreamEvent } from '@headless/dashboard-sdk/stream'
import { DataTable } from '@headless/dashboard-sdk/table'
import { useEffect, useMemo } from 'react'
import { CellText, JobsStats, StaleNotice } from '../parts.tsx'
import { fetchUnmatchedSignals, type UnmatchedSignalReply } from '../runs.ts'

const unmatchedPageLimit = 100

export default function UnmatchedSignalsView() {
  const { api } = useDashboard()
  const format = useFormat()
  const [, setParams] = useSearchParams()
  const signals = useInfiniteQuery({
    queryKey: ['jobs', 'unmatched-signals'],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => fetchUnmatchedSignals(api, unmatchedPageLimit, pageParam),
    getNextPageParam: (page) => page.nextCursor,
    staleTime: 0,
    refetchOnMount: 'always',
  })
  useStreamEvent('subscribed', () => {
    void signals.refetch()
  })

  const pages = signals.data?.pages
  const snapshotAt = pages?.[0]?.snapshotAt
  const rows = useMemo<UnmatchedSignalReply[]>(() => {
    if (!pages) {
      return []
    }

    const seen = new Set<string>()
    const merged: UnmatchedSignalReply[] = []

    for (const page of pages) {
      for (const reply of page.items) {
        if (!seen.has(reply.id)) {
          seen.add(reply.id)
          merged.push(reply)
        }
      }
    }

    return merged
  }, [pages])

  const frame = usePageFrame({ viewId: 'jobs.unmatched-signals', rows })
  const open = rows.find((row) => row.id === frame.openId)

  // Clear a stale ?open= selection with history replacement when a settled read drops the row so J/K navigation and
  // Back stay synchronized with the visible list.
  useEffect(() => {
    if (!signals.isSuccess || signals.isFetching || !frame.openId || open) {
      return
    }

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
  }, [signals.isSuccess, signals.isFetching, frame.openId, open, setParams])

  return (
    <PageFrame
      frame={frame}
      stats={<JobsStats />}
      header={
        <PageHeader
          title="Unmatched signals"
          count={signals.data ? format.count({ value: rows.length, capped: Boolean(signals.hasNextPage) }) : undefined}
          description={
            snapshotAt ? (
              <>
                Early replies waiting for a workflow wait to claim them. Payloads stay hidden. Snapshot taken{' '}
                <Timestamp value={snapshotAt} />.
              </>
            ) : (
              'Early replies waiting for a workflow wait to claim them. Payloads stay hidden.'
            )
          }
          actions={
            <>
              {signals.hasNextPage ? (
                <Button onPress={() => void signals.fetchNextPage()} isDisabled={signals.isFetchingNextPage}>
                  Load more
                </Button>
              ) : null}
              <Button onPress={() => void signals.refetch()} isDisabled={signals.isFetching}>
                Refresh
              </Button>
            </>
          }
        />
      }
      panel={open ? <UnmatchedSignalPanel reply={open} /> : undefined}
    >
      <StaleNotice what="these unmatched signals" onRefresh={() => void signals.refetch()} failed={signals.isError} />
      <QueryState query={signals} label="Loading unmatched signals" rows={3} shape="table">
        {() => (
          <DataTable
            label="Unmatched signals"
            frame={frame}
            rows={rows}
            hasMore={Boolean(signals.hasNextPage)}
            isLoadingMore={signals.isFetchingNextPage}
            onLoadMore={() => void signals.fetchNextPage()}
            emptyIcon={ScheduledIcon}
            emptyTitle="No unmatched early replies"
            emptyState="A signal delivered before its workflow is enqueued appears here until claimed or expired."
            columns={[
              {
                id: 'signalName',
                header: 'Signal',
                cell: (row) => (
                  <CellText title={row.signalName}>
                    <Mono preserveWhitespace>{row.signalName}</Mono>
                  </CellText>
                ),
                isRowHeader: true,
                kind: 'id',
                width: '1.5fr',
              },
              {
                id: 'occurrence',
                header: 'Occurrence',
                cell: (row) => (
                  <CellText title={row.occurrence}>
                    <Mono preserveWhitespace>{row.occurrence}</Mono>
                  </CellText>
                ),
                kind: 'id',
                width: '1.5fr',
              },
              {
                id: 'version',
                header: 'Version',
                cell: (row) => (
                  <CellText title={row.version}>
                    <Tag variant="square">{row.version}</Tag>
                  </CellText>
                ),
                priority: 2,
                width: 100,
              },
              {
                id: 'scope',
                header: 'Scope',
                cell: (row) => (
                  <CellText title={row.tenantId ?? 'System'}>
                    {row.tenantId ? <Mono preserveWhitespace>{row.tenantId}</Mono> : <Text tone="faint">System</Text>}
                  </CellText>
                ),
                priority: 2,
                width: '1fr',
              },
              {
                id: 'receivedAt',
                header: 'Received',
                cell: (row) => (
                  <CellText>
                    <Timestamp value={row.receivedAt} />
                  </CellText>
                ),
                kind: 'time',
                width: 130,
              },
              {
                id: 'expiresAt',
                header: 'Expires',
                cell: (row) => (
                  <CellText>
                    <Timestamp value={row.expiresAt} />
                  </CellText>
                ),
                kind: 'time',
                width: 130,
              },
            ]}
          />
        )}
      </QueryState>
    </PageFrame>
  )
}

function UnmatchedSignalPanel({ reply }: { reply: UnmatchedSignalReply }) {
  return (
    <DetailPanel
      label={`Unmatched signal ${reply.signalName} ${reply.occurrence}`}
      name={reply.signalName}
      id={reply.occurrence}
      status={{ tone: 'sched', label: 'Unmatched' }}
      tabs={[
        {
          id: 'overview',
          label: 'Overview',
          content: (
            <FieldGrid label="Early reply">
              <GridField label="Signal" span={2}>
                <Mono preserveWhitespace>{reply.signalName}</Mono>
              </GridField>
              <GridField label="Occurrence" span={2}>
                <Mono preserveWhitespace>{reply.occurrence}</Mono>
              </GridField>
              <GridField label="Version">
                <Mono>{reply.version}</Mono>
              </GridField>
              <GridField label="Scope">
                {reply.tenantId ? <Mono preserveWhitespace>{reply.tenantId}</Mono> : 'System'}
              </GridField>
              <GridField label="Received" span={2}>
                <Timestamp value={reply.receivedAt} />
              </GridField>
              <GridField label="Expires" span={2}>
                <Timestamp value={reply.expiresAt} />
              </GridField>
              <GridField label="Payload" span={2}>
                <Text tone="faint">Hidden in the dashboard</Text>
              </GridField>
            </FieldGrid>
          ),
        },
      ]}
    />
  )
}
