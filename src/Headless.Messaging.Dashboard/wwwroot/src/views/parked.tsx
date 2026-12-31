import { useDashboard, useModule } from '@headless/dashboard-sdk'
import { CommandAction, useAllowedActions } from '@headless/dashboard-sdk/commands'
import {
  Banner,
  Button,
  FilterToolbar,
  Mono,
  PageFrame,
  PageHeader,
  QueryState,
  StatusMark,
  Timestamp,
  usePageFrame,
} from '@headless/dashboard-sdk/components'
import { FilterCombobox } from '@headless/dashboard-sdk/combobox'
import { CancelIcon, HoldIcon, RetryIcon, type IconComponent } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQuery } from '@headless/dashboard-sdk/query'
import { Link, useSearchParams } from '@headless/dashboard-sdk/router'
import { useTopics } from '@headless/dashboard-sdk/stream'
import { DataTable } from '@headless/dashboard-sdk/table'
import { useEffect } from 'react'
import { nodeQuery, useMessagingCommands, type MessageCommandName } from '../messages.ts'
import {
  CellText,
  commandReach,
  MessagingStats,
  NodeSwitch,
  StaleNotice,
  useConsumers,
  useNode,
  useNodeReset,
} from '../parts.tsx'

/** One parked key, named by the message that parks it: the store keeps only a hash of the key. */
export interface ParkedKey {
  /** The object id of the message that parks the key. */
  id: string
  messageId: string
  name: string
  consumer: string
  lane: string
  /** `Failed`, unless the row is a replay that lost its consumer before it finished. */
  status: string
  tenantId?: string | null
  /** Missing for a replay that never finished. */
  failedAt?: string | null
  parkedMessages: number
}

export interface ParkedKeyList {
  store: string
  supported: boolean
  items: ParkedKey[]
  totalCount: number
  /** Why the store cannot list its parked keys, when it cannot. */
  reason?: string | null
}

const perPage = 20

const rowActions: readonly { name: MessageCommandName; variant?: 'danger'; icon: IconComponent }[] = [
  { name: 're-execute', icon: RetryIcon },
  { name: 'discard', variant: 'danger', icon: CancelIcon },
]

export default function ParkedView() {
  const { api } = useDashboard()
  const module = useModule()
  const format = useFormat()
  const [params, setParams] = useSearchParams()
  const { node } = useNode()
  const consumer = params.get('consumer') ?? ''
  const consumers = useConsumers()
  const commands = useMessagingCommands()
  useTopics(node ? [`messaging.received@${node}`] : [])
  useNodeReset()
  const page = Math.max(Number.parseInt(params.get('page') ?? '1', 10) || 1, 1)
  const parked = useQuery({
    queryKey: ['messaging', 'parked', node, consumer, page],
    staleTime: 0,
    // No event announces a key that parks or is released on another host, so an open view asks again.
    refetchInterval: 15_000,
    refetchOnMount: 'always',
    queryFn: () =>
      api.request<ParkedKeyList>({
        method: 'GET',
        path: 'messaging/received/parked',
        query: {
          ...(consumer ? { consumer } : {}),
          page: String(page),
          perPage: String(perPage),
          ...nodeQuery(node),
        },
      }),
  })
  const rows = parked.data?.items ?? []
  const allowed = useAllowedActions('received', rows)
  const frame = usePageFrame({ viewId: 'messaging.parked', rows })
  const total = parked.data?.totalCount ?? 0
  const pages = Math.max(Math.ceil(total / perPage), 1)
  const nodeSuffix = node ? `&node=${encodeURIComponent(node)}` : ''
  // Only a consumer that parks can have a row, but one that parked before its setting changed still can: a link names it.
  const consumerOptions = [
    ...new Set([
      ...(consumers.data ?? []).filter((item) => item.keyFailure === 'park').map((item) => item.identity),
      ...(consumer ? [consumer] : []),
    ]),
  ]
    .sort()
    .map((value) => ({ value, label: value }))

  function update(change: (next: URLSearchParams) => void) {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        change(next)

        return next
      },
      { replace: true },
    )
  }

  function goTo(target: number) {
    update((next) => (target > 1 ? next.set('page', String(target)) : next.delete('page')))
  }

  // Releasing the last key of the last page empties it, and an empty page would read as no parked keys at all.
  const isPastEnd = parked.data?.supported === true && !parked.isPlaceholderData && page > pages
  useEffect(() => {
    if (isPastEnd) {
      goTo(pages)
    }
  })

  return (
    <PageFrame
      frame={frame}
      stats={<MessagingStats />}
      header={
        <PageHeader
          title="Parked keys"
          count={parked.data?.supported ? format.number(total) : undefined}
          description="Keys whose later messages wait until the failed message is re-executed or discarded, longest parked first."
          toolbar={
            <FilterToolbar active={consumer ? 1 : 0}>
              <NodeSwitch />
              <FilterCombobox
                label="Consumer"
                emptyLabel="Any consumer"
                value={consumer}
                onChange={(value) =>
                  update((next) => {
                    next.delete('page')

                    if (value) {
                      next.set('consumer', value)
                    } else {
                      next.delete('consumer')
                    }
                  })
                }
                options={consumerOptions}
              />
            </FilterToolbar>
          }
        />
      }
    >
      <StaleNotice what="these keys" onRefresh={() => void parked.refetch()} failed={parked.isError} />
      <QueryState query={parked} label="Loading parked keys" rows={6} shape="table">
        {(data) =>
          data.supported ? (
            <>
              <DataTable
                label="Parked keys"
                frame={frame}
                rows={rows}
                emptyIcon={HoldIcon}
                emptyTitle="No parked keys"
                emptyState={
                  consumer
                    ? `No key of ${consumer} is parked.`
                    : 'Nothing waits for an operator. A key appears here when a consumer that parks its keys fails a message for good.'
                }
                rowActions={(row) =>
                  rowActions.map(({ name, variant, icon }) => {
                    const command = commands.find(name)

                    return command ? (
                      <CommandAction
                        key={name}
                        module={module.id}
                        command={command}
                        ids={[row.id]}
                        noun="message"
                        variant={variant}
                        icon={icon}
                        appearance="icon"
                        reach={commandReach[name]}
                        commands={commands.all}
                        disabledReason={allowed.refused(command.id).get(row.id)}
                        // The row leaves the list once its key is released or its replay starts.
                        onDone={() => void parked.refetch()}
                      />
                    ) : null
                  })
                }
                columns={[
                  {
                    id: 'name',
                    header: 'Failed message',
                    cell: (row) => (
                      <CellText title={`${row.name} ${row.messageId}`}>
                        <Link to={`/messaging/received?open=${encodeURIComponent(row.id)}${nodeSuffix}`}>
                          <Mono>{row.name}</Mono>
                        </Link>
                      </CellText>
                    ),
                    isRowHeader: true,
                    kind: 'id',
                    width: '2fr',
                  },
                  {
                    id: 'consumer',
                    header: 'Consumer',
                    cell: (row) => (
                      <CellText title={row.consumer}>
                        <Mono>{row.consumer}</Mono>
                      </CellText>
                    ),
                    kind: 'id',
                    width: '2fr',
                  },
                  {
                    id: 'status',
                    header: 'Status',
                    cell: (row) => (
                      <CellText>
                        {row.status === 'Failed' ? (
                          <StatusMark tone="fail" label="Failed" />
                        ) : (
                          <StatusMark tone="off" label="Replay lost its consumer" />
                        )}
                      </CellText>
                    ),
                    kind: 'status',
                    priority: 2,
                    width: 190,
                  },
                  {
                    id: 'parked',
                    header: 'Waiting',
                    cell: (row) => format.number(row.parkedMessages),
                    kind: 'number',
                    width: 90,
                  },
                  {
                    id: 'failed',
                    header: 'Failed',
                    cell: (row) => <CellText>{row.failedAt ? <Timestamp value={row.failedAt} /> : '–'}</CellText>,
                    kind: 'time',
                    width: 110,
                  },
                ]}
              />
              {pages > 1 ? (
                <Banner as="nav" aria-label="Pages">
                  <Button
                    variant="ghost"
                    disabledReason={page > 1 ? null : 'This is the first page'}
                    onPress={() => goTo(page - 1)}
                  >
                    Previous
                  </Button>
                  <span>{`Page ${format.number(page)} of ${format.number(pages)}`}</span>
                  <Button
                    variant="ghost"
                    disabledReason={page < pages ? null : 'This is the last page'}
                    onPress={() => goTo(page + 1)}
                  >
                    Next
                  </Button>
                </Banner>
              ) : null}
            </>
          ) : (
            <Banner role="status">
              {`The ${data.store} store cannot list its parked keys${data.reason ? `: ${data.reason}` : '.'}`}
            </Banner>
          )
        }
      </QueryState>
    </PageFrame>
  )
}
