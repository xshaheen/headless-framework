import type { DashboardApi } from '../data/api.ts'

/** How a command is confirmed: not at all, in a dialog, or by typing the row count. */
export type Confirmation = 'none' | 'confirm' | 'typed'

export interface ArgumentProperty {
  type: 'string' | 'integer' | 'number' | 'boolean'
  /** The form label. */
  title: string
  enum?: readonly (string | number | boolean)[]
  minimum?: number
  maximum?: number
  /** Counted in Unicode code points (runes) to match the server; applies to text and to JSON text. */
  maxLength?: number
  /** `date-time`: an instant the form reads in the display time zone and sends as UTC ISO 8601. */
  format?: 'date-time'
  /** `application/json`: text that must parse as JSON, edited with the payload colours. */
  contentMediaType?: 'application/json'
  /** The instant must not be in the past; the server checks it again against its own clock. */
  notBeforeNow?: boolean
}

/** A command's arguments: the JSON-Schema subset the server validates and the shell renders as a form. */
export interface ArgumentSchema {
  type: 'object'
  required: readonly string[]
  properties: Readonly<Record<string, ArgumentProperty>>
}

/** A server command, as `GET {module}/commands` describes it for the signed-in user. */
export interface CommandDefinition {
  id: string
  label: string
  objectKind: string
  permission: 'view' | 'operate'
  capability?: string
  /** The declared confirmation; past `typedConfirmationAbove` rows a confirmed command is typed instead. */
  confirmation: Confirmation
  typedConfirmationAbove: number
  requiresReason: boolean
  /** The command that undoes this one: it runs without confirmation, and the toast offers Undo. */
  inverseCommandId?: string
  /** Whether the command can run over a filter as an Operation. */
  supportsFilter: boolean
  arguments: ArgumentSchema
  canRun: boolean
  /** Why the user may not run it, such as `Needs operate permission`. */
  disabledReason?: string
}

export type RowOutcome = 'done' | 'skipped' | 'failed'

/** An object a module owns: what the shell links and opens by. */
export interface ObjectRef {
  module: string
  kind: string
  id: string
  /** The node whose own store holds the object, when the module's store is not shared. */
  node?: string
}

export interface RowResult {
  id: string
  outcome: RowOutcome
  reason?: string
  /** The object the command created for this row, such as the run a duplicate made; absent when it made none. */
  created?: ObjectRef
}

export interface ObjectSummary {
  target: ObjectRef
  title: string
  status?: string
  traceId?: string
}

export interface CommandAvailability {
  id: string
  allowed: boolean
  disabledReason?: string
}

export interface ObjectAvailability {
  kind: string
  id: string
  commands: CommandAvailability[]
}

/** An Operation's frozen scope: its exact count, a sample, the confirmation the count needs, and its signed token. */
export interface OperationScope {
  operationId: string
  count: number
  confirmation: Confirmation
  sample: ObjectSummary[]
  token: string
  expiresAt: string
  chunkSize: number
}

export interface OperationChunk {
  operationId: string
  rows: RowResult[]
  /** The cursor the next chunk sends; absent once the scope is done. */
  nextCursor?: string | null
  done: boolean
}

export interface CommandCall {
  ids: readonly string[]
  arguments?: Readonly<Record<string, unknown>>
  reason?: string
  confirmed?: boolean
  typedCount?: number
}

export interface OperationConfirmCall {
  filter: unknown
  arguments?: Readonly<Record<string, unknown>>
  reason?: string
}

export interface OperationChunkCall {
  token: string
  cursor?: string
  confirmed: boolean
  typedCount?: number
}

/** The shell's command endpoints of one module, under `{apiBase}/{module}/commands`. */
export interface CommandsApi {
  module: string
  list(): Promise<CommandDefinition[]>
  allowed(kind: string, ids: readonly string[]): Promise<ObjectAvailability[]>
  run(commandId: string, call: CommandCall): Promise<RowResult[]>
  confirm(commandId: string, call: OperationConfirmCall): Promise<OperationScope>
  chunk(commandId: string, call: OperationChunkCall): Promise<OperationChunk>
}

/** Maximum targets per `GET {module}/commands/allowed` call, staying well under both the server cap and Kestrel's 8 KB request line limit. */
const maxAllowedTargetsPerRequest = 100
const maxAllowedQueryBytes = 3_072

function chunkAllowedIds(ids: readonly string[]): string[][] {
  const chunks: string[][] = []
  let current: string[] = []
  let bytes = 0

  for (const id of ids) {
    const added = 4 + encodeURIComponent(id).length

    if (current.length > 0 && (current.length >= maxAllowedTargetsPerRequest || bytes + added > maxAllowedQueryBytes)) {
      chunks.push(current)
      current = []
      bytes = 0
    }

    current.push(id)
    bytes += added
  }

  if (current.length > 0) {
    chunks.push(current)
  }

  return chunks
}

/** The command endpoints of `module`. */
export function createCommandsApi(api: DashboardApi, module: string): CommandsApi {
  const base = `${encodeURIComponent(module)}/commands`
  const at = (commandId: string, suffix = '') => `${base}/${encodeURIComponent(commandId)}${suffix}`

  return {
    module,
    async list() {
      return (await api.request<{ commands: CommandDefinition[] }>({ method: 'GET', path: base })).commands
    },
    async allowed(kind, ids) {
      if (ids.length === 0) {
        return []
      }

      const chunks = chunkAllowedIds(ids)
      const answers = await Promise.all(
        chunks.map((batch) =>
          api.request<{ objects: ObjectAvailability[] }>({
            method: 'GET',
            path: `${base}/allowed`,
            query: { kind, id: batch },
          }),
        ),
      )

      return answers.flatMap((answer) => answer.objects)
    },
    async run(commandId, call) {
      return (await api.request<{ rows: RowResult[] }>({ method: 'POST', path: at(commandId), body: call })).rows
    },
    confirm: (commandId, call) => api.request<OperationScope>({ method: 'POST', path: at(commandId, '/confirm'), body: call }),
    chunk: (commandId, call) => api.request<OperationChunk>({ method: 'POST', path: at(commandId, '/chunks'), body: call }),
  }
}

/** The confirmation a call over `count` rows needs: a confirmed command past the threshold is typed. */
export function effectiveConfirmation(command: Pick<CommandDefinition, 'confirmation' | 'typedConfirmationAbove'>, count: number): Confirmation {
  return command.confirmation !== 'none' && count > command.typedConfirmationAbove ? 'typed' : command.confirmation
}
