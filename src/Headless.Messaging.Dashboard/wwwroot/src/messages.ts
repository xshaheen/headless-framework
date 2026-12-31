import { useDashboard, useModule } from '@headless/dashboard-sdk'
import { createCommandsApi, type CommandDefinition, type RowResult } from '@headless/dashboard-sdk/commands'
import type { DashboardStateRole } from '@headless/dashboard-sdk'
import {
  isNewerVersion,
  type CappedCount,
  type DashboardApi,
  type DashboardListPage,
} from '@headless/dashboard-sdk/data'
import type { ListPageRequest, ListRange } from '@headless/dashboard-sdk/table'
import { useQuery } from '@headless/dashboard-sdk/query'
import { useNavigate } from '@headless/dashboard-sdk/router'
import { useCallback, useRef, useState } from 'react'

export type MessageKind = 'published' | 'received'

export const messageStatuses = ['Failed', 'Scheduled', 'Succeeded', 'Delayed', 'Queued'] as const

export type MessageStatus = (typeof messageStatuses)[number]

/** The lanes a list filters by, as the server names them. */
export const messageLanes = ['Bus', 'Queue'] as const

export type MessageLane = (typeof messageLanes)[number]

/**
 * One stored row, as a list, a by-id read, and a live change's projection carry it. Its id is
 * `{node}~{store}~{storageId}`. A list row carries no version; a live change does.
 */
export interface MessageRow {
  id: string
  store: string
  storageId: string
  messageId?: string
  name?: string
  lane: string
  status?: MessageStatus
  consumer?: string
  retries: number
  added: string
  expiresAt?: string
  nextRetryAt?: string
  changedAt?: string
  failureFingerprint?: string
  /** The named transport a published row is sent through; missing for the default transport and on received rows. */
  transport?: string
  tenantId?: string
  /**
   * What a failed row failed with, `Type: message`, cut to one bounded line. A list serves it for failed rows only,
   * and a live change can leave an earlier one on a row that has moved on, so read it only while the row is failed.
   */
  reason?: string
  /** Whether a received row is held; missing when the read did not say. */
  isHeld?: boolean
  /** Whether a received row parks its key until it is re-executed or discarded; missing when the read did not say. */
  parksKey?: boolean
  /** Failed with no retry pending. */
  terminal: boolean
  version?: string
}

export interface MessageDetail {
  row: MessageRow
  /** Empty when `payloadWithheld` is set. */
  headers: Readonly<Record<string, string | null>>
  /** Empty when `payloadWithheld` is set. */
  content: string
  exceptionInfo?: string
  /** The correlation id, served beside the headers so a user who may not read them can still open its trace. */
  correlationId?: string
  /** The formatting culture, served beside the headers so a user who may not read them can still inspect it. */
  culture?: string
  /** The UI culture, served beside the headers so a user who may not read them can still inspect it. */
  uiCulture?: string
  /** Whether the server withheld the headers and body because the user may not read payloads. */
  payloadWithheld?: boolean
  /**
   * Where a claimed message's body is stored, served even when the payload is withheld; missing for a message stored
   * whole. Read it through `claimCheckOf`, which checks its shape.
   */
  claimCheck?: unknown
}

/** A claimed message's reference: where its body is stored and how many bytes it is. */
export interface ClaimCheck {
  location: string
  length: number
}

/** The detail's claim-check reference, or `undefined` for a message stored whole or a reference of another shape. */
export function claimCheckOf(detail: Pick<MessageDetail, 'claimCheck'>): ClaimCheck | undefined {
  const value = detail.claimCheck

  if (value === null || typeof value !== 'object' || !('location' in value) || !('length' in value)) {
    return undefined
  }

  const { location, length } = value

  return typeof location === 'string' && typeof length === 'number' ? { location, length } : undefined
}

/** Whether a claimed body is still in its store; `unknown` when the node has no claim check or the store did not answer. */
export const claimCheckStates = ['exists', 'missing', 'unknown'] as const

export type ClaimCheckState = (typeof claimCheckStates)[number]

/** Asks the row's node whether its claimed body still exists; the server bounds the store's answer. */
export async function fetchClaimCheckState(
  api: DashboardApi,
  kind: MessageKind,
  node: string,
  id: string,
): Promise<ClaimCheckState> {
  const answer = await api.request<unknown>({
    method: 'GET',
    path: `messaging/messages/${kind}/${encodeURIComponent(id)}/claim-check`,
    query: nodeQuery(node),
  })
  const state = answer !== null && typeof answer === 'object' && 'state' in answer ? answer.state : undefined

  return claimCheckStates.find((known) => known === state) ?? 'unknown'
}

/** The content type the payload endpoint answers, with no content, for a claimed body over the relay's size cap. */
export const claimedBodyTooLargeContentType = 'application/vnd.headless.claim-check.too-large'

/**
 * The content type the payload endpoint answers, with no content, for a claimed body the node could not read now: it
 * has no claim check, or its store failed. The blob may still exist, so it is not a not-found answer.
 */
export const claimedBodyUnavailableContentType = 'application/vnd.headless.claim-check.unavailable'

/** A claimed body, as the payload endpoint serves it after verifying it against its reference. */
export interface ClaimedBody {
  content: string
  contentType: string
}

/** Reads a claimed row's body from its store, through the payload endpoint and its permission. */
export async function fetchClaimedBody(
  api: DashboardApi,
  moduleId: string,
  kind: MessageKind,
  id: string,
): Promise<ClaimedBody> {
  const answer = await api.request<unknown>({
    method: 'GET',
    path: 'payload',
    query: { module: moduleId, kind, id },
  })

  if (answer === null || typeof answer !== 'object' || !('content' in answer) || !('contentType' in answer)) {
    throw new Error('The payload endpoint answered without a content and a content type.')
  }

  const { content, contentType } = answer

  if (typeof content !== 'string' || typeof contentType !== 'string') {
    throw new Error('The payload endpoint answered without a content and a content type.')
  }

  return { content, contentType }
}

/** A list's filter, as the URL carries it; the flags are `true` or empty. */
export interface MessageFilter {
  store: string
  status: MessageStatus | ''
  terminal: string
  retrying: string
  consumer: string
  name: string
  fingerprint: string
  held: string
  lane: MessageLane | ''
  messageId: string
}

// Typed as the whole filter, so a field added to MessageFilter must be listed here, and so in filterNames.
const emptyFilter: MessageFilter = {
  store: '',
  status: '',
  terminal: '',
  retrying: '',
  consumer: '',
  name: '',
  fingerprint: '',
  held: '',
  lane: '',
  messageId: '',
}

export const filterNames = Object.keys(emptyFilter) as (keyof MessageFilter)[]

const flags = new Set<keyof MessageFilter>(['terminal', 'retrying', 'held'])

export function readFilter(params: URLSearchParams, kind: MessageKind): MessageFilter {
  const filter = { ...emptyFilter }

  for (const name of filterNames) {
    const value = params.get(name) ?? ''

    if (name === 'status') {
      filter.status = messageStatuses.find((status) => status.toLowerCase() === value.toLowerCase()) ?? ''
    } else if (name === 'lane') {
      filter.lane = messageLanes.find((lane) => lane.toLowerCase() === value.toLowerCase()) ?? ''
    } else if (flags.has(name)) {
      // A flag reads only as `true`, the one value the server reads as set.
      filter[name] = value.toLowerCase() === 'true' ? 'true' : ''
    } else {
      filter[name] = value
    }
  }

  // A published row has no consumer and is never held; the server takes neither for it.
  if (kind === 'published') {
    filter.consumer = ''
    filter.held = ''
  } else {
    // Received rows live in the main store alone, so the received list takes no store.
    filter.store = ''
  }

  // The server refuses a retrying list with a status or terminal, so retrying wins as the sidebar's own list.
  if (filter.retrying) {
    filter.status = ''
    filter.terminal = ''
  }

  return filter
}

/**
 * Whether `row` matches `filter`, and the added time falls in `range`, as the server reads them, so a live change can
 * tell a row it left the filter. A search the browser cannot check, since a row carries no content, is the view's.
 */
export function messageMatches(row: MessageRow, filter: MessageFilter, range?: ListRange) {
  const added = Date.parse(row.added)

  return (
    (!range || (added >= Date.parse(range.start) && added < Date.parse(range.end))) &&
    (!filter.lane || row.lane === filter.lane) &&
    (!filter.messageId || row.messageId === filter.messageId) &&
    (!filter.store || row.store === filter.store) &&
    (!filter.status || row.status === filter.status) &&
    (!filter.terminal || row.terminal) &&
    (!filter.retrying || (row.status === 'Failed' && !row.terminal)) &&
    (!filter.consumer || row.consumer === filter.consumer) &&
    (!filter.name || row.name === filter.name) &&
    (!filter.fingerprint || row.failureFingerprint === filter.fingerprint) &&
    (!filter.held || row.isHeld === true)
  )
}

/**
 * Whether an Operation can scope by `filter` on a `kind` list. An Operation's filter names a store, status, terminal,
 * consumer, name, fingerprint, lane, message id, and added range; it cannot say retrying or held, so those lists act on
 * the checked rows only. An Operation also runs on one store, so a published list that merges every store acts on the
 * checked rows until a store is picked: otherwise its count would cover rows the Operation never touches.
 */
export function canScope(filter: MessageFilter, kind: MessageKind) {
  return !filter.retrying && !filter.held && (kind !== 'published' || Boolean(filter.store))
}

/**
 * The filter as an Operation's scope, on `node`: the server freezes exactly the rows it matches at confirm. A search
 * travels in the confirm's body and the server's encrypted token, never a URL; the operator log records it redacted.
 */
export function operationScope(
  filter: MessageFilter,
  node: string,
  range?: ListRange,
  search: MessageSearch = noSearch,
) {
  return {
    ...(search.content ? { content: search.content } : {}),
    ...(search.correlationId ? { correlationId: search.correlationId } : {}),
    ...(filter.lane ? { lane: filter.lane } : {}),
    ...(filter.messageId ? { messageId: filter.messageId } : {}),
    ...(range ? { from: range.start, before: range.end } : {}),
    ...(node ? { node } : {}),
    ...(filter.store ? { store: filter.store } : {}),
    ...(filter.status ? { status: filter.status } : {}),
    ...(filter.terminal ? { terminalOnly: true } : {}),
    ...(filter.consumer ? { consumer: filter.consumer } : {}),
    ...(filter.name ? { name: filter.name } : {}),
    ...(filter.fingerprint ? { fingerprint: filter.fingerprint } : {}),
  }
}

/** Which of the sidebar's lists `filter` is: `failed`, `retrying`, `held`, a status, or `all`. */
export function listName(filter: MessageFilter) {
  if (filter.held) {
    return 'held'
  }

  if (filter.retrying) {
    return 'retrying'
  }

  return filter.status ? filter.status.toLowerCase() : 'all'
}

/** What the filtered rows are, for the confirm and progress text: `failed received messages of OrderPlaced`. */
export function messagesNoun(kind: MessageKind, filter: MessageFilter, node: string) {
  const list = listName(filter)
  const state = list === 'all' ? '' : `${list} `

  return `${state}${kind} messages${filter.name ? ` of ${filter.name}` : ''}${node ? ` on ${node}` : ''}`
}

const statusRoles: Readonly<Record<MessageStatus, DashboardStateRole>> = {
  Failed: 'fail',
  Scheduled: 'sched',
  Succeeded: 'ok',
  Delayed: 'sched',
  Queued: 'enq',
}

/**
 * The mark a row shows. A held row reads held whatever its status; a failure with a retry pending reads retrying. A
 * command the server finished reads its pending label until the stream moves the row's version, keeping the stored
 * status's role.
 */
export function rowMark(
  row: Pick<MessageRow, 'status' | 'terminal' | 'isHeld'>,
  pending?: string,
): { tone: DashboardStateRole; label: string } {
  const mark: { tone: DashboardStateRole; label: string } = row.isHeld
    ? { tone: 'off', label: 'Held' }
    : row.status === 'Failed' && !row.terminal
      ? { tone: 'proc', label: 'Retrying' }
      : row.status
        ? { tone: statusRoles[row.status] ?? 'off', label: row.status }
        : { tone: 'off', label: 'Unknown' }

  return pending ? { tone: mark.tone, label: pending } : mark
}

/** A node's stream topic for one kind: the local node's is `messaging.{kind}`, another's `messaging.{kind}@{node}`. */
export function topicOf(kind: MessageKind | 'circuit', node: string) {
  return node ? `messaging.${kind}@${node}` : `messaging.${kind}`
}

/** The query a read names its node with; the local node is the one that answers without it. */
export function nodeQuery(node: string): Record<string, string> {
  return node ? { node } : {}
}

interface MessageListAnswer {
  items: MessageRow[]
  /** Sent with the first page only, the one read without a cursor. */
  count?: number
  countCapped?: boolean
  nextCursor?: string | null
  /** The stores that did not answer; their rows are missing from the page. */
  unavailable?: string[]
  /** A search that ran out of time in some store, whose matches may be missing from the page. */
  incomplete?: boolean
}

/** A list's search through stored messages. It lives in the view's state only: never the URL, the cursor, or a log. */
export interface MessageSearch {
  /** Text in the stored headers or body, as a literal substring, without regard to case. */
  content: string
  /** The correlation id, exactly and ordinally. */
  correlationId: string
}

export const noSearch: MessageSearch = { content: '', correlationId: '' }

/** The search a navigation carried in history state, such as `{ correlationId }` from the trace page. */
export function searchFromState(state: unknown): MessageSearch {
  const correlationId =
    typeof state === 'object' && state !== null && 'correlationId' in state ? state.correlationId : undefined
  return typeof correlationId === 'string' && correlationId !== '' ? { ...noSearch, correlationId } : noSearch
}

/**
 * The search as the keyset list's `search`, which keys its cache and comes back in each page request: empty when
 * nothing is searched, so the list reads the plain route.
 */
export function searchKey(search: MessageSearch) {
  return search.content || search.correlationId ? JSON.stringify([search.content, search.correlationId]) : ''
}

function readSearchKey(key: string | undefined): MessageSearch {
  if (!key) {
    return noSearch
  }

  const parsed: unknown = JSON.parse(key)

  return Array.isArray(parsed) && typeof parsed[0] === 'string' && typeof parsed[1] === 'string'
    ? { content: parsed[0], correlationId: parsed[1] }
    : noSearch
}

export type MessagePage = DashboardListPage<MessageRow> & {
  unavailable: string[]
  incomplete: boolean
}

const pageSize = 100
const flagFields = new Set<keyof MessageFilter>(['terminal', 'retrying', 'held'])

/**
 * One page of a list in the server order `request.sort` names, newest first by default: the first page, or the page
 * after the row `cursor` names. A search goes in the body of the list's search route, so its text never enters a URL.
 * Only the first page carries the count; the keyset list reads it from there.
 */
export async function fetchMessages(
  api: DashboardApi,
  kind: MessageKind,
  node: string,
  filter: MessageFilter,
  cursor?: string,
  request: Partial<Pick<ListPageRequest, 'sort' | 'search' | 'range'>> = {},
  limit = pageSize,
): Promise<MessagePage> {
  const fields: Record<string, string> = {}

  for (const name of filterNames) {
    const value = filter[name]

    if (value) {
      fields[name] = value
    }
  }

  if (request.sort) {
    fields.sort = request.sort.key
    fields.direction = request.sort.direction
  }

  if (request.range) {
    fields.from = request.range.start
    fields.before = request.range.end
  }

  if (cursor) {
    fields.after = cursor
  }

  const search = readSearchKey(request.search)
  const answer =
    search.content || search.correlationId
      ? await api.request<MessageListAnswer>({
          method: 'POST',
          path: `messaging/${kind}/search`,
          query: nodeQuery(node),
          // The body is JSON, so the flags travel as booleans and the limit as a number.
          body: {
            ...Object.fromEntries(
              Object.entries(fields).map(([name, value]) => [
                name,
                flagFields.has(name as keyof MessageFilter) ? value === 'true' : value,
              ]),
            ),
            limit,
            ...(search.content ? { content: search.content } : {}),
            ...(search.correlationId ? { correlationId: search.correlationId } : {}),
          },
        })
      : await api.request<MessageListAnswer>({
          method: 'GET',
          path: `messaging/${kind}`,
          query: { ...fields, limit: String(limit), ...nodeQuery(node) },
        })
  const unavailable = answer.unavailable ?? []
  const incomplete = answer.incomplete === true

  return {
    items: answer.items,
    // A store that did not answer, or a search that ran out of time, leaves rows out of the count: it reads as at least.
    ...(answer.count === undefined
      ? {}
      : {
          count: { value: answer.count, capped: answer.countCapped === true || unavailable.length > 0 || incomplete },
        }),
    nextCursor: answer.nextCursor ?? null,
    unavailable,
    incomplete,
  }
}

/** The capped count of a list's filter, read from its first page of one row. */
export async function countMessages(
  api: DashboardApi,
  kind: MessageKind,
  node: string,
  filter: MessageFilter,
): Promise<CappedCount> {
  const page = await fetchMessages(api, kind, node, filter, undefined, {}, 1)

  if (!page.count) {
    throw new Error(`The ${kind} list answered its first page without a count.`)
  }

  return page.count
}

/** One row with its headers, body, and failure, read on its node. */
export async function fetchMessage(api: DashboardApi, kind: MessageKind, node: string, id: string) {
  return api.request<MessageDetail>({
    method: 'GET',
    path: `messaging/messages/${kind}/${encodeURIComponent(id)}`,
    query: nodeQuery(node),
  })
}

/** An inbox generation of a received row, as the store's inbox operations keep it. */
export interface InboxGeneration {
  /** `0` for the first delivery, one more per re-execution. */
  number: number
  incarnationId: string
  origin: 'original' | 'replay'
  isCurrent: boolean
  replayOfIncarnationId?: string | null
  /** The object id of the row a replay re-executed, while the store keeps it. */
  replayOfId?: string | null
  /** When retention may delete the ended generation; absent while it runs. */
  expiresAt?: string | null
  /** `orphaned` while no host has the consumer registered. */
  recovery: 'orphaned' | 'routable'
}

/** A received row with its generation, when the store keeps one for it. */
export type GenerationRow = MessageRow & { generation?: InboxGeneration | null }

/** The rows of one received message across its consumers and re-executions, oldest first. */
export async function fetchGenerations(api: DashboardApi, node: string, messageId: string, consumer?: string) {
  const query = { messageId, ...(consumer ? { consumer } : {}), ...nodeQuery(node) }

  return (
    await api.request<{ items: GenerationRow[] }>({ method: 'GET', path: 'messaging/received/generations', query })
  ).items
}

export const viewOnlyReason = 'Needs operate permission'

export type MessageCommandName =
  | 're-execute'
  | 'discard'
  | 'purge'
  | 'hold'
  | 'release'
  | 're-send'
  | 'delete'
  | 'dispatch-now'
  | 'revoke'
  | 'reset-circuit'
  | 'force-open'
  | 'reset-backpressure'

/** The module's server commands as the server describes them to this user, with a viewer's commands disabled. */
export function useMessagingCommands() {
  const { api } = useDashboard()
  const module = useModule()
  const commands = useQuery({
    queryKey: ['commands', module.id],
    queryFn: () => createCommandsApi(api, module.id).list(),
    staleTime: Infinity,
  })
  const all = commands.data ?? []

  function find(name: MessageCommandName): CommandDefinition | undefined {
    const command = all.find((candidate) => candidate.id === `${module.id}.${name}`)

    if (!command || module.canOperate) {
      return command
    }

    return { ...command, canRun: false, disabledReason: command.disabledReason ?? viewOnlyReason }
  }

  return { all, find }
}

/** The words a row reads while a finished command waits for its change: `Re-executing…`. */
export const pendingLabels: Readonly<Partial<Record<MessageCommandName, string>>> = {
  're-execute': 'Re-executing…',
  discard: 'Discarding…',
  purge: 'Purging…',
  hold: 'Holding…',
  release: 'Releasing…',
  're-send': 'Re-sending…',
  delete: 'Deleting…',
  'dispatch-now': 'Dispatching…',
  revoke: 'Revoking…',
}

interface PendingEntry {
  version: string
  label: string
  /** Monotonic sequence when the command finished, so an earlier in-flight list read cannot settle this entry. */
  markedAt: number
}

function dropPending(
  current: ReadonlyMap<string, PendingEntry>,
  rows: readonly Pick<MessageRow, 'id' | 'version'>[],
  shouldDrop: (row: Pick<MessageRow, 'id' | 'version'>, entry: PendingEntry) => boolean,
) {
  if (current.size === 0) {
    return current
  }

  let next: Map<string, PendingEntry> | undefined

  for (const row of rows) {
    const entry = current.get(row.id)

    if (entry && shouldDrop(row, entry)) {
      next ??= new Map(current)
      next.delete(row.id)
    }
  }

  return next ?? current
}

/**
 * The rows a command finished on whose change has not arrived: each reads the command's pending label until its
 * version moves past the one it had when the operator ran it, or a read started after the command returns it.
 */
export function usePending() {
  const [pending, setPending] = useState<ReadonlyMap<string, PendingEntry>>(new Map())
  const sequence = useRef(0)

  const beginFetch = useCallback(() => {
    sequence.current += 1

    return sequence.current
  }, [])

  const mark = useCallback((ids: readonly string[], versions: ReadonlyMap<string, string>, label: string) => {
    sequence.current += 1
    const markedAt = sequence.current

    setPending((current) => {
      const next = new Map(current)

      for (const id of ids) {
        const version = versions.get(id)

        if (version !== undefined) {
          next.set(id, { version, label, markedAt })
        }
      }

      return next
    })
  }, [])

  const settle = useCallback((rows: readonly Pick<MessageRow, 'id' | 'version'>[]) => {
    setPending((current) => dropPending(current, rows, (row, entry) => isNewerVersion(row.version, entry.version)))
  }, [])

  const finishFetch = useCallback((started: number, rows: readonly Pick<MessageRow, 'id' | 'version'>[]) => {
    setPending((current) =>
      dropPending(
        current,
        rows,
        (row, entry) => isNewerVersion(row.version, entry.version) || started > entry.markedAt,
      ),
    )
  }, [])

  const labelOf = useCallback(
    (row: Pick<MessageRow, 'id' | 'version'>) => {
      const entry = pending.get(row.id)

      if (!entry) {
        return undefined
      }

      const isWaiting = row.version === undefined ? entry.version === '' : !isNewerVersion(row.version, entry.version)

      return isWaiting ? entry.label : undefined
    },
    [pending],
  )

  return { labelOf, mark, settle, beginFetch, finishFetch }
}

export type Pending = ReturnType<typeof usePending>

export function versionsOf(rows: readonly Pick<MessageRow, 'id' | 'version'>[]) {
  return new Map(rows.map((row) => [row.id, row.version ?? '']))
}

/**
 * What moves with every change of a stored row, so an answer kept under it is asked for again once the row changed. A
 * live change names its version; a list row carries none and says when it last changed instead.
 */
export function revisionOf(row: Pick<MessageRow, 'version' | 'changedAt'>) {
  return row.version ?? row.changedAt
}

/** A row action's `onDone`: the rows it finished on read its pending label until their change arrives. */
export function markDone(pending: Pending, versions: ReadonlyMap<string, string>, name: MessageCommandName) {
  const label = pendingLabels[name]

  return (rows: readonly RowResult[]) => {
    if (label) {
      pending.mark(
        rows.filter((row) => row.outcome === 'done').map((row) => row.id),
        versions,
        label,
      )
    }
  }
}

/** Opens a path of this module, such as a list filtered by a fingerprint. */
export function useModuleNavigate() {
  const navigate = useNavigate()
  const module = useModule()

  return (path: string) => void navigate(`/${module.id}/${path}`)
}

/** A failure group the attention aggregate counts, read from its id: `[{node}:]failed:{kind}:{fingerprint}:{consumer}:{store}`. */
export interface FailureGroup {
  node: string
  kind: MessageKind
  fingerprint: string
  consumer: string
  store: string
}

export function parseFailureGroup(id: string): FailureGroup | undefined {
  const parts = id.split(':')

  // A node name may hold colons or even be named `failed`, so locate `failed` followed by a valid kind and `v{n}`.
  for (let at = 0; at + 5 < parts.length; at++) {
    if (parts[at] !== 'failed') {
      continue
    }

    const kind = parts[at + 1]
    const version = parts[at + 2]!

    if ((kind !== 'published' && kind !== 'received') || !/^v\d+$/.test(version)) {
      continue
    }

    const node = at > 0 ? parts.slice(0, at).join(':') : ''

    if (at > 0 && !node) {
      return undefined
    }

    return {
      node,
      kind,
      fingerprint: `${version}:${parts[at + 3]!}`,
      // A consumer identity may hold a colon; the store, last, is a slug that holds none.
      consumer: parts.slice(at + 4, -1).join(':'),
      store: parts.at(-1)!,
    }
  }

  return undefined
}

/** The list a failure group opens: the failed rows of its store, consumer, and fingerprint, on its node. */
export function failureGroupPath(group: FailureGroup) {
  const params = new URLSearchParams({ status: 'Failed', terminal: 'true' })

  if (group.fingerprint) {
    params.set('fingerprint', group.fingerprint)
  }

  if (group.kind === 'received') {
    if (group.consumer) {
      params.set('consumer', group.consumer)
    }
  } else {
    params.set('store', group.store)
  }

  if (group.node) {
    params.set('node', group.node)
  }

  return `${group.kind}?${params.toString()}`
}

/** A peer's node state, as the last forwarded call found it. */
const nodeStates: Readonly<Record<string, { tone: DashboardStateRole; label: string }>> = {
  answering: { tone: 'ok', label: 'Answering' },
  'not-answering': { tone: 'fail', label: 'Not answering' },
  'key-rejected': { tone: 'fail', label: 'Key rejected' },
  'policy-denied': { tone: 'fail', label: 'Policy denied' },
  'view-only': { tone: 'proc', label: 'View only' },
  'insecure-peer': { tone: 'fail', label: 'Insecure peer' },
  'wrong-node': { tone: 'fail', label: 'Wrong node name' },
}

export function nodeMark(node: { isLocal: boolean; state?: string | null }): {
  tone: DashboardStateRole
  label: string
} {
  if (node.isLocal) {
    return { tone: 'ok', label: 'This node' }
  }

  if (!node.state) {
    return { tone: 'sched', label: 'Not called yet' }
  }

  return nodeStates[node.state] ?? { tone: 'fail', label: node.state }
}

export const circuitTones: Readonly<Record<'Closed' | 'Open' | 'HalfOpen', DashboardStateRole>> = {
  Closed: 'ok',
  Open: 'fail',
  HalfOpen: 'proc',
}

/** A circuit's state in words. */
export const circuitLabels: Readonly<Record<'Closed' | 'Open' | 'HalfOpen', string>> = {
  Closed: 'Closed',
  Open: 'Open',
  HalfOpen: 'Half open',
}

/** A .NET time span, `[d.]hh:mm:ss[.fffffff]`, in seconds; `undefined` when it is not one. */
export function spanSeconds(span: string) {
  const match = /^(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)$/.exec(span)

  if (!match) {
    return undefined
  }

  const [, days = '0', hours = '0', minutes = '0', seconds = '0'] = match

  return Number(days) * 86_400 + Number(hours) * 3_600 + Number(minutes) * 60 + Number(seconds)
}

/** A duration in seconds with its unit: `45 s`, `3 min`, `2 h`. */
export function formatSeconds(seconds: number, number: (value: number, options?: Intl.NumberFormatOptions) => string) {
  if (seconds < 60) {
    return `${number(seconds)} s`
  }

  if (seconds < 3_600) {
    return `${number(Math.round(seconds / 60))} min`
  }

  return `${number(seconds / 3_600, { maximumFractionDigits: 1 })} h`
}
