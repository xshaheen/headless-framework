import { useDashboard } from '@headless/dashboard-sdk'
import {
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
import { useQuery } from '@headless/dashboard-sdk/query'
import { useStreamEvent } from '@headless/dashboard-sdk/stream'
import { DataTable } from '@headless/dashboard-sdk/table'
import { CellText, JobsStats, StaleNotice } from '../parts.tsx'
import { fetchUnmatchedSignals, type UnmatchedSignalReply } from '../runs.ts'

interface UnmatchedSignalRow extends UnmatchedSignalReply {
  id: string
}

const unmatchedPageLimit = 100

export default function UnmatchedSignalsView() {
  const { api } = useDashboard()
  const format = useFormat()
  const signals = useQuery({
    queryKey: ['jobs', 'unmatched-signals'],
    queryFn: () => fetchUnmatchedSignals(api, unmatchedPageLimit + 1),
    staleTime: 0,
    refetchOnMount: 'always',
  })
  useStreamEvent('subscribed', () => {
    void signals.refetch()
  })
  const raw = signals.data ?? []
  const capped = raw.length > unmatchedPageLimit
  const rows: UnmatchedSignalRow[] = raw.slice(0, unmatchedPageLimit).map((reply) => ({
    ...reply,
    id: JSON.stringify([reply.tenantId ?? null, reply.signalName, reply.occurrence]),
  }))
  const frame = usePageFrame({ viewId: 'jobs.unmatched-signals', rows })
  const open = rows.find((row) => row.id === frame.openId)

  return (
    <PageFrame
      frame={frame}
      stats={<JobsStats />}
      header={
        <PageHeader
          title="Unmatched signals"
          count={signals.data ? format.count({ value: rows.length, capped }) : undefined}
          description="Early replies waiting for a workflow wait to claim them. Payloads stay hidden."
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
            emptyIcon={ScheduledIcon}
            emptyTitle="No unmatched early replies"
            emptyState="A signal delivered before its workflow is enqueued appears here until claimed or expired."
            columns={[
              {
                id: 'signalName',
                header: 'Signal',
                cell: (row) => (
                  <CellText title={row.signalName}>
                    <Mono>{row.signalName}</Mono>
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
                    <Mono>{row.occurrence}</Mono>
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
                    {row.tenantId ? <Mono>{row.tenantId}</Mono> : <Text tone="faint">System</Text>}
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

function UnmatchedSignalPanel({ reply }: { reply: UnmatchedSignalRow }) {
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
                <Mono>{reply.signalName}</Mono>
              </GridField>
              <GridField label="Occurrence" span={2}>
                <Mono>{reply.occurrence}</Mono>
              </GridField>
              <GridField label="Version">
                <Mono>{reply.version}</Mono>
              </GridField>
              <GridField label="Scope">{reply.tenantId ? <Mono>{reply.tenantId}</Mono> : 'System'}</GridField>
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
