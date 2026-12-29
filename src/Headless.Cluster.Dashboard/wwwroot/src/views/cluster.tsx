import {
  Banner,
  DetailPanel,
  EmptyState,
  FieldGrid,
  GridField,
  HistoryList,
  KeyValueTable,
  LoadError,
  Mono,
  PageFrame,
  PageHeader,
  QueryState,
  Section,
  StatCard,
  StatStrip,
  StatusMark,
  Tag,
  Text,
  Timestamp,
  usePageFrame,
  type HistoryItem,
  type PageFrameState,
} from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { NodeIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQueryClient } from '@headless/dashboard-sdk/query'
import { Link, useSearchParams } from '@headless/dashboard-sdk/router'
import { DataTable } from '@headless/dashboard-sdk/table'
import {
  nodeMark,
  nodeStates,
  parseFilter,
  queryKeys,
  useDuties,
  useMetadataAgreement,
  useNodeDetail,
  useNodes,
  useSummary,
  type ClusterDuty,
  type ClusterNode,
  type DutyNode,
  type MembershipEvent,
  type NodeAgreement,
  type ValueGroup,
} from '../api.ts'
import { CellText, FilterNote, StaleNotice, useClusterCounts, useKeptOpenRow, useLiveRefetch } from '../parts.tsx'

// A heartbeat ages on screen between change events, which leave it out; a shorter interval adds reads, not facts.
const MIN_REFRESH_MS = 5_000

export default function ClusterView() {
  const client = useQueryClient()
  const format = useFormat()
  const summary = useSummary()
  const [params] = useSearchParams()
  const state = parseFilter(nodeStates, params.get('state'))
  const coordination = summary.data?.coordination
  const hasCoordination = coordination != null
  const interval = coordination ? Math.max(MIN_REFRESH_MS, coordination.heartbeatIntervalMilliseconds) : false
  const nodes = useNodes(state, hasCoordination, interval)
  const duties = useDuties(hasCoordination, interval)
  const agreement = useMetadataAgreement(hasCoordination)
  const openId = params.get('open')
  // The panel's own read, shared through the cache: its 404 says the open node is gone, not merely filtered out.
  const openDetail = useNodeDetail(hasCoordination ? (openId ?? undefined) : undefined)
  const kept = useKeptOpenRow(nodes.data ?? [], openId, {
    isFiltered: state !== undefined,
    isGone: isNotFound(openDetail.error),
  })
  const nodesFrame = usePageFrame({ viewId: 'cluster.nodes', rows: kept.rows })
  // Both lists share the page's one panel, which shows a node: a duty's row opens the node the duty points to. Without
  // the frame, the second list would also take `J` and `K` from the nodes.
  const frame: PageFrameState = {
    ...nodesFrame,
    open: (id, replace) => {
      const duty = duties.data?.find((item) => item.id === id)
      nodesFrame.open(duty ? (duty.holder ?? duty.lastProgressNode) : id, replace)
    },
  }
  // Only the unfiltered list holds every incarnation, so only it can tell this node is missing.
  const localMissing =
    coordination?.localNode != null &&
    state === undefined &&
    nodes.data !== undefined &&
    !nodes.data.some((node) => node.isLocal)

  useLiveRefetch(['node'], [queryKeys.nodes, queryKeys.summary])

  if (summary.data && !hasCoordination) {
    return (
      <PageFrame frame={frame} header={<PageHeader title="Nodes" />}>
        <EmptyState
          icon={NodeIcon}
          title="Coordination is not registered"
          placement="page"
          action={<Link to="/cluster/health">Open health checks</Link>}
        >
          This host serves no cluster membership. Call services.AddHeadlessCoordination(...) with a provider to show its
          nodes here.
        </EmptyState>
      </PageFrame>
    )
  }

  return (
    <PageFrame
      frame={frame}
      stats={
        coordination ? (
          <NodeStats
            heartbeat={coordination.heartbeatIntervalMilliseconds}
            suspected={coordination.suspicionThresholdMilliseconds}
            dead={coordination.deadThresholdMilliseconds}
          />
        ) : undefined
      }
      header={
        <PageHeader
          title="Nodes"
          count={nodes.data ? `${format.number(nodes.data.length)} incarnations` : undefined}
          description="Read-only. Coordination reports liveness; times come from the membership store's clock."
        />
      }
      panel={
        frame.openId ? (
          <NodePanel id={frame.openId} listed={nodes.data?.find((row) => row.id === frame.openId)} duties={duties} />
        ) : undefined
      }
    >
      <StaleNotice
        what="these nodes"
        onRefresh={() => {
          void client.invalidateQueries({ queryKey: queryKeys.nodes })
          void client.invalidateQueries({ queryKey: queryKeys.summary })
        }}
        failed={nodes.isError || summary.isError}
      />
      {localMissing ? (
        <Banner tone="warn">This node is not in the membership store, so no row is marked as this node.</Banner>
      ) : null}
      <QueryState query={summary} label="Loading nodes" rows={4} shape="table">
        {() => (
          <QueryState query={nodes} label="Loading nodes" rows={4} shape="table">
            {() => (
              <DataTable
                label="Nodes"
                frame={frame}
                rows={kept.rows}
                emptyIcon={NodeIcon}
                emptyTitle={state ? `No ${state.toLowerCase()} nodes` : 'No nodes'}
                emptyState={
                  state
                    ? 'No incarnation in the membership store has this state now.'
                    : 'A node appears here once a host that runs Coordination registers.'
                }
                columns={[
                  {
                    id: 'node',
                    header: 'node',
                    cell: (row) => (
                      <CellText title={row.id}>
                        <Mono>{row.id}</Mono>
                        {row.isLocal ? <Tag>This node</Tag> : null}
                        {kept.isKept(row) ? <FilterNote /> : null}
                      </CellText>
                    ),
                    isRowHeader: true,
                    kind: 'id',
                    width: '2fr',
                  },
                  {
                    id: 'role',
                    header: 'role',
                    cell: (row) => <CellText title={row.role ?? undefined}>{row.role ?? ''}</CellText>,
                    priority: 2,
                    width: '1fr',
                  },
                  {
                    id: 'state',
                    header: 'state',
                    cell: (row) => (
                      <CellText>
                        <StatusMark {...nodeMark(row.state)} />
                      </CellText>
                    ),
                    kind: 'status',
                    width: 130,
                  },
                  {
                    id: 'lastHeartbeat',
                    header: 'last heartbeat',
                    cell: (row) => (
                      <CellText>
                        <Timestamp value={row.lastHeartbeatAt} />
                      </CellText>
                    ),
                    kind: 'time',
                    width: 140,
                  },
                ]}
              />
            )}
          </QueryState>
        )}
      </QueryState>
      {hasCoordination ? (
        <Section
          label="Duties"
          caption={duties.data ? format.number(duties.data.length) : undefined}
          description="Maintenance one elected node, the holder, runs for the cluster. Progress that stays with another node means the holder is stalled."
        >
          <QueryState query={duties} label="Loading duties" rows={3} shape="table">
            {(rows) => <DutiesTable duties={rows} frame={frame} />}
          </QueryState>
        </Section>
      ) : null}
      {agreement.isError ? (
        <LoadError
          message={`The metadata agreement did not load: ${agreement.error.message}`}
          kept={agreement.data !== undefined}
          onRetry={() => void agreement.refetch()}
        />
      ) : null}
      {agreement.data && agreement.data.some((key) => !key.isUnanimous) ? (
        <Section label="Metadata agreement" description="Values that differ across the alive and suspected nodes.">
          <KeyValueTable
            label="Metadata that differs"
            placement="page"
            rows={agreement.data
              .filter((key) => !key.isUnanimous)
              .map((key) => ({ name: key.key, value: groupsText(key.groups) }))}
          />
        </Section>
      ) : null}
    </PageFrame>
  )
}

/** Whether the latest progress is the holder's; the word stays on a phone, where the two node columns drop out. */
function holderMark(duty: ClusterDuty) {
  if (duty.holder === null) {
    return { tone: 'off', label: 'No alive node' } as const
  }

  return duty.holder === duty.lastProgressNode
    ? ({ tone: 'ok', label: 'On the holder' } as const)
    : ({ tone: 'proc', label: 'Not the holder' } as const)
}

function DutiesTable({ duties, frame }: { duties: readonly ClusterDuty[]; frame: PageFrameState }) {
  return (
    <DataTable
      label="Duties"
      frame={frame}
      rows={duties}
      emptyTitle="No duties"
      emptyState="A duty appears here once a node that runs one, such as a Jobs or Messaging host, sends a heartbeat."
      columns={[
        {
          id: 'duty',
          header: 'duty',
          cell: (row) => (
            <CellText title={row.name}>
              <Mono>{row.name}</Mono>
            </CellText>
          ),
          isRowHeader: true,
          kind: 'id',
          width: '1.5fr',
        },
        {
          id: 'state',
          header: 'state',
          cell: (row) => (
            <CellText>
              <StatusMark {...holderMark(row)} />
            </CellText>
          ),
          kind: 'status',
          width: 140,
        },
        {
          id: 'holder',
          header: 'holder',
          cell: (row) => (row.holder === null ? null : <NodeLink id={row.holder} />),
          kind: 'id',
          priority: 2,
          width: '1.5fr',
        },
        {
          id: 'lastProgressNode',
          header: 'last progress by',
          cell: (row) => <NodeLink id={row.lastProgressNode} />,
          kind: 'id',
          priority: 2,
          width: '1.5fr',
        },
        {
          id: 'lastProgress',
          header: 'last progress',
          cell: (row) => (
            <CellText>
              <Timestamp value={row.lastProgressAt} />
            </CellText>
          ),
          kind: 'time',
          width: 140,
        },
      ]}
    />
  )
}

/** Opens the node in the panel and, as opening a row does, keeps the list's filter. */
function NodeLink({ id }: { id: string }) {
  const [params] = useSearchParams()
  const search = new URLSearchParams(params)
  search.set('open', id)

  return (
    <CellText title={id}>
      <Link to={`/cluster?${search}`}>
        <Mono>{id}</Mono>
      </Link>
    </CellText>
  )
}

/** The served node counts by state, and the thresholds that decide those states. */
function NodeStats({ heartbeat, suspected, dead }: { heartbeat: number; suspected: number; dead: number }) {
  const format = useFormat()
  const counts = useClusterCounts()
  const value = (key: string) => {
    const count = counts.data?.counts[key]

    return count ? format.count(count) : '–'
  }

  return (
    <StatStrip label="Cluster at a glance">
      <StatCard label="Alive" tone="ok" value={value('Alive')} to="?state=Alive" />
      <StatCard label="Suspected" tone="proc" value={value('Suspected')} to="?state=Suspected" />
      <StatCard label="Dead" tone="fail" value={value('Dead')} to="?state=Dead" />
      <StatCard label="Heartbeat every" value={format.duration(heartbeat)} />
      <StatCard label="Suspected after" value={format.duration(suspected)} />
      <StatCard label="Dead after" value={format.duration(dead)} />
    </StatStrip>
  )
}

/** `4.2.1 on 2 nodes · 4.2.0 on 1 node · missing on 1 node`. */
function groupsText(groups: readonly ValueGroup[]) {
  return groups
    .map(
      (group) => `${group.value ?? 'missing'} on ${group.nodes.length} ${group.nodes.length === 1 ? 'node' : 'nodes'}`,
    )
    .join(' · ')
}

/**
 * A key that holds a different value on every node by design, such as a pod name, reads neutrally: three or more live
 * nodes compared, each alone in its group, and none missing the key.
 */
function differsOnEveryNode(key: NodeAgreement) {
  return (
    key.compared >= 3 &&
    key.matches === 1 &&
    key.groups.every((group) => group.nodes.length === 1 && group.value !== null)
  )
}

function eventItems(events: readonly MembershipEvent[]): HistoryItem[] {
  return events.map((event) => ({
    key: String(event.sequence),
    time: <Timestamp value={event.observedAt} />,
    tone: event.state ? nodeMark(event.state).tone : 'off',
    state: event.isFirstObservation ? `${event.state ?? 'Seen'} (starting state)` : eventLabel(event),
    note: event.state && !event.isFirstObservation ? event.state : undefined,
  }))
}

function eventLabel({ kind, state }: MembershipEvent) {
  switch (kind) {
    case 'NodeJoined':
      return 'Joined'
    case 'NodeSuspected':
      return 'Suspected'
    case 'NodeRecovered':
      return 'Recovered'
    case 'NodeLeft':
      // Coordination reports a death as NodeLeft too, while the dead incarnation is still in the snapshot; only a
      // NodeLeft with no state is the incarnation leaving it.
      return state === 'Dead' ? 'Marked dead' : 'Left the snapshot'
    case 'LocalMembershipLost':
      return 'Membership lost'
    default:
      return kind
  }
}

function isNotFound(error: unknown) {
  return error instanceof DashboardApiError && error.status === 404
}

/** `listed` is the open node's row in the polled list, when the list holds it: its heartbeat is the current one. */
function NodePanel({
  id,
  listed,
  duties,
}: {
  id: string
  listed: ClusterNode | undefined
  duties: ReturnType<typeof useDuties>
}) {
  const detail = useNodeDetail(id)
  const summary = useSummary()
  const gone = isNotFound(detail.error)

  if (gone) {
    return (
      <DetailPanel label={`Node ${id}`} name={id}>
        <EmptyState role="alert" title="This node is no longer in the membership store." />
      </DetailPanel>
    )
  }

  const node = detail.data?.node
  const declaresDuty = duties.data?.some((duty) => duty.nodes.some((entry) => entry.id === id)) ?? false

  return (
    <DetailPanel
      label={`Node ${id}`}
      name={id}
      status={node ? nodeMark(node.state) : undefined}
      tabs={[
        {
          id: 'overview',
          label: 'Overview',
          content: (
            <QueryState query={detail} label="Loading the node" rows={4} shape="fields">
              {(data) => <NodeOverview node={data.node} lastHeartbeatAt={listed?.lastHeartbeatAt} />}
            </QueryState>
          ),
        },
        {
          id: 'duties',
          label: 'Duties',
          content:
            // A failed refresh still knows which nodes declare a duty, so only a first read that failed shows the tab.
            declaresDuty || duties.isLoadingError ? (
              <div>
                <QueryState query={duties} label="Loading the node's duties" rows={3} shape="fields">
                  {(all) => <NodeDuties id={id} duties={all} />}
                </QueryState>
              </div>
            ) : null,
        },
        {
          id: 'metadata',
          label: 'Metadata',
          content: detail.data && detail.data.agreement.length > 0 ? <Agreement keys={detail.data.agreement} /> : null,
        },
        {
          id: 'events',
          label: 'Events',
          content:
            detail.data && detail.data.events.length > 0 ? (
              <>
                <Text as="p" tone="hint">
                  {`Seen by ${summary.data?.host ?? 'this node'}, local clock`}
                </Text>
                <HistoryList label="Membership events" items={eventItems(detail.data.events)} />
              </>
            ) : null,
        },
      ]}
    />
  )
}

/**
 * The detail read is refreshed only by a change, which a heartbeat is not, so the list's polled heartbeat wins when
 * the caller has one.
 */
function NodeOverview({ node, lastHeartbeatAt }: { node: ClusterNode; lastHeartbeatAt: string | undefined }) {
  const format = useFormat()

  return (
    <FieldGrid label="Node">
      <GridField label="State">
        <StatusMark {...nodeMark(node.state)} />
      </GridField>
      <GridField label="Role">{node.role ?? 'None'}</GridField>
      <GridField label="Last heartbeat">
        <Timestamp value={lastHeartbeatAt ?? node.lastHeartbeatAt} />
      </GridField>
      <GridField label="Incarnation">{format.number(node.incarnation)}</GridField>
      <GridField label="Owner tag" span={2}>
        <Mono>{node.ownerTag}</Mono>
      </GridField>
    </FieldGrid>
  )
}

/** Only an alive node holds a duty or stands by to take it over, so any other shows its state instead. */
function dutyMark(node: DutyNode) {
  if (node.isHolder) {
    return { tone: 'ok', label: 'Holder' } as const
  }

  return node.state === 'Alive' ? ({ tone: 'off', label: 'Standby' } as const) : nodeMark(node.state)
}

/** The duties the node declares: a standby's progress ages for as long as the holder runs, which is not a fault. */
function NodeDuties({ id, duties }: { id: string; duties: readonly ClusterDuty[] }) {
  return (
    <FieldGrid
      label="Declared duties"
      columns={3}
      footnote="Times are the node's last progress. A standby does not run while the holder does, and one that never ran shows a starting age, not a run."
    >
      {duties.flatMap((duty) =>
        duty.nodes
          .filter((node) => node.id === id)
          .map((node) => (
            <GridField key={duty.name} label={duty.name}>
              <StatusMark {...dutyMark(node)} />
              <Timestamp value={node.lastProgressAt} />
            </GridField>
          )),
      )}
    </FieldGrid>
  )
}

function Agreement({ keys }: { keys: readonly NodeAgreement[] }) {
  return (
    <>
      <KeyValueTable label="Metadata" rows={keys.map((key) => ({ name: key.key, value: key.value }))} />
      {keys.map((key) =>
        key.isUnanimous ? null : differsOnEveryNode(key) ? (
          <Text key={key.key} as="p" tone="hint">
            {`${key.key}: Differs on every node`}
          </Text>
        ) : (
          <Text key={key.key} as="p" tone="hint">
            <Tag tone="proc">differs</Tag>
            {` ${key.key}: Matches on ${key.matches} of ${key.compared} live nodes. Others: ${groupsText(key.groups)}`}
          </Text>
        ),
      )}
    </>
  )
}
