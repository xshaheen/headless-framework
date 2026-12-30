import type { DashboardStateRole } from '@headless/dashboard-sdk'
import type { DashboardApi } from '@headless/dashboard-sdk/data'
import { isTimeZone } from '@headless/dashboard-sdk/locale'
import type { RunStatus } from './runs.ts'
import type { WorkflowStatus } from './workflows.ts'

/** A cron job's latest occurrence that started or ended, as the server picks it by due time. */
export interface CronLastRun {
  /** The occurrence, which opens as a run. */
  id: string
  status: RunStatus
  /** When its last execution ended; absent while it is in progress. */
  executedAt?: string
  /** The workflow the occurrence started. */
  workflowInstanceId?: string
  /** How that workflow stands now; absent once it has been removed. */
  workflowStatus?: WorkflowStatus
}

/**
 * A cron job as its list row, its page, and a live change carry it; `nextFires` is filled on its page and absent in a
 * live change.
 */
export interface CronJob {
  id: string
  function: string
  description?: string
  expression: string
  /** The server's plain reading of the expression: `Every 5 minutes`. */
  reading?: string
  /** The zone the expression fires in; empty means the scheduler's zone. */
  timeZoneId: string
  culture?: string
  uiCulture?: string
  isPaused: boolean
  definedInCode: boolean
  /** Whether each fire starts a workflow rather than one run. */
  startsWorkflow: boolean
  onOverlap: 'Allow' | 'Skip'
  retries: number
  /** The schedule policy that filters the cron job's fire instants. */
  schedulePolicyName?: string
  /** Why that policy excludes the present instant; absent when it admits it. */
  policyExclusion?: string
  nextDueAt: string
  validationMessage?: string
  /**
   * Filled on the cron job's page; absent in a live change, so a cached page keeps its fires while it reads the
   * updated schedule.
   */
  nextFires?: string[]
  /**
   * Absent for a cron job that never ran. A live change carries none, so the row keeps the one it was read with until
   * the list is read again.
   */
  lastRun?: CronLastRun
  version: string
}

/** What a stored or typed expression would do, in the zone it fires in, as the server computes it. */
export interface SchedulePreview {
  timeZoneId: string
  reading?: string
  nextFires: string[]
  validationMessage?: string
  /** The instants a schedule policy excludes, one per blackout. */
  skipped?: { at: string; reason: string }[]
}

/** A named business calendar and what references it. */
export interface SchedulePolicy {
  name: string
  description?: string
  timeZoneId: string
  /** Empty allows every weekday. */
  allowedDaysOfWeek: string[]
  /** Empty allows the whole day. */
  timeWindows: { start: string; end: string }[]
  excludedDates: string[]
  excludedAnnualDates: { month: number; day: number }[]
  dateProviderNames: string[]
  providedExcludedDates: string[]
  requiredPolicyNames: string[]
  excludedPolicyNames: string[]
  version: number
  definedInCode: boolean
  cronJobs: { id: string; function: string }[]
  referencingPolicyNames: string[]
}

export async function fetchSchedulePolicies(api: DashboardApi) {
  return (await api.request<{ items: SchedulePolicy[] }>({ method: 'GET', path: 'jobs/schedule-policies' })).items
}

export function fetchSchedulePolicy(api: DashboardApi, name: string) {
  return api.request<SchedulePolicy>({ method: 'GET', path: `jobs/schedule-policies/${encodeURIComponent(name)}` })
}

/** A registered function, what runs it, and how its runs went in the last 24 hours. */
export interface JobFunction {
  name: string
  contractVersion: string
  priority: string
  maxConcurrency: number
  timeoutMilliseconds?: number
  requestType?: string
  /** The request's JSON Schema, absent when the server has none to offer; `readSchema` narrows it. */
  requestSchema?: unknown
  requestExample?: unknown
  cronExpression?: string
  /** The live nodes whose run filter claims it. */
  claimedBy: string[]
  succeeded: number
  failed: number
  running: number
  waiting: number
  lastExecutedAt?: string
  cronJobs: string[]
}

export const schedulerStates = ['Running', 'Stopped', 'Unknown'] as const

export type SchedulerState = (typeof schedulerStates)[number]

/** A live node and the functions its run filter claims; `null` when it published none. */
export interface JobNode {
  identity: string
  state: string
  role?: string
  claimedFunctions?: string[] | null
  /** Whether this node serves the dashboard's requests. */
  isLocal: boolean
  /** The host's max concurrency; `null` when the node published none. */
  maxConcurrency: number | null
  /** The runs the node holds in progress, at most the count cap. */
  running: number
  runningCapped: boolean
  /** Its latest heartbeat, by the store's clock; `null` without membership. */
  lastHeartbeatAt: string | null
  /** The serving node's last scheduler exception; always `null` on a peer, which keeps its own. */
  lastHostException: string | null
  lastHostExceptionAt: string | null
  /** Whether this node's scheduler loop is running, stopped, or unknown. */
  schedulerState: SchedulerState
  /** Why `schedulerState` is `Unknown`; absent when known. */
  schedulerStateReason?: string | null
}

/**
 * The zone when the browser's `Intl` API accepts it, else `undefined`. A host on Windows can name a zone `Intl` does
 * not know, such as `Egypt Standard Time`; callers then read the time in the display zone and keep the configured id
 * visible as text.
 */
export function usableTimeZone(zone: string | undefined) {
  return zone && isTimeZone(zone) ? zone : undefined
}

export const cronJobsTopic = 'jobs.cron-job'

/** An active cron job waits for its next fire, so it reads as scheduled; a paused one is stopped on purpose. */
export function cronStatusMark(cronJob: Pick<CronJob, 'isPaused'>): { tone: DashboardStateRole; label: string } {
  return cronJob.isPaused ? { tone: 'off', label: 'Paused' } : { tone: 'sched', label: 'Active' }
}

const nodeTones: Readonly<Record<string, DashboardStateRole>> = {
  Alive: 'ok',
  Suspected: 'proc',
  Dead: 'fail',
  Left: 'off',
}

export function nodeStatusMark(node: Pick<JobNode, 'state'>): { tone: DashboardStateRole; label: string } {
  return { tone: nodeTones[node.state] ?? 'off', label: node.state }
}

const schedulerTones: Readonly<Record<SchedulerState, DashboardStateRole>> = {
  Running: 'ok',
  Stopped: 'off',
  Unknown: 'off',
}

export function schedulerStatusMark(node: Pick<JobNode, 'schedulerState'>): {
  tone: DashboardStateRole
  label: string
} {
  return { tone: schedulerTones[node.schedulerState] ?? 'off', label: node.schedulerState }
}

/**
 * The workers the alive nodes offer together: the sum of their max concurrency. `undefined` when no node is alive, or
 * when an alive node published none, because a sum that leaves a node out would read as the whole capacity.
 */
export function workerCapacity(nodes: readonly Pick<JobNode, 'state' | 'maxConcurrency'>[]) {
  const alive = nodes.filter((node) => node.state === 'Alive')
  let total = 0

  for (const node of alive) {
    if (node.maxConcurrency == null) {
      return undefined
    }

    total += node.maxConcurrency
  }

  return alive.length > 0 ? total : undefined
}

/** The cron job's display name: its description, or its function and expression. */
export function cronJobTitle(cronJob: Pick<CronJob, 'description' | 'function' | 'expression'>) {
  return cronJob.description || `${cronJob.function} (${cronJob.expression})`
}

/** The cron jobs, or one function's, without their next fires: the server fills those only when asked. */
export async function fetchCronJobs(api: DashboardApi, functionName?: string) {
  const answer = await api.request<{ items: CronJob[] }>({
    method: 'GET',
    path: 'jobs/cron-jobs',
    query: functionName ? { function: functionName } : undefined,
  })

  return { items: answer.items }
}

export function fetchCronJob(api: DashboardApi, id: string) {
  return api.request<CronJob>({
    method: 'GET',
    path: `jobs/cron-jobs/${encodeURIComponent(id)}`,
    query: { fires: '5' },
  })
}

export function fetchPreview(api: DashboardApi, expression: string, timeZoneId: string, schedulePolicy = '') {
  return api.request<SchedulePreview>({
    method: 'GET',
    path: 'jobs/cron-preview',
    query: {
      expression,
      count: '5',
      ...(timeZoneId ? { timeZoneId } : {}),
      ...(schedulePolicy ? { schedulePolicy } : {}),
    },
  })
}

export async function fetchFunctions(api: DashboardApi) {
  return (await api.request<{ items: JobFunction[] }>({ method: 'GET', path: 'jobs/functions' })).items
}

export async function fetchNodes(api: DashboardApi) {
  return (await api.request<{ items: JobNode[] }>({ method: 'GET', path: 'jobs/nodes' })).items
}
