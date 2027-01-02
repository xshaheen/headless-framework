import { DashboardApiError, type ApiRequest } from '@headless/dashboard-sdk/data'
import { renderModule, type RenderModuleOptions } from '@headless/dashboard-sdk/testing'
import userEvent from '@testing-library/user-event'
import { vi } from 'vitest'
import type { NotificationCounts, NotificationSend } from '../src/api.ts'
import notifications from '../src/module.ts'

export const now = new Date('2026-11-27T10:00:00Z')

export function send(overrides: Partial<NotificationSend> & Pick<NotificationSend, 'id'>): NotificationSend {
  const tenantId = overrides.tenantId ?? 'acme'

  return {
    tenantId,
    isHost: tenantId === '',
    eventId: 'order-shipped:1001',
    notificationType: 'orders.shipped',
    templateCode: 'order_shipped',
    channel: 'email',
    recipientKind: 'user',
    recipientId: 'u-1',
    locale: 'en-US',
    senderName: null,
    isCritical: false,
    sendStatus: 'Sent',
    deliveryStatus: 'Delivered',
    denialReason: null,
    providerMessageId: 'msg-001',
    hasCallbackToken: true,
    failureKind: null,
    failureError: null,
    failureCode: null,
    deliveryFailureCode: null,
    referenceKind: null,
    referenceId: null,
    attemptCount: 1,
    createdAt: '2026-11-27T09:45:00Z',
    updatedAt: '2026-11-27T09:46:00Z',
    dueAt: '2026-11-27T09:45:00Z',
    sentAt: '2026-11-27T09:45:05Z',
    deliveredAt: '2026-11-27T09:46:00Z',
    lastCallbackAt: '2026-11-27T09:46:00Z',
    expiresAt: null,
    leaseGeneration: 1,
    leaseState: 'Settled',
    leaseExpiresAt: null,
    leaseHolder: 'worker-1#abcd',
    leaseTakeoverCount: 0,
    ...overrides,
  }
}

export const acmeSentEmail = send({
  id: '01950000-0000-7000-8000-000000000001',
  tenantId: 'acme',
  eventId: 'order-shipped:1001',
  notificationType: 'orders.shipped',
  channel: 'email',
  recipientId: 'u-1',
  locale: 'en-US',
  sendStatus: 'Sent',
  deliveryStatus: 'Delivered',
})

export const acmeFailedSms = send({
  id: '01950000-0000-7000-8000-000000000002',
  tenantId: 'acme',
  eventId: 'order-shipped:1002',
  notificationType: 'orders.shipped',
  templateCode: 'order_shipped_sms',
  channel: 'sms',
  recipientId: 'u-2',
  locale: 'ar-EG',
  sendStatus: 'Failed',
  deliveryStatus: 'None',
  providerMessageId: null,
  failureKind: 'InvalidRecipient',
  failureError: 'The provider refused the recipient.',
  failureCode: '21211',
  referenceKind: 'receipt',
  referenceId: '42',
  attemptCount: 1,
  sentAt: null,
  deliveredAt: null,
  lastCallbackAt: null,
})

export const hostUnknownPush = send({
  id: '01950000-0000-7000-8000-000000000003',
  tenantId: '',
  eventId: 'security-alert:900',
  notificationType: 'security.login',
  templateCode: 'security_login_push',
  channel: 'push',
  recipientKind: 'device',
  recipientId: 'dev-7',
  locale: 'en-GB',
  senderName: 'security-alerts',
  isCritical: true,
  sendStatus: 'Unknown',
  deliveryStatus: 'None',
  providerMessageId: null,
  hasCallbackToken: false,
  failureKind: 'Timeout',
  failureError: 'Provider request timed out after dispatch started.',
  attemptCount: 1,
  sentAt: null,
  deliveredAt: null,
  lastCallbackAt: null,
  leaseState: 'Abandoned',
  leaseTakeoverCount: 1,
})

export const globexDeniedEmail = send({
  id: '01950000-0000-7000-8000-000000000004',
  tenantId: 'globex',
  eventId: 'weekly-digest:44',
  notificationType: 'digest.weekly',
  templateCode: 'weekly_digest',
  channel: 'email',
  recipientId: 'u-9',
  locale: null,
  sendStatus: 'Denied',
  deliveryStatus: 'None',
  denialReason: 'user_opted_out',
  providerMessageId: null,
  hasCallbackToken: false,
  attemptCount: 0,
  sentAt: null,
  deliveredAt: null,
  lastCallbackAt: null,
  leaseGeneration: 0,
  leaseState: 'Idle',
  leaseHolder: null,
})

export const acmeCancelledEmail = send({
  id: '01950000-0000-7000-8000-000000000005',
  tenantId: 'acme',
  eventId: 'cart-reminder:77',
  notificationType: 'cart.reminder',
  templateCode: 'cart_reminder',
  channel: 'email',
  recipientId: 'u-3',
  sendStatus: 'Cancelled',
  deliveryStatus: 'None',
  providerMessageId: null,
  referenceKind: 'cart',
  referenceId: '77',
  attemptCount: 0,
  dueAt: '2026-11-30T09:00:00Z',
  sentAt: null,
  deliveredAt: null,
  lastCallbackAt: null,
  leaseGeneration: 0,
  leaseState: 'Idle',
  leaseHolder: null,
})

export function countsOf(
  rows: readonly NotificationSend[],
  overrides: Partial<NotificationCounts> = {},
): NotificationCounts {
  const by = (status: NotificationSend['sendStatus']) => ({
    count: rows.filter((row) => row.sendStatus === status).length,
    capped: false,
  })

  return {
    pending: by('Pending'),
    sent: by('Sent'),
    retrying: by('Retrying'),
    failed: by('Failed'),
    unknown: by('Unknown'),
    denied: by('Denied'),
    cancelled: by('Cancelled'),
    total: { count: rows.length, capped: false },
    ...overrides,
  }
}

export interface FakeServer {
  sends?: NotificationSend[]
  counts?: NotificationCounts
  pageSize?: number
  failure?: { status: number; message: string }
  extra?: (request: ApiRequest) => unknown
}

function scoped(rows: readonly NotificationSend[], query: Readonly<Record<string, string | readonly string[]>>) {
  return rows.filter(
    (row) =>
      (query.scope !== 'host' || row.isHost) &&
      (query.scope !== 'tenant' || row.tenantId === query.tenant) &&
      (!query.eventId || row.eventId === query.eventId) &&
      (!query.notificationType || row.notificationType === query.notificationType) &&
      (!query.channel || row.channel === query.channel) &&
      (!query.recipientKind || row.recipientKind === query.recipientKind) &&
      (!query.recipientId || row.recipientId === query.recipientId) &&
      (!query.referenceId || (row.referenceKind === query.referenceKind && row.referenceId === query.referenceId)) &&
      (!query.createdFrom || row.createdAt >= query.createdFrom) &&
      (!query.createdBefore || row.createdAt < query.createdBefore) &&
      (!query.locale || row.locale === query.locale) &&
      (!query.deliveryStatus || row.deliveryStatus === query.deliveryStatus),
  )
}

export function server(fake: FakeServer) {
  return (request: ApiRequest) => {
    const answered = fake.extra?.(request)

    if (answered !== undefined) {
      return answered
    }

    const query = request.query ?? {}
    const rows = fake.sends ?? []

    if (fake.failure && request.path.startsWith('notifications/')) {
      throw new DashboardApiError(fake.failure.status, fake.failure.message)
    }

    if (request.path === 'notifications/counts') {
      return fake.counts ?? countsOf(scoped(rows, query))
    }

    if (request.path === 'notifications/sends') {
      const matching = scoped(rows, query).filter((row) => !query.sendStatus || row.sendStatus === query.sendStatus)
      const start = typeof query.after === 'string' ? Number(query.after) : 0
      const size = fake.pageSize ?? matching.length
      const end = start + size

      return { items: matching.slice(start, end), nextCursor: end < matching.length ? String(end) : null }
    }

    if (request.path.startsWith('notifications/sends/')) {
      const id = decodeURIComponent(request.path.slice('notifications/sends/'.length))
      const found = rows.find((row) => row.id === id)

      if (!found) {
        throw new DashboardApiError(404, 'No notification send with this id was found.')
      }

      return found
    }

    throw new DashboardApiError(404, `No fake for ${request.method} ${request.path}`)
  }
}

export function open(fake: FakeServer, options: RenderModuleOptions = {}) {
  return renderModule(notifications, { api: server(fake), ...options })
}

export function user() {
  return userEvent.setup({ advanceTimers: vi.advanceTimersByTime })
}
