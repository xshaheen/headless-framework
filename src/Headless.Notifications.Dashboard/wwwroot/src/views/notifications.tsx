import { useDashboard } from '@headless/dashboard-sdk'
import {
  Actions,
  Banner,
  Button,
  Callout,
  DetailPanel,
  EmptyState,
  ExceptionBlock,
  FieldGrid,
  FieldGroup,
  Fields,
  FilterChip,
  FilterChips,
  FilterSelect,
  FilterToolbar,
  GridField,
  LoadError,
  Mono,
  PageFrame,
  PageHeader,
  QueryState,
  SegmentedControl,
  StatCard,
  StatStrip,
  StatusMark,
  Tag,
  TextInputField,
  Timestamp,
  usePageFrame,
  type PageFrameState,
} from '@headless/dashboard-sdk/components'
import { DashboardApiError, useDashboardKeysetList } from '@headless/dashboard-sdk/data'
import {
  DateRangeField,
  timeRangePresets,
  useListRange,
  useTimeRangeSearch,
  type TimeRange,
} from '@headless/dashboard-sdk/date-range'
import { ListIcon, PublishedIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQueryClient } from '@headless/dashboard-sdk/query'
import { useSearchParams } from '@headless/dashboard-sdk/router'
import { DataTable, SearchField } from '@headless/dashboard-sdk/table'
import { useCallback, useEffect, useState, type FormEvent, type ReactNode } from 'react'
import {
  deliveryStatuses,
  deliveryStatusMarks,
  fetchSends,
  isReadable,
  leaseStateLabels,
  readFilter,
  refreshNotifications,
  refreshSends,
  sendStatuses,
  sendStatusMarks,
  sendsTopic,
  useCounts,
  useSend,
  type NotificationCount,
  type NotificationCounts,
  type NotificationDeliveryStatus,
  type NotificationFilter,
  type NotificationSend,
  type NotificationSendStatus,
} from '../api.ts'

type ScopeChoice = 'all' | 'host' | 'tenant'

const scopeOptions = [
  { value: 'all', label: 'All' },
  { value: 'host', label: 'Host' },
  { value: 'tenant', label: 'Tenant' },
] as const satisfies readonly { value: ScopeChoice; label: string }[]

const deliveryOptions = deliveryStatuses.map((status) => ({
  value: status,
  label: deliveryStatusMarks[status].label,
}))

const filterParamNames = [
  'scope',
  'tenant',
  'eventId',
  'notificationType',
  'channel',
  'recipientKind',
  'recipientId',
  'referenceKind',
  'referenceId',
  'range',
  'from',
  'to',
  'locale',
  'sendStatus',
  'deliveryStatus',
] as const

const removableFilterFields: readonly {
  key: keyof NotificationFilter
  param: (typeof filterParamNames)[number]
  label: string
}[] = [
  { key: 'eventId', param: 'eventId', label: 'Event' },
  { key: 'notificationType', param: 'notificationType', label: 'Type' },
  { key: 'channel', param: 'channel', label: 'Channel' },
  { key: 'recipientKind', param: 'recipientKind', label: 'Recipient kind' },
  { key: 'recipientId', param: 'recipientId', label: 'Recipient id' },
  { key: 'locale', param: 'locale', label: 'Locale' },
]

/** The list as the page holds it: read, or not read because the tenant scope names no tenant yet. */
type SendList = { kind: 'read'; list: ReturnType<typeof useSendList> } | { kind: 'waiting' }

export default function NotificationsView() {
  const [params] = useSearchParams()
  const [timeRange, setTimeRange] = useTimeRangeSearch({ presets: timeRangePresets })
  const range = useListRange(timeRange)
  const filter = { ...readFilter(params), createdFrom: range?.start, createdBefore: range?.end }
  const created = { value: timeRange, onChange: setTimeRange }
  const searchKey = params.toString()

  // A tenant scope with no id reads nothing, so the list is never mounted for it and no request goes out.
  return isReadable(filter) ? (
    <ReadPage filter={filter} created={created} searchKey={searchKey} />
  ) : (
    <Page filter={filter} created={created} searchKey={searchKey} sends={{ kind: 'waiting' }} />
  )
}

/** The creation-time range as the URL holds it, beside the instants it resolves to in the filter. */
interface CreatedRange {
  value: TimeRange | undefined
  onChange: (range: TimeRange | undefined) => void
}

interface ReadPageProps {
  filter: NotificationFilter
  created: CreatedRange
  searchKey: string
}

function ReadPage({ filter, created, searchKey }: ReadPageProps) {
  const list = useSendList(filter)

  return <Page filter={filter} created={created} searchKey={searchKey} sends={{ kind: 'read', list }} />
}

function useSendList(filter: NotificationFilter) {
  const { api } = useDashboard()

  return useDashboardKeysetList<NotificationSend>({
    topic: sendsTopic,
    params: filter,
    fetchPage: (cursor) => fetchSends(api, filter, cursor),
  })
}

function Page({ filter, created, searchKey, sends }: ReadPageProps & { sends: SendList }) {
  const format = useFormat()
  const [, setParams] = useSearchParams()
  const counts = useCounts(filter)
  const rows = sends.kind === 'read' ? sends.list.rows : []
  const frame = usePageFrame({ viewId: 'notifications.sends', rows })
  // Choosing Tenant keeps the list until an id is submitted; clearing the recorded searchKey once the URL moves away
  // keeps an abandoned choice from coming back when a panel closes or history navigates back.
  const [choosingTenantFor, setChoosingTenantFor] = useState<string | null>(null)

  if (choosingTenantFor !== null && choosingTenantFor !== searchKey) {
    setChoosingTenantFor(null)
  }

  const isChoosingTenant = choosingTenantFor === searchKey
  const scopeChoice: ScopeChoice = isChoosingTenant ? 'tenant' : (filter.scope ?? 'all')

  const toolbarActive = [
    filter.scope,
    filter.deliveryStatus,
    filter.notificationType,
    filter.channel,
    filter.recipientKind,
    filter.recipientId,
    filter.referenceId,
    created.value,
    filter.locale,
  ].filter(Boolean).length

  const totalActive = [filter.eventId, filter.sendStatus].filter(Boolean).length + toolbarActive

  function update(change: (next: URLSearchParams) => void, replace = false) {
    setChoosingTenantFor(null)
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        change(next)

        return next
      },
      { replace },
    )
  }

  function setParam(name: (typeof filterParamNames)[number], value: string | undefined) {
    update((next) => (value ? next.set(name, value) : next.delete(name)))
  }

  function chooseScope(choice: ScopeChoice) {
    if (choice === 'tenant') {
      setChoosingTenantFor(searchKey)

      return
    }

    update((next) => {
      next.delete('tenant')

      if (choice === 'host') {
        next.set('scope', 'host')
      } else {
        next.delete('scope')
      }
    })
  }

  function submitTenant(tenant: string) {
    update((next) => {
      next.set('scope', 'tenant')

      if (tenant) {
        next.set('tenant', tenant)
      } else {
        next.delete('tenant')
      }
    })
  }

  function applyMoreFilters(values: Partial<MoreFilterValues>) {
    update((next) => {
      for (const [key, value] of Object.entries(values) as [keyof MoreFilterValues, string][]) {
        const trimmed = value.trim()

        if (trimmed) {
          next.set(key, trimmed)
        } else {
          next.delete(key)
        }
      }
    })
  }

  function clearFilters() {
    update((next) => {
      for (const name of filterParamNames) {
        next.delete(name)
      }
    })
  }

  const list = sends.kind === 'read' ? sends.list : undefined
  const listed = list?.rows.find((row) => row.id === frame.openId)
  const client = useQueryClient()
  const isReadableFilter = isReadable(filter)

  const refresh = useCallback(() => {
    if (isReadableFilter) {
      refreshNotifications(client)
    }
  }, [client, isReadableFilter])

  function refreshToNow() {
    // A preset window ends when it was picked, so picking it again is what lets newer sends in.
    if (isReadableFilter && created.value?.kind === 'preset') {
      created.onChange(created.value)
      refreshSends(client)
    } else {
      refresh()
    }
  }

  // The inspector serves no change feed, so the view reads again when the operator comes back to the window.
  useEffect(() => {
    if (!isReadableFilter) {
      return
    }

    window.addEventListener('focus', refresh)

    return () => window.removeEventListener('focus', refresh)
  }, [refresh, isReadableFilter])

  return (
    <PageFrame
      frame={frame}
      stats={<SummaryStats counts={counts.data} filter={filter} />}
      header={
        <PageHeader
          title="Notifications"
          count={
            counts.data
              ? `${format.count({ value: counts.data.total.count, capped: counts.data.total.capped })} sends`
              : undefined
          }
          description={<ReadAt list={list} />}
          actions={<Button onPress={refreshToNow}>Refresh</Button>}
          toolbar={
            <FilterToolbar
              active={toolbarActive}
              chips={
                <SendStatusChips
                  counts={counts.data}
                  filter={filter}
                  onPickStatus={(status) => setParam('sendStatus', status)}
                  onClearParam={(param) => setParam(param, undefined)}
                  onClearReference={() => applyMoreFilters({ referenceKind: '', referenceId: '' })}
                />
              }
              search={
                <SearchField
                  label="Event id"
                  placeholder="Exact event id"
                  mode="submit"
                  compact
                  defaultValue={filter.eventId}
                  onSearch={(value) => setParam('eventId', value || undefined)}
                />
              }
              more={
                <>
                  <DateRangeField
                    label="Created"
                    value={created.value}
                    onChange={created.onChange}
                    presets={timeRangePresets}
                    compact
                  />
                  <MoreFiltersForm filter={filter} onApply={applyMoreFilters} />
                </>
              }
            >
              <SegmentedControl label="Scope" options={scopeOptions} value={scopeChoice} onChange={chooseScope} />
              {scopeChoice === 'tenant' ? (
                <SearchField
                  label="Tenant id"
                  placeholder="Exact tenant id"
                  mode="submit"
                  compact
                  defaultValue={filter.tenant}
                  onSearch={submitTenant}
                />
              ) : null}
              <FilterSelect
                label="Delivery"
                emptyLabel="Any delivery"
                options={deliveryOptions}
                value={filter.deliveryStatus ?? ''}
                onChange={(value) => setParam('deliveryStatus', value || undefined)}
              />
            </FilterToolbar>
          }
        />
      }
      panel={frame.openId ? <SendPanel id={frame.openId} listed={listed} /> : undefined}
    >
      {counts.isError && !list?.query.isError ? (
        <LoadError
          message={`The counts did not load: ${counts.error.message}`}
          kept={counts.data !== undefined}
          onRetry={() => void counts.refetch()}
        />
      ) : null}
      {list ? (
        <QueryState query={list.query} label="Loading notification sends" rows={4} shape="table">
          {() => <SendsTable list={list} frame={frame} isFiltered={totalActive > 0} onClear={clearFilters} />}
        </QueryState>
      ) : (
        <EmptyState icon={ListIcon} title="Enter a tenant id" placement="region">
          Type an exact tenant id in the Tenant id field and press Enter to list that tenant&apos;s notification sends.
        </EmptyState>
      )}
    </PageFrame>
  )
}

interface MoreFilterValues {
  notificationType: string
  channel: string
  recipientKind: string
  recipientId: string
  referenceKind: string
  referenceId: string
  locale: string
}

function MoreFiltersForm({
  filter,
  onApply,
}: {
  filter: NotificationFilter
  onApply: (values: MoreFilterValues) => void
}) {
  const [notificationType, setNotificationType] = useState(filter.notificationType ?? '')
  const [channel, setChannel] = useState(filter.channel ?? '')
  const [recipientKind, setRecipientKind] = useState(filter.recipientKind ?? '')
  const [recipientId, setRecipientId] = useState(filter.recipientId ?? '')
  const [referenceKind, setReferenceKind] = useState(filter.referenceKind ?? '')
  const [referenceId, setReferenceId] = useState(filter.referenceId ?? '')
  const [isReferenceChecked, setIsReferenceChecked] = useState(false)
  const [locale, setLocale] = useState(filter.locale ?? '')
  const isKindMissing = !referenceKind.trim() && Boolean(referenceId.trim())
  const isIdMissing = !referenceId.trim() && Boolean(referenceKind.trim())

  useEffect(() => {
    setNotificationType(filter.notificationType ?? '')
    setChannel(filter.channel ?? '')
    setRecipientKind(filter.recipientKind ?? '')
    setRecipientId(filter.recipientId ?? '')
    setReferenceKind(filter.referenceKind ?? '')
    setReferenceId(filter.referenceId ?? '')
    setLocale(filter.locale ?? '')
  }, [
    filter.notificationType,
    filter.channel,
    filter.recipientKind,
    filter.recipientId,
    filter.referenceKind,
    filter.referenceId,
    filter.locale,
  ])

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setIsReferenceChecked(true)

    if (isKindMissing || isIdMissing) {
      return
    }

    onApply({ notificationType, channel, recipientKind, recipientId, referenceKind, referenceId, locale })
  }

  function reset() {
    setNotificationType('')
    setChannel('')
    setRecipientKind('')
    setRecipientId('')
    setReferenceKind('')
    setReferenceId('')
    setIsReferenceChecked(false)
    setLocale('')
    onApply({
      notificationType: '',
      channel: '',
      recipientKind: '',
      recipientId: '',
      referenceKind: '',
      referenceId: '',
      locale: '',
    })
  }

  return (
    <form onSubmit={submit}>
      <Fields label="Additional exact-match filters">
        <TextInputField
          label="Notification type"
          name="notificationType"
          width="medium"
          code
          value={notificationType}
          onChange={setNotificationType}
        />
        <TextInputField label="Channel" name="channel" width="medium" code value={channel} onChange={setChannel} />
        <TextInputField
          label="Recipient kind"
          name="recipientKind"
          width="medium"
          code
          value={recipientKind}
          onChange={setRecipientKind}
        />
        <TextInputField
          label="Recipient id"
          name="recipientId"
          width="medium"
          code
          value={recipientId}
          onChange={setRecipientId}
        />
        <TextInputField
          label="Reference kind"
          name="referenceKind"
          width="medium"
          code
          value={referenceKind}
          onChange={setReferenceKind}
          error={isReferenceChecked && isKindMissing ? 'Enter the kind of the reference too.' : undefined}
        />
        <TextInputField
          label="Reference id"
          name="referenceId"
          width="medium"
          code
          value={referenceId}
          onChange={setReferenceId}
          error={isReferenceChecked && isIdMissing ? 'Enter the id of the reference too.' : undefined}
        />
        <TextInputField label="Locale" name="locale" width="medium" code value={locale} onChange={setLocale} />
        <Actions>
          <Button type="submit" variant="primary">
            Apply filters
          </Button>
          <Button onPress={reset}>Reset</Button>
        </Actions>
      </Fields>
    </form>
  )
}

function ReadAt({ list }: { list: ReturnType<typeof useSendList> | undefined }) {
  const updatedAt = list?.query.dataUpdatedAt

  return (
    <>
      View only. Reading the send ledger never dispatches or retries a notification.
      {updatedAt ? (
        <>
          {' Read '}
          <Timestamp value={new Date(updatedAt).toISOString()} />
        </>
      ) : null}
    </>
  )
}

/** Keeps all non-status filters and links into one send status (or clears it for Total). */
function statusLink(params: URLSearchParams, filter: NotificationFilter, status: NotificationSendStatus | undefined) {
  const next = new URLSearchParams()

  for (const name of filterParamNames) {
    const value = params.get(name)

    if (value && name !== 'sendStatus' && (name !== 'tenant' || filter.scope === 'tenant')) {
      next.set(name, value)
    }
  }

  if (status) {
    next.set('sendStatus', status)
  }

  const query = next.toString()

  return query ? `?${query}` : '.'
}

function SummaryStats({ counts, filter }: { counts: NotificationCounts | undefined; filter: NotificationFilter }) {
  const [params] = useSearchParams()
  const format = useFormat()
  const isLinkable = isReadable(filter)

  function formatCount(entry: NotificationCount | undefined) {
    return entry === undefined ? '–' : format.count({ value: entry.count, capped: entry.capped })
  }

  return (
    <StatStrip label="Notifications at a glance">
      <StatCard
        label="Sends"
        value={formatCount(counts?.total)}
        to={isLinkable && filter.sendStatus ? statusLink(params, filter, undefined) : undefined}
      />
      <StatCard
        label="Sent"
        tone="ok"
        value={formatCount(counts?.sent)}
        to={isLinkable ? statusLink(params, filter, 'Sent') : undefined}
      />
      <StatCard
        label="Pending"
        tone="enq"
        value={formatCount(counts?.pending)}
        to={isLinkable ? statusLink(params, filter, 'Pending') : undefined}
      />
      <StatCard
        label="Retrying"
        tone="proc"
        value={formatCount(counts?.retrying)}
        to={isLinkable ? statusLink(params, filter, 'Retrying') : undefined}
      />
      <StatCard
        label="Failed"
        tone="fail"
        value={formatCount(counts?.failed)}
        to={isLinkable ? statusLink(params, filter, 'Failed') : undefined}
      />
      <StatCard
        label="Unknown"
        tone="fail"
        value={formatCount(counts?.unknown)}
        caption="Never retried automatically"
        to={isLinkable ? statusLink(params, filter, 'Unknown') : undefined}
      />
    </StatStrip>
  )
}

function SendStatusChips({
  counts,
  filter,
  onPickStatus,
  onClearParam,
  onClearReference,
}: {
  counts: NotificationCounts | undefined
  filter: NotificationFilter
  onPickStatus: (status: NotificationSendStatus | undefined) => void
  onClearParam: (param: (typeof filterParamNames)[number]) => void
  onClearReference: () => void
}) {
  const format = useFormat()
  const status = filter.sendStatus
  const byStatus: Readonly<Record<NotificationSendStatus, NotificationCount>> | undefined = counts && {
    Pending: counts.pending,
    Sent: counts.sent,
    Retrying: counts.retrying,
    Failed: counts.failed,
    Unknown: counts.unknown,
    Denied: counts.denied,
    Cancelled: counts.cancelled,
  }

  function shown(entry: NotificationCount | undefined) {
    return entry === undefined ? undefined : format.count({ value: entry.count, capped: entry.capped })
  }

  return (
    <FilterChips label="Filter by send status">
      <FilterChip
        label="All"
        count={shown(counts?.total)}
        pressed={status === undefined}
        onPress={() => onPickStatus(undefined)}
      />
      {sendStatuses.map((candidate) => (
        <FilterChip
          key={candidate}
          label={sendStatusMarks[candidate].label}
          count={shown(byStatus?.[candidate])}
          failing={candidate === 'Failed' || candidate === 'Unknown'}
          pressed={status === candidate}
          onPress={() => onPickStatus(status === candidate ? undefined : candidate)}
        />
      ))}
      {removableFilterFields.map(({ key, param, label }) => {
        const value = filter[key]

        return value ? <FilterChip key={param} label={label} value={value} onClear={() => onClearParam(param)} /> : null
      })}
      {filter.referenceId ? (
        <FilterChip
          label="Reference"
          value={`${filter.referenceKind}:${filter.referenceId}`}
          onClear={onClearReference}
        />
      ) : null}
    </FilterChips>
  )
}

function SendsTable({
  list,
  frame,
  isFiltered,
  onClear,
}: {
  list: ReturnType<typeof useSendList>
  frame: PageFrameState
  isFiltered: boolean
  onClear: () => void
}) {
  const format = useFormat()

  return (
    <DataTable
      label="Notification sends"
      frame={frame}
      rows={list.rows}
      hasMore={list.hasMore}
      isLoadingMore={list.isLoadingMore}
      loadMoreError={list.loadMoreError}
      onLoadMore={list.loadMore}
      onRetryLoadMore={list.retryLoadMore}
      emptyIcon={PublishedIcon}
      emptyTitle={isFiltered ? 'No sends match' : 'No notification sends yet'}
      emptyState={
        isFiltered
          ? 'No send-ledger row matches these filters.'
          : 'A send row is stored when the app dispatches a notification through unit.Notifications or INotificationDispatcher.'
      }
      emptyAction={isFiltered ? <Button onPress={onClear}>Clear filters</Button> : undefined}
      columns={[
        {
          id: 'notificationType',
          header: 'type',
          cell: (row) => <Mono>{row.notificationType}</Mono>,
          isRowHeader: true,
          kind: 'id',
          width: '1.5fr',
        },
        {
          id: 'sendStatus',
          header: 'send status',
          cell: (row) => <StatusMark {...sendStatusMarks[row.sendStatus]} />,
          kind: 'status',
          width: 120,
        },
        {
          id: 'deliveryStatus',
          header: 'delivery',
          cell: (row) => <DeliveryMark status={row.deliveryStatus} />,
          kind: 'status',
          width: 125,
        },
        {
          id: 'channel',
          header: 'channel',
          cell: (row) => <Tag>{row.channel}</Tag>,
          width: 96,
        },
        {
          id: 'recipient',
          header: 'recipient',
          cell: (row) => <Mono>{`${row.recipientKind}:${row.recipientId}`}</Mono>,
          kind: 'id',
          width: '1.4fr',
        },
        {
          id: 'eventId',
          header: 'event id',
          cell: (row) => <Mono>{row.eventId}</Mono>,
          kind: 'id',
          priority: 2,
          width: '1.4fr',
        },
        {
          id: 'tenant',
          header: 'scope',
          cell: (row) => <ScopeText send={row} />,
          priority: 2,
          width: 120,
        },
        {
          id: 'locale',
          header: 'locale',
          cell: (row) => (row.locale ? <Mono>{row.locale}</Mono> : null),
          priority: 2,
          width: 96,
        },
        {
          id: 'attempts',
          header: 'attempts',
          cell: (row) => format.number(row.attemptCount),
          kind: 'number',
          priority: 2,
          width: 96,
        },
        {
          id: 'createdAt',
          header: 'created',
          cell: (row) => <Timestamp value={row.createdAt} />,
          kind: 'time',
          width: 136,
        },
      ]}
    />
  )
}

function ScopeText({ send }: { send: NotificationSend }) {
  return send.isHost ? 'Host' : <Mono>{send.tenantId}</Mono>
}

function DeliveryMark({ status }: { status: NotificationDeliveryStatus }) {
  if (status === 'None') {
    return null
  }

  return <StatusMark {...deliveryStatusMarks[status]} />
}

/**
 * The open send. A row the list holds opens from that row; only a panel opened from a URL whose row is not listed
 * reads the send by id.
 */
function SendPanel({ id, listed }: { id: string; listed: NotificationSend | undefined }) {
  const read = useSend(listed ? undefined : id)

  if (listed) {
    return <SendDetail send={listed} />
  }

  if (read.isError && read.error instanceof DashboardApiError && read.error.status === 404) {
    return (
      <DetailPanel label="Notification send" name={id}>
        <Banner tone="warn">{read.error.message}</Banner>
      </DetailPanel>
    )
  }

  return read.data ? (
    <SendDetail
      send={read.data}
      notice={
        read.isError ? <LoadError message={read.error.message} kept onRetry={() => void read.refetch()} /> : undefined
      }
    />
  ) : (
    <DetailPanel label="Notification send" name={id}>
      <QueryState query={read} label="Loading the notification send" rows={6} shape="fields">
        {() => null}
      </QueryState>
    </DetailPanel>
  )
}

function SendDetail({ send, notice }: { send: NotificationSend; notice?: ReactNode }) {
  const format = useFormat()

  return (
    <DetailPanel
      label={`Notification send ${send.notificationType}`}
      name={send.notificationType}
      id={send.id}
      status={sendStatusMarks[send.sendStatus]}
    >
      {/* Two direct FieldGroup children fill the panel's two-column body cleanly. */}
      <FieldGroup>
        {notice}
        {send.failureError ? <ExceptionBlock type={send.failureKind ?? undefined} message={send.failureError} /> : null}
        <FieldGrid label="Outcome">
          <GridField label="Send status">
            <StatusMark {...sendStatusMarks[send.sendStatus]} />
          </GridField>
          <GridField label="Delivery status">
            <StatusMark {...deliveryStatusMarks[send.deliveryStatus]} />
          </GridField>
          <GridField label="Attempts">{format.number(send.attemptCount)}</GridField>
          <GridField label="Callback token">{send.hasCallbackToken ? 'Configured' : 'None'}</GridField>
          <GridField label="Provider message id">
            {send.providerMessageId ? <Mono>{send.providerMessageId}</Mono> : 'None'}
          </GridField>
          {send.denialReason ? (
            <GridField label="Denial reason">
              <Mono>{send.denialReason}</Mono>
            </GridField>
          ) : null}
          {send.failureKind ? (
            <GridField label="Failure kind">
              <Mono>{send.failureKind}</Mono>
            </GridField>
          ) : null}
          {send.failureCode ? (
            <GridField label="Failure code">
              <Mono>{send.failureCode}</Mono>
            </GridField>
          ) : null}
          {send.deliveryFailureCode ? (
            <GridField label="Delivery failure code">
              <Mono>{send.deliveryFailureCode}</Mono>
            </GridField>
          ) : null}
        </FieldGrid>
        <FieldGrid label="Routing">
          <GridField label="Scope">
            <ScopeText send={send} />
          </GridField>
          <GridField label="Event id">
            <Mono>{send.eventId}</Mono>
          </GridField>
          <GridField label="Template">
            <Mono>{send.templateCode}</Mono>
          </GridField>
          <GridField label="Channel">
            <Tag>{send.channel}</Tag>
          </GridField>
          <GridField label="Recipient">
            <Mono>{`${send.recipientKind}:${send.recipientId}`}</Mono>
          </GridField>
          <GridField label="Reference">
            {send.referenceKind && send.referenceId ? (
              <Mono>{`${send.referenceKind}:${send.referenceId}`}</Mono>
            ) : (
              'None'
            )}
          </GridField>
          <GridField label="Locale">{send.locale ? <Mono>{send.locale}</Mono> : 'None'}</GridField>
          <GridField label="Sender name">{send.senderName ? <Mono>{send.senderName}</Mono> : 'Default'}</GridField>
          <GridField label="Critical">{send.isCritical ? 'Yes' : 'No'}</GridField>
        </FieldGrid>
      </FieldGroup>
      <FieldGroup>
        <FieldGrid label="Timeline">
          <GridField label="Created">
            <Timestamp value={send.createdAt} />
          </GridField>
          <GridField label="Updated">
            <Timestamp value={send.updatedAt} />
          </GridField>
          <GridField label="Due">
            <Timestamp value={send.dueAt} scheduled />
          </GridField>
          <GridField label="Sent">
            <Timestamp value={send.sentAt} missing="Not sent" />
          </GridField>
          <GridField label="Delivered">
            <Timestamp value={send.deliveredAt} missing="Not confirmed" />
          </GridField>
          <GridField label="Last callback">
            <Timestamp value={send.lastCallbackAt} missing="None" />
          </GridField>
          <GridField label="Expires">
            <Timestamp value={send.expiresAt} scheduled missing="Never" />
          </GridField>
        </FieldGrid>
        <FieldGrid label="Lease">
          <GridField label="Lease state">{leaseStateLabels[send.leaseState]}</GridField>
          <GridField label="Generation">{format.number(send.leaseGeneration)}</GridField>
          <GridField label="Holder">{send.leaseHolder ? <Mono>{send.leaseHolder}</Mono> : 'None'}</GridField>
          <GridField label="Lease expires">
            <Timestamp value={send.leaseExpiresAt} scheduled missing="None" />
          </GridField>
          <GridField label="Takeovers">{format.number(send.leaseTakeoverCount)}</GridField>
        </FieldGrid>
        <Callout title="Read-only.">
          The ledger records at-most-once dispatch state. Sends in Unknown state may already have reached the provider
          and are never retried automatically.
        </Callout>
      </FieldGroup>
    </DetailPanel>
  )
}
