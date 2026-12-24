import type { DashboardStateRole } from '@headless/dashboard-sdk'
import type { RowResult } from '@headless/dashboard-sdk/commands'
import type { DashboardApi } from '@headless/dashboard-sdk/data'
import type { RunStatus } from './runs.ts'

export const workflowsTopic = 'jobs.workflow'

const dashedGuidPattern = /^\{?([0-9a-f]{8})-([0-9a-f]{4})-([0-9a-f]{4})-([0-9a-f]{4})-([0-9a-f]{12})\}?$/i
const undashedGuidPattern = /^\{?([0-9a-f]{8})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{4})([0-9a-f]{12})\}?$/i

/** Normalizes any accepted GUID route/query representation into canonical lowercase dashed form for SSE matching. */
export function normalizeWorkflowId(raw: string): string {
  const trimmed = raw.trim()
  const match = dashedGuidPattern.exec(trimmed) ?? undashedGuidPattern.exec(trimmed)
  if (!match) {
    return trimmed
  }

  return `${match[1]}-${match[2]}-${match[3]}-${match[4]}-${match[5]}`.toLowerCase()
}

export const workflowStatuses = [
  'Running',
  'Succeeded',
  'Failed',
  'Cancelled',
  'Compensating',
  'Compensated',
  'CompensationFailed',
  'Resolved',
] as const

export type WorkflowStatus = (typeof workflowStatuses)[number]

export type WorkflowEndReason = 'Failure' | 'Cancellation' | 'Deadline'

export type CompensationDescriptorState = 'Pending' | 'Scheduled' | 'Completed' | 'Skipped' | 'Resolved'

export type WorkflowEventKind =
  | 'Enqueued'
  | 'CancelRequested'
  | 'DeadlineExceeded'
  | 'CompensationStarted'
  | 'CompensationRoundPublished'
  | 'CompensationFailed'
  | 'CompensationResumed'
  | 'CompensationSkipped'
  | 'WorkflowResolved'
  | 'WorkflowRetried'
  | 'Completed'

export type WorkflowAction = 'cancel' | 'resume' | 'skip' | 'resolve' | 'retry'

export interface WorkflowListItem {
  id: string
  name: string
  rootFunction: string
  status: WorkflowStatus
  endReason?: WorkflowEndReason
  deadlineAt?: string
  revision: number
  tenantId?: string
  correlationId?: string
  createdAt: string
  completedAt?: string
  currentCompensationRound: number
  failedCompensationCount: number
  waivedCompensationCount: number
}

export interface WorkflowList {
  items: WorkflowListItem[]
  count?: number
  countCapped?: boolean
  nextCursor?: string
  snapshotAt: string
}

export interface WaivedCompensation {
  compensationJobId: string
  stepId: string
  ordinal: number
  function: string
  actor: string
  reason: string
  waivedAt: string
}

export interface WorkflowDetail {
  id: string
  name: string
  rootFunction: string
  status: WorkflowStatus
  endReason?: WorkflowEndReason
  deadlineAt?: string
  revision: number
  tenantId?: string
  correlationId?: string
  createdAt: string
  completedAt?: string
  purgeAfter?: string
  stepCounts: Record<string, number>
  compensationStepCounts: Record<string, number>
  failedCompensationJobIds: string[]
  totalFailedCompensationCount: number
  hasMoreFailedCompensations: boolean
  waivedCompensations: WaivedCompensation[]
  availableActions: WorkflowAction[]
}

export interface WorkflowCompensationItem {
  descriptorId: string
  stepId: string
  stepName?: string
  undoJobId?: string
  ordinal: number
  round?: number
  isStatic: boolean
  isArmed: boolean
  function: string
  contractVersion: string
  state: CompensationDescriptorState
  undoStatus?: RunStatus
  retries: number
  retryCount: number
  failureFingerprint?: string
  exceptionMessage?: string
  waivedBy?: string
  waivedReason?: string
  waivedAt?: string
  createdAt: string
  executedAt?: string
}

export interface WorkflowCompensationList {
  items: WorkflowCompensationItem[]
  nextCursor?: string
  snapshotAt: string
}

export interface WorkflowEventItem {
  revision: number
  kind: WorkflowEventKind
  status: WorkflowStatus
  endReason?: WorkflowEndReason
  compensationRound?: number
  targetJobId?: string
  actor?: string
  reason?: string
  diagnostics?: string
  occurredAt: string
}

export interface WorkflowEventList {
  items: WorkflowEventItem[]
  nextAfterRevision?: number
  hasMore: boolean
  snapshotAt: string
}

export interface WorkflowCommandResponse {
  rows: RowResult[]
}

export function workflowStatusLabel(status: WorkflowStatus): string {
  switch (status) {
    case 'CompensationFailed':
      return 'Compensation failed'
    default:
      return status
  }
}

export function workflowStatusRole(status: WorkflowStatus): DashboardStateRole {
  switch (status) {
    case 'Running':
    case 'Compensating':
      return 'proc'
    case 'Succeeded':
    case 'Compensated':
      return 'ok'
    case 'Failed':
    case 'CompensationFailed':
      return 'fail'
    case 'Resolved':
      return 'sched'
    case 'Cancelled':
      return 'off'
  }
}

export function workflowStatusMark(status: WorkflowStatus): { tone: DashboardStateRole; label: string } {
  return { tone: workflowStatusRole(status), label: workflowStatusLabel(status) }
}

export function eventKindLabel(kind: WorkflowEventKind): string {
  switch (kind) {
    case 'Enqueued':
      return 'Enqueued'
    case 'CancelRequested':
      return 'Cancellation requested'
    case 'DeadlineExceeded':
      return 'Deadline exceeded'
    case 'CompensationStarted':
      return 'Compensation started'
    case 'CompensationRoundPublished':
      return 'Compensation round published'
    case 'CompensationFailed':
      return 'Compensation failed'
    case 'CompensationResumed':
      return 'Compensation resumed'
    case 'CompensationSkipped':
      return 'Compensation waived'
    case 'WorkflowResolved':
      return 'Workflow resolved'
    case 'WorkflowRetried':
      return 'Workflow retried'
    case 'Completed':
      return 'Completed'
  }
}

export function fetchWorkflows(
  api: DashboardApi,
  options: { status?: WorkflowStatus; limit?: number; after?: string } = {},
) {
  const query: Record<string, string> = {}

  if (options.status) {
    query.status = options.status
  }

  if (options.limit !== undefined) {
    query.limit = String(options.limit)
  }

  if (options.after) {
    query.after = options.after
  }

  return api.request<WorkflowList>({ method: 'GET', path: 'jobs/workflows', query })
}

export function fetchWorkflow(api: DashboardApi, workflowId: string) {
  return api.request<WorkflowDetail>({ method: 'GET', path: `jobs/workflows/${encodeURIComponent(workflowId)}` })
}

export function fetchWorkflowCompensations(
  api: DashboardApi,
  workflowId: string,
  options: { failedOnly?: boolean; limit?: number; after?: string } = {},
) {
  const query: Record<string, string> = {}

  if (options.failedOnly) {
    query.failedOnly = 'true'
  }

  if (options.limit !== undefined) {
    query.limit = String(options.limit)
  }

  if (options.after) {
    query.after = options.after
  }

  return api.request<WorkflowCompensationList>({
    method: 'GET',
    path: `jobs/workflows/${encodeURIComponent(workflowId)}/compensations`,
    query,
  })
}

export function fetchWorkflowEvents(
  api: DashboardApi,
  workflowId: string,
  options: { afterRevision?: number; limit?: number } = {},
) {
  const query: Record<string, string> = {}

  if (options.afterRevision !== undefined) {
    query.afterRevision = String(options.afterRevision)
  }

  if (options.limit !== undefined) {
    query.limit = String(options.limit)
  }

  return api.request<WorkflowEventList>({
    method: 'GET',
    path: `jobs/workflows/${encodeURIComponent(workflowId)}/events`,
    query,
  })
}

export function resumeCompensation(api: DashboardApi, workflowId: string, expectedRevision: number, reason: string) {
  return api.request<WorkflowCommandResponse>({
    method: 'POST',
    path: 'jobs/commands/jobs.resume-compensation',
    body: {
      ids: [workflowId],
      arguments: { expectedRevision },
      reason,
      confirmed: true,
    },
  })
}

export function skipCompensation(
  api: DashboardApi,
  workflowId: string,
  compensationJobId: string,
  expectedRevision: number,
  reason: string,
) {
  return api.request<WorkflowCommandResponse>({
    method: 'POST',
    path: 'jobs/commands/jobs.skip-compensation',
    body: {
      ids: [workflowId],
      arguments: { expectedRevision, compensationJobId },
      reason,
      confirmed: true,
    },
  })
}

export function resolveWorkflow(api: DashboardApi, workflowId: string, expectedRevision: number, reason: string) {
  return api.request<WorkflowCommandResponse>({
    method: 'POST',
    path: 'jobs/commands/jobs.resolve-workflow',
    body: {
      ids: [workflowId],
      arguments: { expectedRevision },
      reason,
      confirmed: true,
    },
  })
}

export function retryWorkflow(api: DashboardApi, workflowId: string, expectedRevision: number, reason: string) {
  return api.request<WorkflowCommandResponse>({
    method: 'POST',
    path: 'jobs/commands/jobs.retry-workflow',
    body: {
      ids: [workflowId],
      arguments: { expectedRevision },
      reason,
      confirmed: true,
    },
  })
}
