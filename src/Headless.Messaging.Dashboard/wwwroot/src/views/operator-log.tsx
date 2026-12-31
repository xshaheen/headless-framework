import { useDashboard } from '@headless/dashboard-sdk'
import {
  Banner,
  FilterSelect,
  FilterToolbar,
  LoadError,
  Mono,
  PageFrame,
  PageHeader,
  Skeleton,
  StatusMark,
  usePageFrame,
  Timestamp,
} from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { useInfiniteQuery } from '@headless/dashboard-sdk/query'
import { useSearchParams } from '@headless/dashboard-sdk/router'
import { DataTable } from '@headless/dashboard-sdk/table'
import { OperatorLogIcon } from '@headless/dashboard-sdk/icons'
import type { DashboardStateRole } from '@headless/dashboard-sdk'
import { nodeQuery } from '../messages.ts'
import { CellText, NodeSwitch, useNode } from '../parts.tsx'

export interface OperatorReceipt {
  operationId: string
  targetKind: string
  operationType: string
  outcome: string
  actor: string
  reason?: string | null
  createdAt: string
  storageId?: string | null
  messageName?: string | null
  messageId?: string | null
  outboxName?: string | null
}

interface ReceiptPage {
  items: OperatorReceipt[]
  nextCursor?: string | null
}

const targetKinds = ['Inbox', 'ScheduledDelivery', 'Published'] as const
const targetLabels: Readonly<Record<string, string>> = {
  Inbox: 'Received',
  ScheduledDelivery: 'Scheduled delivery',
  Published: 'Published',
}

// The ledger records a storage operation; the log names it as the command an operator chose.
const operationLabels: Readonly<Record<string, string>> = {
  Hold: 'Hold',
  ReleaseHold: 'Release',
  ForceReprocess: 'Re-execute',
  Discard: 'Discard',
  Purge: 'Purge',
  Cleanup: 'Cleanup',
  Revoke: 'Revoke',
  DispatchNow: 'Dispatch now',
  Resend: 'Re-send',
}

// A receipt is applied or one of the refusals (NotFound, StateConflict, Active, Held, KeyParked, OperationConflict): a refused
// action changed nothing, so it reads as off, not as a failure.
function outcomeTone(outcome: string): DashboardStateRole {
  return outcome === 'Applied' ? 'ok' : 'off'
}

/** The operator ledger in the main store, newest first: every audited intervention, a refused one included. */
export default function OperatorLogView() {
  const { api } = useDashboard()
  const { node } = useNode()
  const [params, setParams] = useSearchParams()
  const targetKind = params.get('targetKind') ?? ''
  const receipts = useInfiniteQuery({
    queryKey: ['messaging', 'receipts', node, targetKind],
    staleTime: 0,
    refetchOnMount: 'always',
    initialPageParam: '',
    queryFn: ({ pageParam }) =>
      api.request<ReceiptPage>({
        method: 'GET',
        path: 'messaging/receipts',
        query: {
          ...(targetKind ? { targetKind } : {}),
          ...(pageParam ? { after: pageParam } : {}),
          ...nodeQuery(node),
        },
      }),
    getNextPageParam: (page) => page.nextCursor ?? undefined,
  })
  const rows = (receipts.data?.pages ?? [])
    .flatMap((page) => page.items)
    .map((receipt) => ({ ...receipt, id: receipt.operationId }))
  const frame = usePageFrame({ viewId: 'messaging.operator-log', rows })
  const noLedger = receipts.error instanceof DashboardApiError && receipts.error.status === 501

  return (
    <PageFrame
      frame={frame}
      header={
        <PageHeader
          title="Operator log"
          description="Every intervention an operator made on a stored message, newest first, a refused one included."
          toolbar={
            <FilterToolbar active={targetKind ? 1 : 0}>
              <NodeSwitch />
              <FilterSelect
                label="Target"
                emptyLabel="All targets"
                value={targetKind}
                onChange={(value) =>
                  setParams(
                    (current) => {
                      const next = new URLSearchParams(current)

                      if (value) {
                        next.set('targetKind', value)
                      } else {
                        next.delete('targetKind')
                      }

                      return next
                    },
                    { replace: true },
                  )
                }
                options={targetKinds.map((value) => ({ value, label: targetLabels[value] ?? value }))}
              />
            </FilterToolbar>
          }
        />
      }
    >
      {noLedger ? (
        <Banner role="status">This store keeps no operator ledger, so no intervention is recorded.</Banner>
      ) : receipts.isError ? (
        <LoadError message={receipts.error.message} onRetry={() => void receipts.refetch()} />
      ) : receipts.isPending ? (
        <Skeleton label="Loading the operator log" rows={6} shape="table" />
      ) : (
        <DataTable
          label="Operator log"
          frame={frame}
          rows={rows}
          emptyIcon={OperatorLogIcon}
          emptyTitle="No interventions yet"
          emptyState="No operator has acted on a stored message yet. An entry appears each time one re-executes, discards, holds, releases, purges, dispatches, or revokes a message."
          hasMore={receipts.hasNextPage}
          isLoadingMore={receipts.isFetchingNextPage}
          onLoadMore={() => void receipts.fetchNextPage()}
          columns={[
            {
              id: 'operation',
              header: 'Action',
              cell: (row) => (
                <CellText
                  title={row.reason ?? undefined}
                >{`${operationLabels[row.operationType] ?? row.operationType} · ${targetLabels[row.targetKind] ?? row.targetKind}`}</CellText>
              ),
              isRowHeader: true,
              width: '1fr',
            },
            {
              id: 'outcome',
              header: 'Outcome',
              cell: (row) => (
                <CellText>
                  <StatusMark tone={outcomeTone(row.outcome)} label={row.outcome} />
                </CellText>
              ),
              kind: 'status',
              width: 110,
            },
            {
              id: 'message',
              header: 'Message',
              cell: (row) => (
                <CellText title={row.messageId ?? undefined}>
                  <Mono>
                    {[
                      row.messageName ?? row.messageId ?? row.storageId,
                      row.outboxName ? `(${row.outboxName})` : undefined,
                    ]
                      .filter(Boolean)
                      .join(' ')}
                  </Mono>
                </CellText>
              ),
              kind: 'id',
              priority: 2,
              width: '2fr',
            },
            {
              id: 'actor',
              header: 'Operator',
              cell: (row) => <CellText title={row.actor}>{row.actor}</CellText>,
              width: '1fr',
            },
            {
              id: 'reason',
              header: 'Reason',
              cell: (row) => <CellText title={row.reason ?? undefined}>{row.reason ?? ''}</CellText>,
              priority: 2,
              width: '2fr',
            },
            { id: 'at', header: 'At', cell: (row) => <Timestamp value={row.createdAt} />, kind: 'time', width: 110 },
          ]}
        />
      )}
    </PageFrame>
  )
}
