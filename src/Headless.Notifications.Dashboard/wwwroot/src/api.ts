import { useDashboard, type DashboardStateRole } from '@headless/dashboard-sdk'
import {
  listKey,
  readBoolean as flag,
  readNumber as count,
  readOneOf as oneOf,
  readOptionalString as optionalText,
  readRecord as record,
  readString as text,
  shapeError,
  type DashboardApi,
  type DashboardListPage,
} from '@headless/dashboard-sdk/data'
import { useQuery, type QueryClient } from '@headless/dashboard-sdk/query'

export const sendStatuses = ['Pending', 'Sent', 'Retrying', 'Failed', 'Unknown', 'Denied', 'Cancelled'] as const
export type NotificationSendStatus = (typeof sendStatuses)[number]

export const deliveryStatuses = [
  'None',
  'Queued',
  'Sent',
  'Delivered',
  'Opened',
  'Clicked',
  'Failed',
  'Bounced',
  'Complained',
] as const
export type NotificationDeliveryStatus = (typeof deliveryStatuses)[number]

export const rowLeaseStates = ['Idle', 'Active', 'Settled', 'Released', 'Abandoned', 'Revoked'] as const
export type RowLeaseState = (typeof rowLeaseStates)[number]

export const scopes = ['host', 'tenant'] as const
export type Scope = (typeof scopes)[number]

/** The stream topic the send list keys its cache under; the module serves no live feed, so nothing patches it. */
export const sendsTopic = 'notifications.notification-send'

export interface NotificationCount {
  count: number
  capped: boolean
}

export interface NotificationCounts {
  pending: NotificationCount
  sent: NotificationCount
  retrying: NotificationCount
  failed: NotificationCount
  unknown: NotificationCount
  denied: NotificationCount
  cancelled: NotificationCount
  total: NotificationCount
}

export interface NotificationSend {
  id: string
  /** Empty for the host scope. */
  tenantId: string
  isHost: boolean
  eventId: string
  notificationType: string
  templateCode: string
  channel: string
  recipientKind: string
  recipientId: string
  locale: string | null
  senderName: string | null
  isCritical: boolean
  sendStatus: NotificationSendStatus
  deliveryStatus: NotificationDeliveryStatus
  denialReason: string | null
  providerMessageId: string | null
  hasCallbackToken: boolean
  failureKind: string | null
  failureError: string | null
  failureCode: string | null
  deliveryFailureCode: string | null
  /** Set together with `referenceId`, or not at all. */
  referenceKind: string | null
  referenceId: string | null
  attemptCount: number
  createdAt: string
  updatedAt: string
  /** When the send may go out; a retried send is due since its last attempt. */
  dueAt: string
  sentAt: string | null
  deliveredAt: string | null
  lastCallbackAt: string | null
  expiresAt: string | null
  leaseGeneration: number
  leaseState: RowLeaseState
  leaseExpiresAt: string | null
  leaseHolder: string | null
  leaseTakeoverCount: number
}

/**
 * The list's filters. `tenant` is only ever set with the tenant scope, and `referenceKind` only with `referenceId`. The
 * URL holds the creation times as a range of days or a preset, which the view resolves to these instants.
 */
export interface NotificationFilter {
  scope?: Scope
  tenant?: string
  eventId?: string
  notificationType?: string
  channel?: string
  recipientKind?: string
  recipientId?: string
  referenceKind?: string
  referenceId?: string
  createdFrom?: string
  createdBefore?: string
  locale?: string
  sendStatus?: NotificationSendStatus
  deliveryStatus?: NotificationDeliveryStatus
}

function readCount(value: unknown, label: string): NotificationCount {
  const item = record(value, label)

  return {
    count: count(item.count, `${label} count`),
    capped: flag(item.capped, `${label} capped flag`),
  }
}

export function readCounts(value: unknown): NotificationCounts {
  const item = record(value, 'counts')

  return {
    pending: readCount(item.pending, 'pending'),
    sent: readCount(item.sent, 'sent'),
    retrying: readCount(item.retrying, 'retrying'),
    failed: readCount(item.failed, 'failed'),
    unknown: readCount(item.unknown, 'unknown'),
    denied: readCount(item.denied, 'denied'),
    cancelled: readCount(item.cancelled, 'cancelled'),
    total: readCount(item.total, 'total'),
  }
}

export function readSend(value: unknown): NotificationSend {
  const item = record(value, 'notification send')

  return {
    id: text(item.id, 'send id'),
    tenantId: text(item.tenantId, 'tenant id'),
    isHost: flag(item.isHost, 'host flag'),
    eventId: text(item.eventId, 'event id'),
    notificationType: text(item.notificationType, 'notification type'),
    templateCode: text(item.templateCode, 'template code'),
    channel: text(item.channel, 'channel'),
    recipientKind: text(item.recipientKind, 'recipient kind'),
    recipientId: text(item.recipientId, 'recipient id'),
    locale: optionalText(item.locale, 'locale'),
    senderName: optionalText(item.senderName, 'sender name'),
    isCritical: flag(item.isCritical, 'critical flag'),
    sendStatus: oneOf(sendStatuses, item.sendStatus, 'send status'),
    deliveryStatus: oneOf(deliveryStatuses, item.deliveryStatus, 'delivery status'),
    denialReason: optionalText(item.denialReason, 'denial reason'),
    providerMessageId: optionalText(item.providerMessageId, 'provider message id'),
    hasCallbackToken: flag(item.hasCallbackToken, 'callback token flag'),
    failureKind: optionalText(item.failureKind, 'failure kind'),
    failureError: optionalText(item.failureError, 'failure error'),
    failureCode: optionalText(item.failureCode, 'failure code'),
    deliveryFailureCode: optionalText(item.deliveryFailureCode, 'delivery failure code'),
    referenceKind: optionalText(item.referenceKind, 'reference kind'),
    referenceId: optionalText(item.referenceId, 'reference id'),
    attemptCount: count(item.attemptCount, 'attempt count'),
    createdAt: text(item.createdAt, 'created time'),
    updatedAt: text(item.updatedAt, 'updated time'),
    dueAt: text(item.dueAt, 'due time'),
    sentAt: optionalText(item.sentAt, 'sent time'),
    deliveredAt: optionalText(item.deliveredAt, 'delivered time'),
    lastCallbackAt: optionalText(item.lastCallbackAt, 'last callback time'),
    expiresAt: optionalText(item.expiresAt, 'expiry time'),
    leaseGeneration: count(item.leaseGeneration, 'lease generation'),
    leaseState: oneOf(rowLeaseStates, item.leaseState, 'lease state'),
    leaseExpiresAt: optionalText(item.leaseExpiresAt, 'lease expiry time'),
    leaseHolder: optionalText(item.leaseHolder, 'lease holder'),
    leaseTakeoverCount: count(item.leaseTakeoverCount, 'lease takeover count'),
  }
}

export function readSendPage(value: unknown): DashboardListPage<NotificationSend> {
  const item = record(value, 'send list')

  if (!Array.isArray(item.items)) {
    throw shapeError('send list')
  }

  return { items: item.items.map(readSend), nextCursor: optionalText(item.nextCursor, 'cursor') }
}

/** Shared query parameters for counts and sends; `sendStatus` is added only on the sends list. */
function sharedQuery(filter: NotificationFilter): Record<string, string> {
  const query: Record<string, string> = {}

  if (filter.scope) {
    query.scope = filter.scope
  }

  if (filter.scope === 'tenant' && filter.tenant) {
    query.tenant = filter.tenant
  }

  if (filter.eventId) {
    query.eventId = filter.eventId
  }

  if (filter.notificationType) {
    query.notificationType = filter.notificationType
  }

  if (filter.channel) {
    query.channel = filter.channel
  }

  if (filter.recipientKind) {
    query.recipientKind = filter.recipientKind
  }

  if (filter.recipientId) {
    query.recipientId = filter.recipientId
  }

  if (filter.referenceKind && filter.referenceId) {
    query.referenceKind = filter.referenceKind
    query.referenceId = filter.referenceId
  }

  if (filter.createdFrom) {
    query.createdFrom = filter.createdFrom
  }

  if (filter.createdBefore) {
    query.createdBefore = filter.createdBefore
  }

  if (filter.locale) {
    query.locale = filter.locale
  }

  if (filter.deliveryStatus) {
    query.deliveryStatus = filter.deliveryStatus
  }

  return query
}

/** The tenant scope with no submitted id names no tenant yet, so nothing is read for it. */
export function isReadable(filter: NotificationFilter) {
  return filter.scope !== 'tenant' || Boolean(filter.tenant)
}

export const queryKeys = {
  counts: ['notifications', 'counts'],
  send: (id: string) => ['notifications', 'send', id],
} as const

/** Reads every mounted query of the module again: counts, send list, and any send loaded by id. */
export function refreshNotifications(client: QueryClient) {
  void client.invalidateQueries({ queryKey: ['notifications'] })
  void client.invalidateQueries({ queryKey: listKey(sendsTopic) })
}

/** Reads any send loaded by id again, for a refresh that already moves the counts and the list to new queries. */
export function refreshSends(client: QueryClient) {
  void client.invalidateQueries({ queryKey: ['notifications', 'send'] })
}

/** Per-status counts matching all active filters except `sendStatus`, so the status chips keep their counts. */
export function useCounts(filter: NotificationFilter) {
  const { api } = useDashboard()
  const query = sharedQuery(filter)

  return useQuery({
    queryKey: [...queryKeys.counts, query],
    queryFn: async () => readCounts(await api.request<unknown>({ method: 'GET', path: 'notifications/counts', query })),
    enabled: isReadable(filter),
    refetchOnMount: 'always',
  })
}

export async function fetchSends(api: DashboardApi, filter: NotificationFilter, cursor: string | undefined) {
  const query = sharedQuery(filter)

  if (filter.sendStatus) {
    query.sendStatus = filter.sendStatus
  }

  if (cursor) {
    query.after = cursor
  }

  return readSendPage(await api.request<unknown>({ method: 'GET', path: 'notifications/sends', query }))
}

/** One send by id, read only for a panel opened from a URL whose row the current list does not hold. */
export function useSend(id: string | undefined) {
  const { api } = useDashboard()

  return useQuery({
    queryKey: queryKeys.send(id ?? ''),
    queryFn: async () =>
      readSend(
        await api.request<unknown>({
          method: 'GET',
          path: `notifications/sends/${encodeURIComponent(id ?? '')}`,
        }),
      ),
    enabled: id !== undefined,
    retry: false,
    refetchOnMount: 'always',
  })
}

export function parseFilter<const T extends readonly string[]>(values: T, value: string | null): T[number] | undefined {
  return values.find((candidate) => candidate === value)
}

/** The list's filter from the page URL: a value the view does not serve reads as no filter. */
export function readFilter(params: URLSearchParams): NotificationFilter {
  const scope = parseFilter(scopes, params.get('scope'))
  const referenceKind = params.get('referenceKind') || undefined
  const referenceId = params.get('referenceId') || undefined
  // The server refuses half a reference, so half of one in a hand-edited URL filters nothing.
  const hasReference = referenceKind !== undefined && referenceId !== undefined

  return {
    scope,
    tenant: scope === 'tenant' ? params.get('tenant') || undefined : undefined,
    eventId: params.get('eventId') || undefined,
    notificationType: params.get('notificationType') || undefined,
    channel: params.get('channel') || undefined,
    recipientKind: params.get('recipientKind') || undefined,
    recipientId: params.get('recipientId') || undefined,
    referenceKind: hasReference ? referenceKind : undefined,
    referenceId: hasReference ? referenceId : undefined,
    locale: params.get('locale') || undefined,
    sendStatus: parseFilter(sendStatuses, params.get('sendStatus')),
    deliveryStatus: parseFilter(deliveryStatuses, params.get('deliveryStatus')),
  }
}

export const sendStatusMarks: Readonly<Record<NotificationSendStatus, { tone: DashboardStateRole; label: string }>> = {
  Pending: { tone: 'enq', label: 'Pending' },
  Sent: { tone: 'ok', label: 'Sent' },
  Retrying: { tone: 'proc', label: 'Retrying' },
  Failed: { tone: 'fail', label: 'Failed' },
  Unknown: { tone: 'fail', label: 'Unknown' },
  Denied: { tone: 'off', label: 'Denied' },
  Cancelled: { tone: 'off', label: 'Cancelled' },
}

export const deliveryStatusMarks: Readonly<
  Record<NotificationDeliveryStatus, { tone: DashboardStateRole; label: string }>
> = {
  None: { tone: 'off', label: 'None' },
  Queued: { tone: 'enq', label: 'Queued' },
  Sent: { tone: 'proc', label: 'Sent' },
  Delivered: { tone: 'ok', label: 'Delivered' },
  Opened: { tone: 'ok', label: 'Opened' },
  Clicked: { tone: 'ok', label: 'Clicked' },
  Failed: { tone: 'fail', label: 'Failed' },
  Bounced: { tone: 'fail', label: 'Bounced' },
  Complained: { tone: 'fail', label: 'Complained' },
}

export const leaseStateLabels: Readonly<Record<RowLeaseState, string>> = {
  Idle: 'Idle',
  Active: 'Active',
  Settled: 'Settled',
  Released: 'Released',
  Abandoned: 'Abandoned',
  Revoked: 'Revoked',
}
