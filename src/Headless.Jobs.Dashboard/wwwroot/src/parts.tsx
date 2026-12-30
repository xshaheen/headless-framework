import { useDashboard, useModule, type DashboardStateRole } from '@headless/dashboard-sdk'
import {
  CommandAction,
  useAllowedActions,
  type CommandDefinition,
  type RowResult,
} from '@headless/dashboard-sdk/commands'
import {
  DetailPanel,
  EmptyState,
  ExceptionBlock,
  FieldGrid,
  Fields,
  GridField,
  HistoryList,
  LoadError,
  Mono,
  OpenTrace,
  PayloadView,
  Skeleton,
  StaleNotice as SdkStaleNotice,
  StatCard,
  StatStrip,
  StatusMark,
  Text,
  Timeline,
  useTraceKey,
  type HistoryItem,
  type TimelineEvent,
  Timestamp,
  TrendChip,
} from '@headless/dashboard-sdk/components'
import {
  DashboardApiError,
  listKey,
  objectKey,
  useDashboardObject,
  type CappedCount,
} from '@headless/dashboard-sdk/data'
import {
  AttentionIcon,
  CalendarIcon,
  CancelIcon,
  ChartIcon,
  DeleteIcon,
  DuplicateIcon,
  EditIcon,
  ForceDeleteIcon,
  ListIcon,
  PlayIcon,
  RetryIcon,
  ScheduledIcon,
  type IconComponent,
} from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQuery, useQueryClient, type QueryClient } from '@headless/dashboard-sdk/query'
import { Link, useSearchParams } from '@headless/dashboard-sdk/router'
import {
  useModuleStale,
  useStreamEvent,
  useStreamPaused,
  useStreamStatus,
  useTopics,
  type StreamChange,
} from '@headless/dashboard-sdk/stream'
import { useEffect, useRef, type ReactNode, useMemo } from 'react'
import { fetchFunctions, fetchNodes } from './cron.ts'
import { RunProgress } from './progress.tsx'
import { workflowStatusMark, workflowsTopic, type WorkflowStatus } from './workflows.ts'
import {
  attemptTones,
  branchSummary,
  cronOccurrencesTopic,
  dropCronOccurrences,
  fetchAttempts,
  fetchRun,
  hasCachedDependentRun,
  isFinished,
  isRemovalChange,
  joinPolicyLabel,
  kindLabel,
  markDone,
  runStatusMark,
  runsTopic,
  statusLabel,
  useJobsCommands,
  useModuleNavigate,
  type Attempt,
  type JoinBranch,
  type Pending,
  type Run,
  type RunStatus,
} from './runs.ts'

export { RunProgress }

/**
 * A list cell's content, with `title` giving the full text on hover. The table ends a cell's only child in an
 * ellipsis when the column is too narrow for it.
 */
export function CellText({ title, children }: { title?: string; children: ReactNode }) {
  return <span title={title}>{children}</span>
}

// A finishing chain or a bulk requeue sends many run changes at once; one read after they settle covers them all.
const SETTLE_MS = 1_000
// A running job reports progress every few seconds, so with several running the changes never settle; the burst's
// first change bounds how long the read may wait.
const SETTLE_MAX_WAIT_MS = 5_000

/** A read `useSettledRefetch` owes: the key to read again, and the timers that will. */
interface PendingRefetch {
  key?: readonly unknown[]
  settle?: ReturnType<typeof setTimeout>
  deadline?: ReturnType<typeof setTimeout>
}

function flushRefetch(client: QueryClient, pending: PendingRefetch) {
  clearTimeout(pending.settle)
  clearTimeout(pending.deadline)

  if (pending.key) {
    void client.invalidateQueries({ queryKey: pending.key })
  }

  pending.key = pending.settle = pending.deadline = undefined
}

/**
 * The call a live change handler makes to read `queryKey` again, for an answer no change can patch, such as a series
 * or a count: it reads once a burst of calls settles for 1 s, and at the latest 5 s after the burst's first call.
 */
export function useSettledRefetch(queryKey: readonly unknown[]) {
  const client = useQueryClient()
  const pending = useRef<PendingRefetch>({})
  const keyText = JSON.stringify(queryKey)

  // A read still owed when the view leaves, or moves to another key, is marked at once: nothing refetches on a
  // remount, so the next visit would otherwise show the answer from before the change.
  useEffect(() => {
    const owed = pending.current

    return () => flushRefetch(client, owed)
  }, [client, keyText])

  return () => {
    const owed = pending.current
    clearTimeout(owed.settle)
    owed.key = queryKey
    owed.settle = setTimeout(() => flushRefetch(client, owed), SETTLE_MS)
    owed.deadline ??= setTimeout(() => flushRefetch(client, owed), SETTLE_MAX_WAIT_MS)
  }
}

/**
 * Keeps a query under a module-owned key fresh from run changes: holds `runsTopic` live, schedules a settled reread
 * for each run change `moves` accepts (every one when omitted), and rereads once when `subscribed` reports `runsTopic`
 * newly live so changes sent before the subscription opened are not missed. Callers pair this with
 * `staleTime: 0, refetchOnMount: 'always'` so returning to the view also reads changes missed while away.
 */
export function useRunsReread(queryKey: readonly unknown[], moves?: (change: StreamChange) => boolean) {
  const reread = useSettledRefetch(queryKey)

  useTopics([runsTopic])
  useStreamEvent('change', (change) => {
    if (change.topic === runsTopic && (!moves || moves(change))) {
      reread()
    }
  })
  useStreamEvent('subscribed', ({ added }) => {
    if (added.includes(runsTopic)) {
      reread()
    }
  })
}

/**
 * Keeps a query that shows a workflow's status fresh: a workflow moves without changing the occurrence that started
 * it, so no run change announces it.
 */
export function useWorkflowsReread(queryKey: readonly unknown[], moves: (change: StreamChange) => boolean) {
  const client = useQueryClient()
  const reread = useSettledRefetch(queryKey)
  const keyText = JSON.stringify(queryKey)

  // Answers cached with nothing watching them when this view opened: no change reached them, a final workflow sends
  // nothing again, and its topic can stay live meanwhile. An answer another part of the page watches is current.
  const unwatched = useMemo(
    () =>
      new Set(
        client
          .getQueryCache()
          .findAll({ queryKey: JSON.parse(keyText) as unknown[] })
          .filter((query) => query.state.data !== undefined && query.getObserversCount() === 0)
          .map((query) => query.queryHash),
      ),
    [client, keyText],
  )

  useTopics([workflowsTopic])
  useEffect(() => {
    void client.invalidateQueries({ predicate: (query) => unwatched.has(query.queryHash) }, { cancelRefetch: false })
  }, [client, unwatched])
  // A read in flight may not show the row yet, and may already hold its old status. Reading over it would join a
  // first fetch and lose the change, or drop a next page, so the reread waits for it to settle.
  const owed = useRef(false)
  useEffect(
    () =>
      client.getQueryCache().subscribe(() => {
        if (owed.current && client.isFetching({ queryKey: JSON.parse(keyText) as unknown[] }) === 0) {
          owed.current = false
          reread()
        }
      }),
    [client, keyText, reread],
  )
  useStreamEvent('change', (change) => {
    if (change.topic !== workflowsTopic) {
      return
    }

    // An answer for a filter or search left behind holds the old status, and nothing else would read it again.
    void client.invalidateQueries({ queryKey, type: 'inactive', refetchType: 'none' })

    if (client.isFetching({ queryKey }) > 0) {
      owed.current = true
    } else if (moves(change)) {
      reread()
    }
  })
  useStreamEvent('subscribed', ({ added }) => {
    if (added.includes(workflowsTopic)) {
      reread()
    }
  })
}

/** The live status of the workflow an occurrence started, opening it. */
export function StartedWorkflow({ id, status }: { id: string; status: WorkflowStatus }) {
  const mark = workflowStatusMark(status)
  const label = `Workflow ${mark.label.toLowerCase()}`

  return (
    <Link to={`/jobs/workflows/${encodeURIComponent(id)}`}>
      <StatusMark tone={mark.tone} label={label} />
    </Link>
  )
}

/**
 * Reads an SDK list or object query again when its view opens (or switches to another `key`), because those hooks
 * inherit `staleTime: Infinity` and have no `refetchOnMount` option. `cancelRefetch: false` joins a cold first fetch
 * already in flight instead of sending a second request.
 */
export function useRefetchOnMount(refetch: (options?: { cancelRefetch?: boolean }) => Promise<unknown>, key?: string) {
  useEffect(() => {
    void refetch({ cancelRefetch: false })
  }, [key, refetch])
}

const runListsKey = listKey(runsTopic)
const runObjectsPrefix = objectKey(runsTopic, '').slice(0, 2)

/**
 * Keeps cached run lists and the open run free of removed rows while the calling view is mounted: a deleted cron
 * job's occurrences drop in place from one {@link cronOccurrencesTopic} change, and a removed time job re-reads run
 * lists and the open run once per burst whenever the cache holds any chain step or workflow member whose cascade the
 * browser cannot trace from the root id alone. When returning to a run list after the SDK's 5 s topic grace period
 * dropped `cronOccurrencesTopic` while `runsTopic` stayed live, `subscribed` re-reads cached run lists and open runs
 * so occurrences deleted while away are dropped; when `runsTopic` is also newly subscribed, the SDK already refetches
 * them.
 */
export function useRunRemovals() {
  const client = useQueryClient()
  const rereadLists = useSettledRefetch(runListsKey)
  const rereadRuns = useSettledRefetch(runObjectsPrefix)

  useTopics([cronOccurrencesTopic])
  // The shell's cache binding also files a cron-occurrences change as a new row of that topic; no list reads that
  // topic, so it never shows.
  useStreamEvent('change', (change) => {
    if (change.topic === cronOccurrencesTopic) {
      dropCronOccurrences(client, change.id)
      return
    }

    if (change.topic === runsTopic && isRemovalChange(change) && hasCachedDependentRun(client)) {
      rereadLists()
      rereadRuns()
    }
  })
  useStreamEvent('subscribed', ({ added }) => {
    if (added.includes(cronOccurrencesTopic) && !added.includes(runsTopic)) {
      rereadLists()
      rereadRuns()
    }
  })
}

const OVERVIEW_STALE_MS = 60_000
const NODES_POLL_MS = 15_000

/**
 * The registered functions, cached for a minute for views that only need the names (the runs filter and the add
 * forms), so visiting Runs does not re-run the 24-hour counts query on every navigation.
 */
export function useFunctions() {
  const { api } = useDashboard()

  return useQuery({
    queryKey: ['jobs', 'functions'],
    queryFn: () => fetchFunctions(api),
    staleTime: OVERVIEW_STALE_MS,
  })
}

/**
 * The registered functions with their live 24-hour counts, for the Functions views and Recurring jobs: reads on every
 * mount and again after run changes settle or `runsTopic` goes live.
 */
export function useLiveFunctions() {
  const { api } = useDashboard()

  useRunsReread(['jobs', 'functions'])

  return useQuery({
    queryKey: ['jobs', 'functions'],
    queryFn: () => fetchFunctions(api),
    staleTime: 0,
    refetchOnMount: 'always',
  })
}

/**
 * The live nodes, read on every mount because heartbeats publish no stream change. Pass `{ poll: true }` on the
 * Servers view to poll every 15 s while live updates are not paused; the Dashboard worker total leaves polling off
 * because every read asks each peer for its scheduler state.
 */
export function useNodes(options?: { poll?: boolean }) {
  const { api } = useDashboard()
  const isPaused = useStreamPaused()

  return useQuery({
    queryKey: ['jobs', 'nodes'],
    queryFn: () => fetchNodes(api),
    staleTime: 0,
    refetchOnMount: 'always',
    refetchInterval: options?.poll && !isPaused ? NODES_POLL_MS : false,
  })
}

/** `Stale` while the stream is down or the server reports the Jobs changes stopped; the data on screen is kept. */
export function StaleNotice({ what, onRefresh, failed }: { what: string; onRefresh: () => void; failed?: boolean }) {
  return <SdkStaleNotice stale={useStale()} what={what} onRefresh={onRefresh} failed={failed} />
}

/** Whether what the view shows may be out of date: the stream is down, or this module's changes stopped. */
export function useStale() {
  const module = useModule()
  const { status } = useStreamStatus()
  const { isStale } = useModuleStale(module.id)

  return status === 'stale' || isStale
}

/**
 * A product's sidebar counts by count key, and the modules whose counts did not answer: the shell sidebar's cached
 * answer for `GET api/counts`, field for field. Whichever of the two fetches first fills the cache the other reads, so
 * a different shape here breaks the sidebar.
 */
interface ProductCounts {
  counts: Readonly<Record<string, CappedCount>>
  stale: readonly { id: string; displayName: string }[]
}

/**
 * The Jobs sidebar's counts. The query key and answer shape are the shell sidebar's own, so the strip and the sidebar
 * read one cached answer and the shell's debounced refetch on run changes updates both; no second request is made.
 */
export function useJobsCounts() {
  const { api } = useDashboard()

  return useQuery({
    queryKey: ['shell', 'counts', 'jobs'],
    queryFn: async (): Promise<ProductCounts> => {
      const answer = await api.request<{
        counts: Record<string, { count: number; capped: boolean }>
        stale: { id: string; displayName: string }[]
      }>({
        method: 'GET',
        path: 'counts',
        query: { product: 'jobs' },
      })

      return {
        counts: Object.fromEntries(
          Object.entries(answer.counts).map(([key, count]) => [key, { value: count.count, capped: count.capped }]),
        ),
        stale: answer.stale,
      }
    },
  })
}

export interface AttentionItem {
  id: string
  title: string
  severity: 'critical' | 'warning'
  count: number
  capped: boolean
  lastSeenAt?: string | null
  target?: { kind: string; id: string } | null
  /** The command that resolves a failure group, and the filter that scopes it to the group's runs. */
  recommended?: { filter: { functions?: string[]; fingerprint?: string } } | null
}

/** One module's part of a shell aggregate; a module that failed or timed out answers `stale` with no items. */
interface ModuleSection<T> {
  id: string
  stale: boolean
  items: T[]
}

/** The Jobs section of an Attention answer, and whether the module did not answer. */
function jobsAttentionOf(sections: ModuleSection<AttentionItem>[] | undefined) {
  const section = sections?.find((candidate) => candidate.id === 'jobs')

  // No Jobs section in a successful answer means the module did not answer at all.
  return { section, stale: sections !== undefined && (!section || section.stale) }
}

/**
 * The Jobs items of the shell's Attention aggregate, and whether the module did not answer, so what needs attention is
 * unknown, never none. The query key and answer shape are the Attention pill's own, so both read one cached answer and
 * the pill's refetch on `attention.changed` updates these too.
 */
export function useJobsAttention() {
  const { api } = useDashboard()
  const answer = useQuery({
    queryKey: ['shell', 'attention'],
    queryFn: async () =>
      (await api.request<{ modules: ModuleSection<AttentionItem>[] }>({ method: 'GET', path: 'needs-you' })).modules,
    // An unknown answer is asked again by the next view that shows it; `attention.changed` keeps a known one current.
    staleTime: (query) => (jobsAttentionOf(query.state.data).stale ? 0 : Infinity),
  })
  const { section, stale } = jobsAttentionOf(answer.data)

  return { answer, items: stale ? [] : (section?.items ?? []), stale }
}

interface Figure {
  id: string
  label: string
  value: number
  unit?: string | null
  comparison?: FigureComparison | null
}

/** What a figure compares against: the value over the period just before its own, served as data, never words. */
interface FigureComparison {
  periodMilliseconds: number
  value?: number | null
  higherIsBetter?: boolean
}

/** The query key of the Jobs Overview figures. */
export const figuresKey = ['jobs', 'figures']

/** The Jobs Overview figures; `null` when the module did not answer, which the next view that shows them asks again. */
function useJobsFigures() {
  const { api } = useDashboard()

  return useQuery({
    queryKey: figuresKey,
    queryFn: async () => {
      const { modules } = await api.request<{ modules: ModuleSection<Figure>[] }>({ method: 'GET', path: 'overview' })
      const section = modules.find((candidate) => candidate.id === 'jobs')

      return !section || section.stale ? null : section.items
    },
    staleTime: (query) => (query.state.data === null ? 0 : OVERVIEW_STALE_MS),
  })
}

/** Short card labels for the served figures: the strip has no room for the server's full sentence. */
const figureMeta: Readonly<Record<string, { label: string; tone?: DashboardStateRole }>> = {
  'jobs.overview.succeeded-share': { label: 'Succeeded, 24 h', tone: 'ok' },
  'jobs.overview.failed': { label: 'Failed, 24 h', tone: 'fail' },
  'jobs.overview.late': { label: 'Started late, 24 h' },
}

const stripStates: readonly { status: RunStatus; tone: 'sched' | 'enq' | 'proc' }[] = [
  { status: 'Idle', tone: 'sched' },
  { status: 'Queued', tone: 'enq' },
  { status: 'InProgress', tone: 'proc' },
]

/** A count or figure still loading or failed reads as an en dash, never 0, and its card stays. */
export function JobsStats() {
  const format = useFormat()
  const counts = useJobsCounts()
  const figures = useJobsFigures()
  // What each card is about; its state stays the dot and the label.
  const icons: Readonly<Record<string, IconComponent>> = {
    Idle: CalendarIcon,
    Queued: ListIcon,
    InProgress: PlayIcon,
    'jobs.overview.succeeded-share': ChartIcon,
    'jobs.overview.failed': AttentionIcon,
    'jobs.overview.late': ScheduledIcon,
  }

  // The number and the server's unit share one isolate: in a right-to-left page a unit isolated alone still lands on
  // the number's other side (`% 57.1`).
  function figureValue(figure: Figure) {
    const value = format.number(figure.value, { maximumFractionDigits: 1 })

    return figure.unit ? <bdi>{`${value} ${figure.unit}`}</bdi> : value
  }

  function trend(figure: Figure) {
    const previous = figure.comparison?.value

    if (figure.comparison == null || previous == null) {
      return undefined
    }

    const goodDirection = figure.comparison.higherIsBetter ? 'up' : 'down'
    const delta = figure.value - previous
    const signed = (amount: number) => format.number(amount, { signDisplay: 'exceptZero', maximumFractionDigits: 1 })

    // A share moves in percentage points: a ratio of two percentages reads as a much bigger swing than it is.
    if (figure.unit === '%') {
      return (
        <TrendChip value={delta} goodDirection={goodDirection}>
          {signed(delta)} pt
        </TrendChip>
      )
    }

    // A count from zero has no ratio, so it shows the change in runs instead of an infinite percentage.
    if (previous === 0 && delta !== 0) {
      return (
        <TrendChip value={delta} goodDirection={goodDirection}>
          {signed(delta)}
        </TrendChip>
      )
    }

    return <TrendChip value={previous === 0 ? 0 : delta / previous} goodDirection={goodDirection} />
  }

  function caption(figure: Figure) {
    const compared = figure.comparison

    if (!compared) {
      return undefined
    }

    const period = format.duration(compared.periodMilliseconds)

    return compared.value == null ? `Nothing to compare in the previous ${period}` : `vs previous ${period}`
  }

  return (
    <StatStrip label="Jobs at a glance">
      {stripStates.map(({ status, tone }) => {
        const count = counts.data?.counts[status]

        return (
          <StatCard
            key={status}
            label={statusLabel(status)}
            tone={tone}
            value={count ? format.count(count) : '–'}
            to={`/jobs/runs?status=${status}`}
            icon={icons[status]}
          />
        )
      })}
      {figures.data
        ? figures.data.map((figure) => (
            <StatCard
              key={figure.id}
              label={figureMeta[figure.id]?.label ?? figure.label}
              tone={figureMeta[figure.id]?.tone}
              value={figureValue(figure)}
              trend={trend(figure)}
              caption={caption(figure)}
              icon={icons[figure.id]}
            />
          ))
        : Object.entries(figureMeta).map(([id, { label, tone }]) => (
            <StatCard key={id} label={label} tone={tone} value="–" icon={icons[id]} />
          ))}
    </StatStrip>
  )
}

/** The message's first line, and the rest of it with the stored stack under it. */
function exceptionParts(message: string, stack?: string) {
  const [first = '', ...rest] = message.split('\n')

  return { message: first, stack: [...rest, ...(stack ? [stack] : [])].join('\n') }
}

function TraceLink({ traceId }: { traceId: string }) {
  const { traceLinkTemplate } = useDashboard()

  return traceLinkTemplate ? (
    <a href={traceLinkTemplate.replaceAll('{traceId}', encodeURIComponent(traceId))} target="_blank" rel="noreferrer">
      Open in tracing tool
    </a>
  ) : null
}

function Optional({ label, value, span }: { label: string; value: ReactNode; span?: 2 }) {
  return value === undefined || value === null || value === '' ? null : (
    <GridField label={label} span={span}>
      {value}
    </GridField>
  )
}

export function RunFields({ run }: { run: Run }) {
  const format = useFormat()
  // The store stamps `executedAt` when a run ends, so a running run has none yet; it reads as running, not as unrun.
  const running = run.status === 'InProgress' ? 'Running' : undefined
  const correlationId = run.correlationId

  return (
    <>
      <FieldGrid label="Outcome">
        <GridField label="Status" span={2}>
          {run.cancelRequested && !isFinished(run.status)
            ? `${statusLabel(run.status)}, cancel requested`
            : statusLabel(run.status)}
        </GridField>
        <GridField label={run.status === 'Failed' ? 'Failed at' : 'Executed'} span={2}>
          <Timestamp value={run.executedAt} missing={running} />
        </GridField>
        <GridField label="Duration">
          {run.executedAt ? format.duration(run.elapsedMilliseconds) : (running ?? 'Not run yet')}
        </GridField>
        <GridField label="Attempt">{attemptText(run, format.number)}</GridField>
        <GridField label="Node" span={2}>
          {run.node ? <Mono>{run.node}</Mono> : 'Not recorded'}
        </GridField>
        {/* A handler that does not observe its cancellation token finishes on its own terms; the run keeps the status
            it really ended with, and this says the cancel asked for was not honoured. */}
        {run.cancelRequested && isFinished(run.status) && run.status !== 'Cancelled' ? (
          <GridField label="Cancel request" span={2}>
            Not honoured: the handler kept running
          </GridField>
        ) : null}
        {run.status === 'DueDone' ? <GridField label="Note">Started late</GridField> : null}
        {run.progressPercent !== undefined ? (
          <GridField label="Progress" span={2}>
            <RunProgress run={run} />
          </GridField>
        ) : null}
        <Optional
          label="Decision path"
          span={2}
          value={run.decisionPath ? <Mono preserveWhitespace>{run.decisionPath}</Mono> : undefined}
        />
        <Optional
          label="Selected path"
          span={2}
          value={run.selectedDecisionPath ? <Mono preserveWhitespace>{run.selectedDecisionPath}</Mono> : undefined}
        />
        <Optional label="Skipped because" span={2} value={run.skippedReason} />
        <Optional label="Failure" span={2} value={run.exceptionMessage ? firstLine(run.exceptionMessage) : undefined} />
      </FieldGrid>
      {run.signalName ? (
        <FieldGrid label="Wait">
          <GridField label="Signal" span={2}>
            <Mono preserveWhitespace>{run.signalName}</Mono>
          </GridField>
          <Optional
            label="Occurrence"
            span={2}
            value={run.signalOccurrence ? <Mono preserveWhitespace>{run.signalOccurrence}</Mono> : undefined}
          />
          <Optional label="Wait outcome" span={2} value={run.waitOutcome} />
          <GridField label="Armed" span={2}>
            <Timestamp value={run.waitArmedAt} missing={isFinished(run.status) ? 'Never armed' : 'Not armed yet'} />
          </GridField>
          <GridField label="Wait due" span={2}>
            <Timestamp value={run.waitDueAt} missing={isFinished(run.status) ? 'Not set' : 'After parent settles'} />
          </GridField>
        </FieldGrid>
      ) : null}
      <FieldGrid label="Schedule">
        <GridField label="Kind">{kindLabel(run.kind)}</GridField>
        <GridField label="Due" span={2}>
          {/* A chain step has no due time of its own: it runs once its parent ends. */}
          <Timestamp value={run.scheduledAt} missing={run.parentId ? 'After its chain parent' : undefined} />
        </GridField>
        {run.requestedScheduledAt && run.requestedScheduledAt !== run.scheduledAt ? (
          <GridField label="Requested due" span={2}>
            <Timestamp value={run.requestedScheduledAt} />
          </GridField>
        ) : null}
        <Optional
          label="Schedule policy"
          span={2}
          value={
            run.schedulePolicyName ? (
              <Link to={`/jobs/schedule-policies/${encodeURIComponent(run.schedulePolicyName)}`}>
                <Mono>{run.schedulePolicyName}</Mono>
              </Link>
            ) : undefined
          }
        />
        <GridField label="Created">
          <Timestamp value={run.createdAt} />
        </GridField>
        <Optional
          label="Retry delays"
          span={2}
          value={
            run.retryDelaySeconds && run.retryDelaySeconds.length > 0
              ? run.retryDelaySeconds.map((seconds) => `${format.number(seconds)} s`).join(', ')
              : undefined
          }
        />
        <Optional
          label="Cron job"
          span={2}
          value={
            run.cronJobId ? (
              <Link to={`/jobs/cron-jobs/${encodeURIComponent(run.cronJobId)}`}>
                <Mono>{run.cronJobId}</Mono>
              </Link>
            ) : undefined
          }
        />
        <Optional
          label="Started workflow"
          span={2}
          value={
            run.workflowInstanceId && run.workflowStatus ? (
              <StartedWorkflow id={run.workflowInstanceId} status={run.workflowStatus} />
            ) : undefined
          }
        />
      </FieldGrid>
      <FieldGrid label="Identity">
        <GridField label="Function" span={2}>
          <Link to={`/jobs/functions/${encodeURIComponent(run.function)}`}>
            <Mono>{run.function}</Mono>
          </Link>
        </GridField>
        <Optional
          label="Contract version"
          value={run.contractVersion ? <Mono>{run.contractVersion}</Mono> : undefined}
        />
        <Optional label="Tenant" value={run.tenantId ? <Mono>{run.tenantId}</Mono> : undefined} />
        <Optional label="Culture" value={run.culture ? <Mono>{run.culture}</Mono> : undefined} />
        <Optional label="UI culture" value={run.uiCulture ? <Mono>{run.uiCulture}</Mono> : undefined} />
        {/* Shown with no id too, so the operator sees why there is no trace to open. */}
        <GridField label="Correlation" span={2}>
          {correlationId ? <Mono>{correlationId}</Mono> : 'Not recorded'}
          <OpenTrace correlationId={correlationId} />
          {run.traceId ? <TraceLink traceId={run.traceId} /> : null}
        </GridField>
        <Optional label="Trace id" span={2} value={run.traceId ? <Mono>{run.traceId}</Mono> : undefined} />
        <Optional label="Causation" span={2} value={run.causationId ? <Mono>{run.causationId}</Mono> : undefined} />
        <Optional label="Business key" span={2} value={run.businessKey ? <Mono>{run.businessKey}</Mono> : undefined} />
        <Optional label="Description" span={2} value={run.description} />
      </FieldGrid>
    </>
  )
}

/** A run that has not started: idle, or queued for a worker. Only such a run can be edited. */
function isRunWaiting(run: Pick<Run, 'status'>) {
  return run.status === 'Idle' || run.status === 'Queued'
}

type Attempted = Pick<Run, 'status' | 'retryCount' | 'retries' | 'node'>

/**
 * The attempt a run is on or last made, out of the first attempt and its retries: the store counts the retries a run
 * consumed, so the attempt is one past that. A run made no attempt while no node has picked it up, and none at all
 * when it was skipped or cancelled before a node picked it up. The panel's field and the list's cell both read this, so the
 * two cannot disagree.
 */
function attemptsOf(run: Attempted) {
  const isWaiting = isRunWaiting(run)
  // A skipped run's handler never ran, and a cancelled run no node holds was cancelled before one picked it up: the
  // store stamps the cancel time as its scheduled time, so only the missing node tells it from a run that started.
  const neverRan = run.status === 'Skipped' || (run.status === 'Cancelled' && !run.node)
  const made = run.retryCount === 0 && (isWaiting || neverRan) ? undefined : run.retryCount + 1

  return { made, allowed: run.retries + 1, isWaiting }
}

/** `Attempt 2 of 4`, `Not run yet, up to 4` for a run still waiting, or `Did not run` for one that never will. */
function attemptText(run: Attempted, number: (value: number) => string) {
  const { made, allowed, isWaiting } = attemptsOf(run)

  if (made === undefined) {
    return isWaiting ? `Not run yet, up to ${number(allowed)}` : 'Did not run'
  }

  return `Attempt ${number(made)} of ${number(allowed)}`
}

/** `2 of 4` for a list cell, and nothing for a run that has made no attempt, which the cell shows as its dash. */
export function attemptsCell(run: Attempted, number: (value: number) => string) {
  const { made, allowed } = attemptsOf(run)

  return made === undefined ? undefined : `${number(made)} of ${number(allowed)}`
}

/** A run's attempts, read again whenever the run's version moves, since a live change carries no attempts. */
export function useAttempts(run: Pick<Run, 'id' | 'version'>) {
  const { api } = useDashboard()

  return useQuery({ queryKey: ['jobs', 'attempts', run.id, run.version], queryFn: () => fetchAttempts(api, run.id) })
}

export function firstLine(text: string | undefined) {
  return text?.split('\n')[0]
}

export function attemptEvents(run: Pick<Run, 'createdAt'>, attempts: readonly Attempt[]): TimelineEvent[] {
  return [
    { id: 'created', label: 'Created', at: run.createdAt },
    ...attempts.map((attempt) => ({
      id: String(attempt.number),
      label: `Attempt ${attempt.number}: ${attempt.outcome ?? 'Running'}`,
      at: attempt.endedAt ?? attempt.startedAt ?? run.createdAt,
      actor: attempt.node,
      // The fingerprint is the failure's cause, the key Attention groups by, so each failed attempt names it.
      text:
        [firstLine(attempt.exceptionMessage), attempt.failureFingerprint && `fingerprint ${attempt.failureFingerprint}`]
          .filter(Boolean)
          .join(' · ') || undefined,
      tone: attempt.outcome ? attemptTones[attempt.outcome] : 'proc',
    })),
  ]
}

export function AttemptTimeline({ run }: { run: Pick<Run, 'id' | 'version' | 'createdAt'> }) {
  const attempts = useAttempts(run)

  return (
    <Fields label="Timeline">
      <Text as="h3" tone="label">
        Timeline
      </Text>
      {attempts.data ? (
        <Timeline label="Run timeline" events={attemptEvents(run, attempts.data)} />
      ) : attempts.isError ? (
        <LoadError message={attempts.error.message} onRetry={() => void attempts.refetch()} />
      ) : (
        <Skeleton label="Loading the attempts" shape="lines" rows={3} />
      )}
    </Fields>
  )
}

function attemptNote(attempt: Attempt) {
  return [
    `try ${attempt.number}`,
    attempt.node,
    firstLine(attempt.exceptionMessage),
    attempt.failureFingerprint && `fingerprint ${attempt.failureFingerprint}`,
  ]
    .filter(Boolean)
    .join(' · ')
}

/** The store keeps attempts, not each move between queued and idle, so only those show. */
export function RunHistory({ run }: { run: Pick<Run, 'id' | 'version' | 'createdAt'> }) {
  const attempts = useAttempts(run)

  if (!attempts.data) {
    return (
      <section aria-label="History">
        {attempts.isError ? (
          <LoadError message={attempts.error.message} onRetry={() => void attempts.refetch()} />
        ) : (
          <Skeleton label="Loading the history" shape="lines" rows={4} />
        )}
      </section>
    )
  }

  const items: HistoryItem[] = [...attempts.data].reverse().map((attempt) => ({
    key: String(attempt.number),
    time: <Timestamp value={attempt.endedAt ?? attempt.startedAt} />,
    tone: attempt.outcome ? attemptTones[attempt.outcome] : 'proc',
    state: attempt.outcome ?? 'Running',
    note: attemptNote(attempt),
  }))

  return (
    <HistoryList
      label="History"
      items={[...items, { key: 'created', time: <Timestamp value={run.createdAt} />, tone: 'sched', state: 'Created' }]}
    />
  )
}

type RunActionName = 'requeue' | 'edit' | 'duplicate' | 'cancel' | 'delete' | 'force-delete'

/** Opens a run: on its own page from a run page, else docked in the list, the way the list opens a row. */
function useOpenRun(page: boolean | undefined) {
  const open = useModuleNavigate()
  const [, setParams] = useSearchParams()

  return (id: string) =>
    page
      ? open(`runs/${encodeURIComponent(id)}`)
      : setParams(
          (current) => {
            const next = new URLSearchParams(current)
            next.set('open', id)

            return next
          },
          { replace: true },
        )
}

/**
 * The actions the server allows now on one run: `Requeue` (the recovery action `R` runs), `Edit`, `Duplicate`,
 * `Cancel`, `Delete`, and `Force delete`. A refused action renders disabled with the server's reason, and a finished
 * one marks the run pending until its change arrives. A duplicate opens the run the server made.
 */
export function RunActions({ run, pending, page }: { run: Run; pending: Pending; page?: boolean }) {
  const module = useModule()
  const client = useQueryClient()
  const commands = useJobsCommands()
  const refusal = useAllowedActions('run', [run])
  const openRun = useOpenRun(page)
  // Captured at render, so the version is the one the operator saw when they ran the command.
  const versions = new Map([[run.id, run.version]])

  function done(name: RunActionName) {
    if (name === 'duplicate') {
      return (rows: readonly RowResult[]) => {
        const created = rows.find((row) => row.outcome === 'done')?.created

        if (created) {
          openRun(created.id)
        }
      }
    }

    if (name === 'edit') {
      // An edit keeps the run's status, so it has no pending word; invalidate the cached payload so an open Arguments
      // tab reads the new arguments right away.
      return (rows: readonly RowResult[]) => {
        if (rows.some((row) => row.outcome === 'done')) {
          void client.invalidateQueries({ queryKey: runPayloadKey(module.id, run.id) })
        }
      }
    }

    return markDone(pending, versions, name)
  }

  const action = (
    name: RunActionName,
    command: CommandDefinition | undefined,
    icon: IconComponent,
    variant?: 'primary' | 'danger',
  ) =>
    command ? (
      <CommandAction
        key={name}
        module={module.id}
        command={command}
        ids={[run.id]}
        noun="run"
        variant={variant}
        icon={icon}
        // The recovery action keeps its label as the row's one primary button; the rest are icons with tooltips.
        appearance={name === 'requeue' ? 'button' : 'icon'}
        recovery={name === 'requeue'}
        commands={commands.all}
        disabledReason={refusal(command.id)}
        // Force delete removes the stored run only; a worker already running it carries on.
        reach={name === 'force-delete' ? 'Running code is not stopped.' : undefined}
        onDone={done(name)}
      />
    ) : null

  return (
    <>
      {action('requeue', commands.requeue, RetryIcon, 'primary')}
      {action('edit', commands.edit, EditIcon)}
      {action('duplicate', commands.duplicate, DuplicateIcon)}
      {action('cancel', commands.cancel, CancelIcon)}
      {action('delete', commands.delete, DeleteIcon, 'danger')}
      {action('force-delete', commands.forceDelete, ForceDeleteIcon, 'danger')}
    </>
  )
}

interface PayloadAnswer {
  content: string
  contentType: string
  headers?: Readonly<Record<string, string>>
}

function runPayloadKey(moduleId: string, runId: string) {
  return ['payload', moduleId, 'run', runId] as const
}

/**
 * The run's arguments, already redacted by the server's formatter, read each time the panel opens so edits show on the
 * next visit and the Arguments tab appears only for a run that stored some. `null` is a run that stored none, which
 * the server answers with 404. A user without the payload permission sends no read, because the server would refuse
 * it.
 */
function useRunPayload(runId: string, enabled = true) {
  const { api } = useDashboard()
  const module = useModule()

  return useQuery({
    queryKey: runPayloadKey(module.id, runId),
    queryFn: async () => {
      try {
        return await api.request<PayloadAnswer>({
          method: 'GET',
          path: 'payload',
          query: { module: module.id, kind: 'run', id: runId },
        })
      } catch (error) {
        if (error instanceof DashboardApiError && error.status === 404) {
          return null
        }

        throw error
      }
    },
    enabled: enabled && module.canReadPayload,
    retry: false,
    staleTime: 0,
    refetchOnMount: 'always',
  })
}

/**
 * The Arguments tab's content. It takes the panel's own read: a second observer of a failed read starts it again when
 * it mounts, so opening the tab would hide the error it opened on. A retry keeps an error over an earlier answer that
 * found none, unlike one over no answer, so both show the skeleton.
 */
function RunPayload({ payload }: { payload: ReturnType<typeof useRunPayload> }) {
  return (
    <section aria-label="Arguments">
      {payload.isPending || (payload.isError && payload.isFetching) ? (
        <Skeleton label="Loading the arguments" shape="lines" rows={4} />
      ) : payload.isError ? (
        <LoadError message={payload.error.message} onRetry={() => void payload.refetch()} />
      ) : payload.data ? (
        <PayloadView content={payload.data.content} contentType={payload.data.contentType} />
      ) : null}
    </section>
  )
}

/**
 * What the Arguments tab shows a user who may not read payloads. Nothing was read, so the panel does not know whether
 * the run stored any arguments, and the text does not claim it did.
 */
function ArgumentsWithheld() {
  return (
    <EmptyState title="Needs payload permission">
      Your account may view this run but not read its arguments. Ask for the dashboard's payload policy to read them.
    </EmptyState>
  )
}

function RunChain({
  run,
  steps,
  branches,
}: {
  run: Pick<
    Run,
    | 'parentId'
    | 'workflowId'
    | 'compensationForStepId'
    | 'compensationOrdinal'
    | 'compensationRound'
    | 'joinId'
    | 'joinPolicy'
    | 'decisionPath'
    | 'selectedDecisionPath'
  >
  steps: readonly string[]
  branches: readonly JoinBranch[] | undefined
}) {
  const step = (id: string) => (
    <Link key={id} to={`/jobs/runs/${encodeURIComponent(id)}`}>
      <Mono>{id}</Mono>
    </Link>
  )

  return (
    <FieldGrid columns={2}>
      <Optional
        label="Workflow"
        span={2}
        value={
          run.workflowId ? (
            <Link to={`/jobs/workflows/${encodeURIComponent(run.workflowId)}`}>
              <Mono>{run.workflowId}</Mono>
            </Link>
          ) : undefined
        }
      />
      <Optional
        label="Compensates step"
        span={2}
        value={
          run.compensationForStepId ? (
            <>
              {step(run.compensationForStepId)}
              {run.compensationOrdinal !== undefined ? ` · ordinal ${run.compensationOrdinal}` : ''}
              {run.compensationRound !== undefined ? ` · round ${run.compensationRound}` : ''}
            </>
          ) : undefined
        }
      />
      <GridField label="Runs after">
        {run.parentId ? step(run.parentId) : 'Nothing: this run starts its chain'}
      </GridField>
      <GridField label="Steps after this run">{steps.length > 0 ? steps.map(step) : 'None'}</GridField>
      <Optional
        label="Decision path"
        span={2}
        value={run.decisionPath ? <Mono preserveWhitespace>{run.decisionPath}</Mono> : undefined}
      />
      <Optional
        label="Selected path"
        span={2}
        value={run.selectedDecisionPath ? <Mono preserveWhitespace>{run.selectedDecisionPath}</Mono> : undefined}
      />
      <Optional label="Joins into" span={2} value={run.joinId ? step(run.joinId) : undefined} />
      <Optional label="Join policy" span={2} value={run.joinPolicy ? joinPolicyLabel(run.joinPolicy) : undefined} />
      <Optional
        label="Branches"
        span={2}
        value={
          run.joinPolicy && branches ? (
            <>
              {branchSummary(branches)}
              {branches.map((branch) => (
                // Every branch of a group often runs the same function, so the status says which one is still open.
                <Link key={branch.id} to={`/jobs/runs/${encodeURIComponent(branch.id)}`}>
                  {branch.function}, {statusLabel(branch.status)} <Mono>{branch.id}</Mono>
                </Link>
              ))}
            </>
          ) : undefined
        }
      />
    </FieldGrid>
  )
}

/** The exception on its own tab: the whole stack open, with the failure's context under it. */
function RunExceptionTab({ run }: { run: Run }) {
  const format = useFormat()

  return (
    <div>
      <ExceptionBlock
        type={run.exceptionType}
        {...exceptionParts(run.exceptionMessage ?? '', run.exceptionStack)}
        expanded
      />
      <FieldGrid label="Failure">
        <GridField label="Failed at" span={2}>
          <Timestamp value={run.executedAt} />
        </GridField>
        <GridField label="Attempt">{attemptText(run, format.number)}</GridField>
        <GridField label="Node">{run.node ? <Mono>{run.node}</Mono> : 'Not recorded'}</GridField>
        <Optional
          label="Fingerprint"
          span={2}
          value={run.failureFingerprint ? <Mono>{run.failureFingerprint}</Mono> : undefined}
        />
      </FieldGrid>
    </div>
  )
}

export function RunPanel({ run, pending, page }: { run: Run; pending: Pending; page?: boolean }) {
  const { api } = useDashboard()
  const { canReadPayload } = useModule()
  useTraceKey(run.correlationId)
  // The row carries no chain children and no arguments: both are read once the panel opens, and their tabs show
  // only when the run has them. A step always has its parent, so its Chain tab needs no wait.
  const detail = useDashboardObject({ topic: runsTopic, id: run.id, fetch: () => fetchRun(api, run.id) })
  useWorkflowsReread(objectKey(runsTopic, run.id), (change) => change.id === run.workflowInstanceId)
  // Wait payloads are hidden in the dashboard; skip the payload query for wait runs so no Arguments tab appears.
  const isWait = Boolean(run.signalName)
  const payload = useRunPayload(run.id, !isWait)
  const { refetch: refetchPayload } = payload
  const seenRun = useRef(run)

  // Another operator's edit shows only as a newer version of a run that waits, and one change can carry both that edit
  // and the run's start. A run that has started cannot be edited, so its progress changes read nothing.
  useEffect(() => {
    const previous = seenRun.current
    seenRun.current = run

    if (
      !isWait &&
      canReadPayload &&
      previous.id === run.id &&
      previous.version !== run.version &&
      (isRunWaiting(previous) || isRunWaiting(run))
    ) {
      void refetchPayload()
    }
  }, [run, isWait, canReadPayload, refetchPayload])
  // The page read the permission when it loaded, so the server can refuse a user who has lost it since.
  const withheld =
    !isWait && (!canReadPayload || (payload.error instanceof DashboardApiError && payload.error.status === 403))
  // A first read shows no tab until it answers, because most runs store no arguments. A failed one cannot tell, also
  // when an earlier read found none, so its tab shows the error, and stays while Retry reads again.
  const hasArguments = payload.isPending ? payload.errorUpdateCount > 0 : payload.isError || payload.data !== null
  const chain =
    run.parentId !== undefined ||
    run.workflowId !== undefined ||
    run.compensationForStepId !== undefined ||
    (detail.data?.children.length ?? 0) > 0

  return (
    <DetailPanel
      label={`Run ${run.id}`}
      name={run.function}
      id={run.id}
      status={runStatusMark(run, pending.labelOf(run))}
      detachTo={page ? undefined : `/jobs/runs/${encodeURIComponent(run.id)}`}
      // Keyed by run, so a command still busy or failed for one run does not show on the next one J/K opens.
      actions={<RunActions key={run.id} run={run} pending={pending} page={page} />}
      // A failed run opens on its exception: that is what the operator came to read.
      defaultTab={run.status === 'Failed' && run.exceptionMessage ? 'exception' : 'overview'}
      tabs={[
        {
          id: 'overview',
          label: 'Overview',
          content: (
            <>
              <div>
                <RunFields run={run} />
              </div>
              <RunHistory run={run} />
            </>
          ),
        },
        { id: 'exception', label: 'Exception', content: run.exceptionMessage ? <RunExceptionTab run={run} /> : null },
        {
          id: 'arguments',
          label: 'Arguments',
          content: isWait ? null : withheld ? (
            <ArgumentsWithheld />
          ) : hasArguments ? (
            <RunPayload payload={payload} />
          ) : null,
        },
        {
          id: 'chain',
          label: 'Chain',
          content: chain ? (
            <RunChain run={run} steps={detail.data?.children ?? []} branches={detail.data?.branches} />
          ) : null,
        },
      ]}
    />
  )
}
