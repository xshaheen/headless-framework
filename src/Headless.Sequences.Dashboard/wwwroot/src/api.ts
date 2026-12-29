import { useDashboard } from '@headless/dashboard-sdk'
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

// In the order the screen lists the modes, so the mode chips read as the stat strip does.
export const sequenceModes = ['GapFree', 'Fast', 'Reported'] as const
export type SequenceMode = (typeof sequenceModes)[number]

export const sequenceResets = ['Never', 'Year', 'Month', 'Day', 'FiscalYear'] as const
export type SequenceReset = (typeof sequenceResets)[number]

export const scopes = ['host', 'tenant'] as const
export type Scope = (typeof scopes)[number]

export const policySources = ['registered', 'default'] as const
export type PolicySource = (typeof policySources)[number]

/** The stream topic the counter list keys its cache under; the module serves no changes, so nothing patches it. */
export const countersTopic = 'sequences.sequence-counter'

/** The topic an open panel's partition list keys its cache under. */
export const partitionsTopic = 'sequences.partition'

export interface SequencesSummary {
  total: number
  fast: number
  gapFree: number
  reported: number
  capped: boolean
  /** The counters in the partition their policy chooses now. */
  current: number
  currentCapped: boolean
  /** The earliest next reset across every policy, whatever the filters. */
  nextResetAt: string | null
}

export interface SequencePolicy {
  start: string
  step: string
  mode: SequenceMode
  blockSize: number
  reset: SequenceReset
  format: string | null
  fiscalYearStartMonth: number
  /** The time zone id the policy's dates and resets are decided in. */
  timeZone: string
}

export interface SequenceCounter {
  id: string
  /** Empty for the host scope. */
  tenantId: string
  isHost: boolean
  name: string
  /** Empty for a counter with no partition. */
  partition: string
  value: string
  updatedAt: string
  lastNumber: string | null
  isCurrentPartition: boolean
  nextResetAt: string | null
  mode: SequenceMode
  reset: SequenceReset
  policySource: PolicySource
  policy: SequencePolicy
}

/** The list's filters as the URL holds them; `tenant` is only ever set with the tenant scope. */
export interface CounterFilter {
  mode?: SequenceMode
  scope?: Scope
  tenant?: string
  current?: boolean
  q?: string
}

export function readSummary(value: unknown): SequencesSummary {
  const item = record(value, 'summary')

  return {
    total: count(item.total, 'total'),
    fast: count(item.fast, 'fast count'),
    gapFree: count(item.gapFree, 'gap-free count'),
    reported: count(item.reported, 'reported count'),
    capped: flag(item.capped, 'capped flag'),
    current: count(item.current, 'current count'),
    currentCapped: flag(item.currentCapped, 'current capped flag'),
    nextResetAt: optionalText(item.nextResetAt, 'next reset'),
  }
}

const int64Pattern = /^-?\d+$/
const int64Min = -9223372036854775808n
const int64Max = 9223372036854775807n
const int64Formatters = new Map<string, Intl.NumberFormat>()

/** Reads a signed 64-bit integer serialized as a base-10 string so values above 2^53 - 1 keep every digit. */
function readInt64(value: unknown, field: string): string {
  if (typeof value !== 'string' || !int64Pattern.test(value)) {
    throw shapeError(field)
  }

  const parsed = BigInt(value)

  if (parsed < int64Min || parsed > int64Max) {
    throw shapeError(field)
  }

  return value
}

/** Formats a base-10 64-bit integer string in `locale` without rounding values above `Number.MAX_SAFE_INTEGER`. */
export function formatInt64(locale: string, value: string): string {
  let formatter = int64Formatters.get(locale)

  if (!formatter) {
    if (int64Formatters.size >= 8) {
      int64Formatters.clear()
    }

    formatter = new Intl.NumberFormat(locale)
    int64Formatters.set(locale, formatter)
  }

  return formatter.format(BigInt(value))
}

function readPolicy(value: unknown): SequencePolicy {
  const item = record(value, 'policy')

  return {
    start: readInt64(item.start, 'start'),
    step: readInt64(item.step, 'step'),
    mode: oneOf(sequenceModes, item.mode, 'mode'),
    blockSize: count(item.blockSize, 'block size'),
    reset: oneOf(sequenceResets, item.reset, 'reset'),
    format: optionalText(item.format, 'format'),
    fiscalYearStartMonth: count(item.fiscalYearStartMonth, 'fiscal-year start month'),
    timeZone: text(item.timeZone, 'time zone'),
  }
}

export function readCounter(value: unknown): SequenceCounter {
  const item = record(value, 'counter')

  return {
    id: text(item.id, 'counter id'),
    tenantId: text(item.tenantId, 'tenant id'),
    isHost: flag(item.isHost, 'host flag'),
    name: text(item.name, 'name'),
    partition: text(item.partition, 'partition'),
    value: readInt64(item.value, 'value'),
    updatedAt: text(item.updatedAt, 'update time'),
    lastNumber: optionalText(item.lastNumber, 'last number'),
    isCurrentPartition: flag(item.isCurrentPartition, 'current partition flag'),
    nextResetAt: optionalText(item.nextResetAt, 'next reset'),
    mode: oneOf(sequenceModes, item.mode, 'mode'),
    reset: oneOf(sequenceResets, item.reset, 'reset'),
    policySource: oneOf(policySources, item.policySource, 'policy source'),
    policy: readPolicy(item.policy),
  }
}

export function readCounterPage(value: unknown): DashboardListPage<SequenceCounter> {
  const item = record(value, 'counter list')

  if (!Array.isArray(item.items)) {
    throw shapeError('counter list')
  }

  return { items: item.items.map(readCounter), nextCursor: optionalText(item.nextCursor, 'cursor') }
}

/** The filter's query values; `undefined` members are left out of the request. */
function filterQuery({ scope, tenant, q }: CounterFilter): Record<string, string> {
  const query: Record<string, string> = {}

  if (scope) {
    query.scope = scope
  }

  if (scope === 'tenant' && tenant) {
    query.tenant = tenant
  }

  if (q) {
    query.q = q
  }

  return query
}

/** The tenant scope with no submitted id names no tenant yet, so nothing is read for it. */
export function isReadable(filter: CounterFilter) {
  return filter.scope !== 'tenant' || Boolean(filter.tenant)
}

export const queryKeys = {
  summary: ['sequences', 'summary'],
  counter: (id: string) => ['sequences', 'counter', id],
} as const

/**
 * Reads every mounted query of the module again: the summary, the counter list, an open panel's partitions, and a
 * counter read by id. Invalidation refetches only enabled queries, so a read the view holds back stays unsent.
 */
export function refreshSequences(client: QueryClient) {
  void client.invalidateQueries({ queryKey: ['sequences'] })
  void client.invalidateQueries({ queryKey: listKey(countersTopic) })
  void client.invalidateQueries({ queryKey: listKey(partitionsTopic) })
}

/** The counts for the scope and search; the summary leaves the mode and current filters out, so the chips keep theirs. */
export function useSummary(filter: CounterFilter) {
  const { api } = useDashboard()
  const query = filterQuery(filter)

  return useQuery({
    queryKey: [...queryKeys.summary, query],
    queryFn: async () => readSummary(await api.request<unknown>({ method: 'GET', path: 'sequences/summary', query })),
    enabled: isReadable(filter),
    refetchOnMount: 'always',
  })
}

export async function fetchCounters(api: DashboardApi, filter: CounterFilter, cursor: string | undefined) {
  const query = filterQuery(filter)

  if (filter.mode) {
    query.mode = filter.mode
  }

  if (filter.current) {
    query.current = 'true'
  }

  if (cursor) {
    query.after = cursor
  }

  return readCounterPage(await api.request<unknown>({ method: 'GET', path: 'sequences/counters', query }))
}

export async function fetchPartitions(api: DashboardApi, id: string, cursor: string | undefined) {
  const query: Record<string, string> = { id }

  if (cursor) {
    query.before = cursor
  }

  return readCounterPage(await api.request<unknown>({ method: 'GET', path: 'sequences/counter/partitions', query }))
}

/** One counter by id, read only for a panel opened from a URL whose row the list does not hold. */
export function useCounter(id: string | undefined) {
  const { api } = useDashboard()

  return useQuery({
    queryKey: queryKeys.counter(id ?? ''),
    queryFn: async () =>
      readCounter(await api.request<unknown>({ method: 'GET', path: 'sequences/counter', query: { id: id ?? '' } })),
    enabled: id !== undefined,
    retry: false,
    refetchOnMount: 'always',
  })
}

/** The search parameter value as one of `values`, or `undefined` for none or a value the view does not serve. */
export function parseFilter<const T extends readonly string[]>(values: T, value: string | null): T[number] | undefined {
  return values.find((candidate) => candidate === value)
}

/** The list's filter from the page URL: a value the view does not serve reads as no filter. */
export function readFilter(params: URLSearchParams): CounterFilter {
  const scope = parseFilter(scopes, params.get('scope'))

  return {
    mode: parseFilter(sequenceModes, params.get('mode')),
    scope,
    tenant: scope === 'tenant' ? params.get('tenant') || undefined : undefined,
    current: params.get('current') === 'true' ? true : undefined,
    q: params.get('q') || undefined,
  }
}

export const modeLabels: Readonly<Record<SequenceMode, string>> = {
  Fast: 'Fast',
  GapFree: 'Gap-free',
  Reported: 'Reported',
}

export const resetLabels: Readonly<Record<SequenceReset, string>> = {
  Never: 'Never',
  Year: 'Year',
  Month: 'Month',
  Day: 'Day',
  FiscalYear: 'Fiscal year',
}
