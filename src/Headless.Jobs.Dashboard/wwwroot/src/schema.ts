import { isRecord } from '@headless/dashboard-sdk/data'

interface NodeBase {
  nullable: boolean
  default?: unknown
}

export interface ObjectNode extends NodeBase {
  kind: 'object'
  properties: { name: string; required: boolean; node: SchemaNode }[]
}

/**
 * The part of JSON Schema 2020-12 the form draws, as the job generator writes it. A map has no fields to name, so it
 * is edited as JSON.
 */
export type SchemaNode =
  | ObjectNode
  | (NodeBase & { kind: 'array'; item: SchemaNode; minItems?: number; maxItems?: number })
  | (NodeBase & { kind: 'map' })
  | (NodeBase & {
      kind: 'string'
      format?: string
      contentEncoding?: string
      pattern?: string
      minLength?: number
      maxLength?: number
    })
  | (NodeBase & { kind: 'number'; integer: boolean; minimum?: number; maximum?: number })
  | (NodeBase & { kind: 'boolean' })
  | (NodeBase & { kind: 'choice'; options: { value: string | number; label: string }[] })

/** Field errors by the field's path, such as `lines[0].sku`; the request itself is the empty path. */
export type FieldErrors = Readonly<Record<string, string>>

export function propertyPath(path: string, name: string) {
  return path ? `${path}.${name}` : name
}

function optionalString(value: unknown) {
  return typeof value === 'string' ? value : undefined
}

function optionalNumber(value: unknown) {
  return typeof value === 'number' ? value : undefined
}

function choices(schema: Record<string, unknown>) {
  if (Array.isArray(schema['enum'])) {
    return schema['enum']
      .filter((value): value is string => typeof value === 'string')
      .map((value) => ({ value, label: value }))
  }

  if (!Array.isArray(schema['oneOf'])) {
    return undefined
  }

  const options: { value: string | number; label: string }[] = []

  for (const entry of schema['oneOf']) {
    if (!isRecord(entry)) {
      return undefined
    }

    const value = entry['const']

    if (typeof value === 'number' || typeof value === 'string') {
      options.push({ value, label: optionalString(entry['title']) ?? String(value) })
    } else if (entry['type'] !== 'null') {
      return undefined
    }
  }

  return options
}

/**
 * Reads a served schema, or returns nothing when it uses a construct the form cannot draw, such as a `$ref` of a type
 * that holds itself. The arguments are then typed as JSON.
 */
export function readSchema(schema: unknown): SchemaNode | undefined {
  if (!isRecord(schema) || '$ref' in schema || '$defs' in schema || 'anyOf' in schema) {
    return undefined
  }

  const declared = schema['type']
  const types: unknown[] = Array.isArray(declared) ? declared : [declared]
  const type = types.find((name) => name !== 'null')
  const base: NodeBase = {
    nullable: types.includes('null'),
    ...('default' in schema ? { default: schema['default'] } : {}),
  }

  if ('enum' in schema || 'oneOf' in schema) {
    const options = choices(schema)

    return options ? { ...base, kind: 'choice', options } : undefined
  }

  switch (type) {
    case 'string':
      return {
        ...base,
        kind: 'string',
        format: optionalString(schema['format']),
        contentEncoding: optionalString(schema['contentEncoding']),
        pattern: optionalString(schema['pattern']),
        minLength: optionalNumber(schema['minLength']),
        maxLength: optionalNumber(schema['maxLength']),
      }
    case 'integer':
    case 'number':
      return {
        ...base,
        kind: 'number',
        integer: type === 'integer',
        minimum: optionalNumber(schema['minimum']),
        maximum: optionalNumber(schema['maximum']),
      }
    case 'boolean':
      return { ...base, kind: 'boolean' }
    case 'array': {
      const item = readSchema(schema['items'])

      return item
        ? {
            ...base,
            kind: 'array',
            item,
            minItems: optionalNumber(schema['minItems']),
            maxItems: optionalNumber(schema['maxItems']),
          }
        : undefined
    }
    case 'object':
      return readObject(schema, base)
    default:
      return undefined
  }
}

function readObject(schema: Record<string, unknown>, base: NodeBase): SchemaNode | undefined {
  if ('additionalProperties' in schema) {
    return { ...base, kind: 'map' }
  }

  const declared = schema['properties']

  if (!isRecord(declared)) {
    return undefined
  }

  const required: unknown[] = Array.isArray(schema['required']) ? schema['required'] : []
  const properties: ObjectNode['properties'] = []

  for (const [name, property] of Object.entries(declared)) {
    const node = readSchema(property)

    if (!node) {
      return undefined
    }

    properties.push({ name, node, required: required.includes(name) })
  }

  return { ...base, kind: 'object', properties }
}

/**
 * Whether the number `text` names is the one that gets sent. A double holds 15 digits for certain, and more only where it
 * prints them back.
 */
export function sendsExactly(text: string) {
  const match = /^-?(\d*)(?:\.(\d*))?(?:[eE][+-]?\d+)?$/.exec(text)
  const significant = significantDigits(`${match?.[1] ?? ''}${match?.[2] ?? ''}`)
  const value = Number(text)

  if (!match || !Number.isFinite(value) || (value === 0 && significant > 0)) {
    return false
  }

  return significant <= 15 || String(value) === text
}

function significantDigits(digits: string) {
  return digits.replace(/^0+|0+$/g, '').length
}

// The browser has already rounded a served default this long, so it is left out and the job applies its own.
function exactDefault(value: unknown) {
  if (typeof value !== 'number') {
    return value
  }

  const rounded =
    (Number.isInteger(value) && !Number.isSafeInteger(value)) ||
    significantDigits(String(value).replace(/e.*$|[-.]/g, '')) > 15

  return rounded ? undefined : value
}

/** The value a form starts with: only what the schema gives a `default`, so nothing is invented. */
export function defaultValue(node: SchemaNode): unknown {
  if (node.default !== undefined) {
    return exactDefault(node.default)
  }

  if (node.kind !== 'object') {
    return undefined
  }

  // An optional object is not part of the request until the operator fills it, so its nested defaults stay out.
  const entries = node.properties
    .map(({ name, node: property, required }) => {
      const given = property.default !== undefined || (required && !property.nullable)

      return [name, given ? defaultValue(property) : undefined] as const
    })
    .filter(([, value]) => value !== undefined)

  return entries.length > 0 ? Object.fromEntries(entries) : undefined
}

/**
 * Whether the form can show `value` in full. A container of the wrong kind, a member the schema does not name, or a
 * choice it does not list has no field, so the text stays raw rather than being sent unseen.
 */
export function fitsForm(value: unknown, node: SchemaNode): boolean {
  if (value === undefined || value === null) {
    return true
  }

  switch (node.kind) {
    case 'object':
      return (
        isRecord(value) &&
        Object.entries(value).every(([name, entry]) => {
          const property = node.properties.find((candidate) => candidate.name === name)

          return property !== undefined && fitsForm(entry, property.node)
        })
      )
    case 'array':
      return Array.isArray(value) && value.every((entry) => fitsForm(entry, node.item))
    // Its own JSON text box shows any value, including text that does not parse yet.
    case 'map':
      return true
    case 'boolean':
      return typeof value === 'boolean'
    case 'choice':
      return node.options.some((option) => option.value === value)
    default:
      return typeof value !== 'object'
  }
}

/** A typed number such as `1.50` or `.5`. One that cannot be sent exactly stays text, which the check then refuses. */
function typedNumber(text: string, integer: boolean): number | string {
  const value = Number(text)

  if (!/\d/.test(text) || !sendsExactly(text)) {
    return text
  }

  return integer && !Number.isSafeInteger(value) ? text : value
}

/** What a field the form shows as empty, but the request cannot omit, sends. */
export function completeValue(value: unknown, node: SchemaNode, required: boolean): unknown {
  if (value === undefined) {
    if (!required) {
      return undefined
    }

    if (node.nullable) {
      return null
    }

    switch (node.kind) {
      // An unchecked box reads as false.
      case 'boolean':
        return false
      case 'object':
        return completeValue({}, node, true)
      case 'array':
        return []
      case 'map':
        return {}
      default:
        return undefined
    }
  }

  if (node.kind === 'object' && isRecord(value)) {
    const completed: Record<string, unknown> = { ...value }

    for (const property of node.properties) {
      const entry = completeValue(value[property.name], property.node, property.required)

      if (entry !== undefined) {
        completed[property.name] = entry
      }
    }

    return completed
  }

  if (node.kind === 'number' && typeof value === 'string') {
    return typedNumber(value, node.integer)
  }

  if (node.kind === 'array' && Array.isArray(value)) {
    return value.map((entry) => completeValue(entry, node.item, true))
  }

  return value
}

function problem(value: unknown, node: SchemaNode): string | undefined {
  switch (node.kind) {
    case 'string': {
      if (typeof value !== 'string') {
        return 'Enter text.'
      }

      if (node.minLength !== undefined && value.length < node.minLength) {
        return `Enter at least ${node.minLength} characters.`
      }

      if (node.maxLength !== undefined && value.length > node.maxLength) {
        return `Enter at most ${node.maxLength} characters.`
      }

      return node.pattern !== undefined && !matches(value, node.pattern) ? `Must match ${node.pattern}` : undefined
    }
    case 'number': {
      if (typeof value !== 'number' || (node.integer && !Number.isSafeInteger(value))) {
        return node.integer ? 'Enter a whole number.' : 'Enter a number.'
      }

      if (node.minimum !== undefined && value < node.minimum) {
        return `Enter ${node.minimum} or more.`
      }

      return node.maximum !== undefined && value > node.maximum ? `Enter ${node.maximum} or less.` : undefined
    }
    case 'boolean':
      return typeof value === 'boolean' ? undefined : 'Choose true or false.'
    case 'choice':
      return node.options.some((option) => option.value === value) ? undefined : 'Choose one of the listed values.'
    case 'array':
      if (!Array.isArray(value)) {
        return 'Enter a list.'
      }

      if (node.minItems !== undefined && value.length < node.minItems) {
        return `Add at least ${node.minItems}.`
      }

      return node.maxItems !== undefined && value.length > node.maxItems ? `Keep at most ${node.maxItems}.` : undefined
    default:
      return isRecord(value) ? undefined : 'Enter a JSON object.'
  }
}

// A pattern written for .NET may not be one JavaScript reads; the server stays the judge of it.
function matches(value: string, pattern: string) {
  try {
    return new RegExp(pattern, 'u').test(value)
  } catch {
    return true
  }
}

export function validateValue(value: unknown, node: SchemaNode, required: boolean, path = ''): FieldErrors {
  const errors: Record<string, string> = {}

  const visit = (entry: unknown, at: SchemaNode, isRequired: boolean, where: string) => {
    if (entry === undefined || (entry === null && !at.nullable)) {
      if (isRequired) {
        errors[where] = 'Required.'
      }

      return
    }

    if (entry === null) {
      return
    }

    const found = problem(entry, at)

    if (found) {
      errors[where] = found
    }

    if (at.kind === 'object' && isRecord(entry)) {
      for (const property of at.properties) {
        visit(entry[property.name], property.node, property.required, propertyPath(where, property.name))
      }
    }

    if (at.kind === 'array' && Array.isArray(entry)) {
      entry.forEach((item, index) => visit(item, at.item, true, `${where}[${index}]`))
    }
  }

  visit(value, node, required, path)

  return errors
}
