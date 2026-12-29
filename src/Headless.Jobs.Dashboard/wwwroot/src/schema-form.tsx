import {
  Actions,
  Button,
  CheckboxField,
  FieldGroup,
  SegmentedControl,
  SelectField,
  Text,
  TextInputField,
} from '@headless/dashboard-sdk/components'
import { isRecord } from '@headless/dashboard-sdk/data'
import { useState } from 'react'
import type { JobFunction } from './cron.ts'
import {
  completeValue,
  defaultValue,
  type FieldErrors,
  fitsForm,
  propertyPath,
  readSchema,
  type SchemaNode,
  sendsExactly,
  validateValue,
} from './schema.ts'

const modes = [
  { value: 'form', label: 'Form' },
  { value: 'raw', label: 'Raw JSON' },
] as const

/** The arguments of one job as typed: the JSON text is the only copy, and the form reads and writes it. */
export interface RequestDraft {
  request: string
  /** The operator chose to type JSON although a form can be drawn. */
  raw: boolean
}

export interface RequestErrors {
  /** A refusal of the arguments as a whole, from the server or from parsing them. */
  request?: string
  fields?: FieldErrors
}

/** A function with no request type takes no arguments. Before a function is chosen, JSON can be typed. */
function takesNoRequest(item: JobFunction | undefined) {
  return item !== undefined && !item.requestType
}

/** Reads the arguments text: empty sends none, anything else must be JSON, which the server checks against the type. */
function parseRequest(text: string): { value?: unknown; error?: string } {
  if (!text.trim()) {
    return {}
  }

  let value: unknown

  try {
    value = JSON.parse(text)
  } catch {
    return { error: 'Arguments must be JSON, such as {"invoiceId": 42}.' }
  }

  // Parsing rounds such a number without saying so, and the job would act on a different one.
  // Strings are matched too, so that digits inside one are not read as a number.
  const rounded = (text.match(/"(?:\\.|[^"\\])*"|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g) ?? []).find(
    (token) => !token.startsWith('"') && !sendsExactly(token),
  )

  return rounded ? { error: `${rounded} cannot be sent exactly.` } : { value }
}

/** The schema to draw a form from, when the typed text can be shown in it. */
function formSchema(item: JobFunction | undefined, draft: RequestDraft) {
  const schema = readSchema(item?.requestSchema)
  const parsed = parseRequest(draft.request)

  return schema && !draft.raw && !parsed.error && fitsForm(parsed.value, schema)
    ? { schema, value: parsed.value }
    : undefined
}

/** What a submit sends as `request`, or why it cannot. */
export function readRequest(
  item: JobFunction | undefined,
  draft: RequestDraft,
): { value?: unknown; errors?: RequestErrors } {
  if (takesNoRequest(item)) {
    return {}
  }

  const form = formSchema(item, draft)

  if (!form) {
    const parsed = parseRequest(draft.request)

    return parsed.error ? { errors: { request: parsed.error } } : { value: parsed.value }
  }

  const value = completeValue(form.value, form.schema, form.schema.kind === 'object')
  const fields = validateValue(value, form.schema, false)

  return Object.keys(fields).length > 0 ? { errors: { fields } } : { value }
}

/**
 * The arguments to keep when the function changes: a form's values belong to the old function's fields, so they give
 * way to the new function's defaults, while typed JSON stays.
 */
export function changeFunction(
  previous: JobFunction | undefined,
  next: JobFunction | undefined,
  draft: RequestDraft,
): RequestDraft {
  const kept = formSchema(previous, draft) ? '' : draft.request
  const schema = readSchema(next?.requestSchema)
  const defaults = schema ? defaultValue(schema) : undefined

  return {
    request: kept || (defaults === undefined ? '' : JSON.stringify(defaults, null, 2)),
    raw: kept !== '' && draft.raw,
  }
}

interface ArgumentsFieldsProps {
  item: JobFunction | undefined
  draft: RequestDraft
  onChange: (draft: RequestDraft) => void
  errors?: RequestErrors
}

/**
 * The arguments of the chosen function: typed fields drawn from its schema, or a JSON text area when it has none the
 * form can draw. Nothing shows for a function that takes no arguments.
 */
export function ArgumentsFields({ item, draft, onChange, errors }: ArgumentsFieldsProps) {
  const [switchError, setSwitchError] = useState<string>()

  if (takesNoRequest(item)) {
    return null
  }

  const schema = readSchema(item?.requestSchema)
  const form = formSchema(item, draft)
  const example = item?.requestExample

  function choose(mode: 'form' | 'raw') {
    setSwitchError(undefined)

    if (mode === 'raw' || !schema) {
      onChange({ ...draft, raw: true })

      return
    }

    const parsed = parseRequest(draft.request)

    if (parsed.error) {
      setSwitchError(parsed.error)
    } else if (!fitsForm(parsed.value, schema)) {
      setSwitchError('This JSON holds values the form cannot show. Keep editing it as JSON.')
    } else {
      onChange({ ...draft, raw: false })
    }
  }

  return (
    <FieldGroup>
      {schema || example !== undefined ? (
        <Actions>
          {schema ? (
            <SegmentedControl label="Arguments as" options={modes} value={form ? 'form' : 'raw'} onChange={choose} />
          ) : null}
          {example !== undefined ? (
            <Button
              variant="ghost"
              onPress={() => {
                setSwitchError(undefined)
                onChange({ ...draft, request: JSON.stringify(example, null, 2) })
              }}
            >
              Fill example
            </Button>
          ) : null}
        </Actions>
      ) : null}
      {switchError ? (
        <Text as="p" tone="error" role="alert">
          {switchError}
        </Text>
      ) : null}
      {form ? (
        <>
          <SchemaField
            node={form.schema}
            path=""
            value={form.value}
            required={false}
            errors={errors?.fields ?? {}}
            onChange={(value) =>
              onChange({ ...draft, request: value === undefined ? '' : JSON.stringify(value, null, 2) })
            }
          />
          {errors?.request ? (
            <Text as="p" tone="error" role="alert">
              {errors.request}
            </Text>
          ) : null}
        </>
      ) : (
        <TextInputField
          label="Arguments (JSON)"
          multiline
          code
          description="The server checks them against the function's argument type."
          value={draft.request}
          onChange={(request) => {
            setSwitchError(undefined)
            // Typing here is choosing raw JSON: the box must not turn into fields under the caret.
            onChange({ ...draft, request, raw: true })
          }}
          error={errors?.request}
        />
      )}
    </FieldGroup>
  )
}

interface SchemaFieldProps {
  node: SchemaNode
  path: string
  value: unknown
  required: boolean
  errors: FieldErrors
  /** `undefined` leaves the field out of the request. */
  onChange: (value: unknown) => void
}

function hint(node: Extract<SchemaNode, { kind: 'string' }>) {
  if (node.contentEncoding === 'base64') {
    return 'Base64 bytes.'
  }

  switch (node.format) {
    case 'date-time':
      return 'Such as 2026-11-06T14:30:00Z.'
    case 'date':
      return 'Such as 2026-11-06.'
    case 'time':
      return 'Such as 14:30:00.'
    case 'uuid':
      return 'A UUID.'
    default:
      return undefined
  }
}

// A number is kept as typed until it reads back the same, so `1.` can become `1.5`.
function numberValue(text: string) {
  if (text === '') {
    return undefined
  }

  const value = Number(text)

  return Number.isFinite(value) && String(value) === text ? value : text
}

function text(value: unknown) {
  return typeof value === 'string' ? value : typeof value === 'number' ? String(value) : ''
}

/** What a list item the form shows as empty holds, since a list keeps the item's place. */
function emptyItem(node: SchemaNode): unknown {
  switch (node.kind) {
    case 'string':
      return ''
    case 'boolean':
      return false
    case 'object':
    case 'map':
      return {}
    case 'array':
      return []
    default:
      return null
  }
}

/** One field of the schema, labelled by its path so the request's JSON and its errors read the same. */
function SchemaField({ node, path, value, required, errors, onChange }: SchemaFieldProps) {
  const label = path || 'value'
  const error = errors[path]

  switch (node.kind) {
    case 'object': {
      const record = isRecord(value) ? value : {}

      return (
        <FieldGroup>
          {path ? (
            <Text as="p" tone="label">
              {path}
            </Text>
          ) : null}
          {error ? (
            <Text as="p" tone="error" role="alert">
              {error}
            </Text>
          ) : null}
          {node.properties.map((property) => (
            <SchemaField
              key={property.name}
              node={property.node}
              path={propertyPath(path, property.name)}
              value={record[property.name]}
              required={property.required}
              errors={errors}
              onChange={(entry) => {
                const next = Object.fromEntries(Object.entries(record).filter(([name]) => name !== property.name))

                if (entry !== undefined) {
                  next[property.name] = entry
                }

                // An object left empty was not filled in, unless the request needs it.
                onChange(path && !required && Object.keys(next).length === 0 ? undefined : next)
              }}
            />
          ))}
        </FieldGroup>
      )
    }
    case 'array': {
      const items = Array.isArray(value) ? value : []

      return (
        <FieldGroup>
          <Text as="p" tone="label">
            {label}
          </Text>
          {error ? (
            <Text as="p" tone="error" role="alert">
              {error}
            </Text>
          ) : null}
          {items.map((item, index) => (
            // The list has no identity beyond position: every field reads its value from the request at that index.
            <FieldGroup key={index}>
              <SchemaField
                node={node.item}
                path={`${path}[${index}]`}
                value={item}
                required
                errors={errors}
                onChange={(entry) =>
                  onChange(items.map((current, at) => (at === index ? (entry ?? emptyItem(node.item)) : current)))
                }
              />
              <Actions>
                <Button variant="ghost" onPress={() => onChange(items.filter((_, at) => at !== index))}>
                  {`Remove ${label}[${index}]`}
                </Button>
              </Actions>
            </FieldGroup>
          ))}
          <Actions>
            <Button
              onPress={() => onChange([...items, defaultValue(node.item) ?? emptyItem(node.item)])}
            >{`Add to ${label}`}</Button>
          </Actions>
        </FieldGroup>
      )
    }
    case 'map':
      return <MapField label={label} value={value} error={error} onChange={onChange} />
    case 'boolean':
      // A box cannot show "not set", and sending nothing lets a default declared in code apply.
      return required && !node.nullable ? (
        <CheckboxField label={label} value={value === true} onChange={onChange} error={error} />
      ) : (
        <SelectField
          label={label}
          value={typeof value === 'boolean' ? String(value) : ''}
          emptyLabel="Not set"
          options={[
            { value: 'true', label: 'True' },
            { value: 'false', label: 'False' },
          ]}
          onChange={(chosen) => onChange(chosen === '' ? undefined : chosen === 'true')}
          error={error}
        />
      )
    case 'choice':
      return (
        <SelectField
          label={label}
          isRequired={required}
          value={text(value)}
          options={node.options.map((option) => ({ value: String(option.value), label: option.label }))}
          onChange={(chosen) => onChange(node.options.find((option) => String(option.value) === chosen)?.value)}
          error={error}
        />
      )
    case 'number':
      return (
        <TextInputField
          label={label}
          isRequired={required}
          inputMode="decimal"
          width="medium"
          value={text(value)}
          onChange={(typed) => onChange(numberValue(typed))}
          error={error}
        />
      )
    case 'string':
      return (
        <TextInputField
          label={label}
          isRequired={required}
          description={hint(node)}
          value={text(value)}
          onChange={(typed) => onChange(typed === '' ? undefined : typed)}
          error={error}
        />
      )
  }
}

/** Unparsed text stays a string in the request, which the check for an object then refuses at submit. */
function mapValue(text: string) {
  const parsed = parseRequest(text)

  return parsed.error ? text : parsed.value
}

/** A dictionary's keys are the operator's to name, so it is typed as JSON and kept as text while it does not parse. */
function MapField({
  label,
  value,
  error,
  onChange,
}: {
  label: string
  value: unknown
  error?: string
  onChange: (value: unknown) => void
}) {
  const [typed, setTyped] = useState<string>()
  // The typed text shows only while the request still holds what it says: a filled example or a removed list item
  // changes the value underneath it.
  const current = typed !== undefined && JSON.stringify(mapValue(typed)) === JSON.stringify(value)
  const served = typeof value === 'string' ? value : JSON.stringify(value)
  const shown = current ? typed : value === undefined || value === null ? '' : served

  return (
    <TextInputField
      label={label}
      multiline
      code
      description="A JSON object."
      value={shown}
      onChange={(next) => {
        setTyped(next)
        onChange(mapValue(next))
      }}
      error={error}
    />
  )
}
