import { useDashboard } from '@headless/dashboard-sdk'
import {
  Actions,
  Button,
  DetailPanel,
  FieldGroup,
  LoadError,
  SegmentedControl,
  SelectField,
  Text,
  TextInputField,
} from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQuery } from '@headless/dashboard-sdk/query'
import { useState } from 'react'
import { SkippedFires } from '../cron-parts.tsx'
import { fetchPreview, fetchSchedulePolicies, type JobFunction, usableTimeZone } from '../cron.ts'
import { useFunctions, useStale } from '../parts.tsx'
import { ArgumentsFields, changeFunction, readRequest, type RequestDraft, type RequestErrors } from '../schema-form.tsx'

/** Every run condition a chain step can take, in the framework's words, and the `RunCondition` each sends. */
const runConditions = [
  { value: 'OnSuccess', label: 'On success' },
  { value: 'OnFailure', label: 'On failure' },
  { value: 'OnCancelled', label: 'On cancel' },
  { value: 'OnFailureOrCancelled', label: 'On failure or cancel' },
  { value: 'OnAnyCompletedStatus', label: 'Always' },
  { value: 'InProgress', label: 'Alongside it, once it starts' },
] as const

const kinds = [
  { value: 'single', label: 'Single job' },
  { value: 'chain', label: 'Chain' },
] as const

const staleReason = 'Live updates stopped. Refresh before adding.'

interface Step extends RequestDraft {
  key: number
  function: string
  runCondition: string
  children: Step[]
}

let nextKey = 1

function newStep(): Step {
  return { key: nextKey++, function: '', request: '', raw: false, runCondition: 'OnSuccess', children: [] }
}

function useFunctionOptions() {
  const registered = useFunctions().data ?? []

  return {
    options: registered.map((item) => ({ value: item.name, label: item.name })),
    named: (name: string): JobFunction | undefined => registered.find((item) => item.name === name),
  }
}

function useSchedulePolicyOptions() {
  const { api } = useDashboard()
  const policies = useQuery({
    queryKey: ['jobs', 'schedule-policies'],
    staleTime: 0,
    refetchOnMount: 'always',
    queryFn: () => fetchSchedulePolicies(api),
  })

  return {
    options: (policies.data ?? []).map((policy) => ({ value: policy.name, label: policy.name })),
    failed: policies.isError,
  }
}

/** What the server does with a due time the chosen policy excludes, in the words of `SchedulePolicyViolationAction`. */
const violationActions = [
  { value: 'Reject', label: 'Reject' },
  { value: 'MoveForward', label: 'Move forward' },
  { value: 'Skip', label: 'Skip' },
] as const

/**
 * Reads the retry delays field: seconds before each retry, separated by commas or spaces; empty sends none, so the
 * function's retry policy paces them.
 */
function parseRetryDelays(text: string): { value?: number[]; error?: string } {
  const parts = text.split(/[\s,]+/).filter(Boolean)

  if (parts.length === 0) {
    return {}
  }

  const value = parts.map(Number)

  return value.every((seconds) => Number.isFinite(seconds) && seconds >= 0)
    ? { value }
    : { error: 'Retry delays must be numbers of seconds, such as 0.5, 30, 300.' }
}

function submitError(caught: unknown) {
  return caught instanceof DashboardApiError ? caught.message : 'Could not create it. Try again.'
}

const chooseFunction = 'Choose a function.'

interface StepErrors {
  function?: string
  arguments?: RequestErrors
  /** A refusal of a step's field that the form has no input for. */
  other?: string
}

/**
 * Splits a refused chain's field errors between the steps their paths name, such as `children[1].request`. `rest` is
 * the first message no step and no field takes.
 */
function bindErrors(caught: unknown, root: Step, chain: boolean) {
  const steps: Record<number, StepErrors> = {}
  const fields: { scheduledAt?: string; timeZoneId?: string } = {}
  const paths = new Map<string, number>()
  let rest: string | undefined

  const walk = (step: Step, path: string) => {
    paths.set(path, step.key)

    if (chain) {
      step.children.forEach((child, index) => walk(child, `${path}children[${index}].`))
    }
  }
  walk(root, '')

  const refused = caught instanceof DashboardApiError ? Object.entries(caught.errors) : []

  for (const [name, messages] of refused) {
    const [, path = '', field = ''] = /^((?:children\[\d+\]\.)*)(\w+)$/.exec(name) ?? []
    const key = paths.get(path)
    const message = messages.join(' ')

    if (key !== undefined && field === 'function') {
      steps[key] = { ...steps[key], function: message }
    } else if (key !== undefined && field === 'request') {
      steps[key] = { ...steps[key], arguments: { request: message } }
    } else if (path === '' && (field === 'scheduledAt' || field === 'timeZoneId')) {
      fields[field] = message
    } else if (key !== undefined && path !== '') {
      steps[key] = { ...steps[key], other: message }
    } else {
      rest ??= message
    }
  }

  const bound = Object.keys(steps).length > 0 || Object.keys(fields).length > 0

  return { steps, fields, rest: rest ?? (bound ? undefined : submitError(caught)) }
}

/** Every step after the first, each with the step it runs after, parents before their children. */
function stepsAfter(step: Step): { step: Step; parent: Step }[] {
  return step.children.flatMap((child) => [{ step: child, parent: step }, ...stepsAfter(child)])
}

export interface CreateFormProps {
  /** The new object opens once the server created it. */
  onCreated: (id: string) => void
  onCancel: () => void
}

/**
 * Adds a time job, or a chain when `chain` is set: one form in the docked panel, its kind switched by `Single job |
 * Chain` without losing what was typed. A chain's later steps sit beside the first, each naming the step it runs
 * after and its run condition. A refused submit shows the server's message and keeps the form.
 */
export function TimeJobForm({
  chain,
  onChainChange,
  onCreated,
  onCancel,
}: CreateFormProps & { chain: boolean; onChainChange: (chain: boolean) => void }) {
  const { api } = useDashboard()
  const stale = useStale()
  const functions = useFunctionOptions()
  const policies = useSchedulePolicyOptions()
  const [schedulePolicyName, setSchedulePolicyName] = useState('')
  const [violationAction, setViolationAction] = useState('Reject')
  const [root, setRoot] = useState<Step>(newStep)
  const [scheduledAt, setScheduledAt] = useState('')
  const [timeZoneId, setTimeZoneId] = useState('')
  const [description, setDescription] = useState('')
  const [retries, setRetries] = useState('0')
  const [retryDelays, setRetryDelays] = useState('')
  const [retryDelaysError, setRetryDelaysError] = useState<string>()
  const [errors, setErrors] = useState<Readonly<Record<number, StepErrors>>>({})
  const [fieldErrors, setFieldErrors] = useState<{ scheduledAt?: string; timeZoneId?: string }>({})
  const [error, setError] = useState<string>()
  const [busy, setBusy] = useState(false)
  const title = chain ? 'Add chain' : 'Add time job'

  function update(key: number, change: (step: Step) => Step) {
    const walk = (step: Step): Step =>
      step.key === key ? change(step) : { ...step, children: step.children.map(walk) }
    setRoot((current) => walk(current))
  }

  function remove(key: number) {
    const walk = (step: Step): Step => ({
      ...step,
      children: step.children.filter((child) => child.key !== key).map(walk),
    })
    setRoot((current) => walk(current))
  }

  async function submit() {
    if (stale || busy) {
      return
    }

    const found: Record<number, StepErrors> = {}

    const body = (step: Step, isRoot: boolean): Record<string, unknown> => {
      const request = readRequest(functions.named(step.function), step)

      if (!step.function || request.errors) {
        found[step.key] = { function: step.function ? undefined : chooseFunction, arguments: request.errors }
      }

      // A single job keeps the steps typed for a chain, so switching back finds them, but never sends them.
      const children = chain ? step.children : []

      return {
        function: step.function,
        ...(request.value !== undefined ? { request: request.value } : {}),
        ...(isRoot ? {} : { runCondition: step.runCondition }),
        ...(children.length > 0 ? { children: children.map((child) => body(child, false)) } : {}),
      }
    }

    const tree = body(root, true)
    const delays = parseRetryDelays(retryDelays)
    setErrors(found)
    setFieldErrors({})
    setRetryDelaysError(delays.error)
    setError(undefined)

    if (Object.keys(found).length > 0 || delays.error) {
      return
    }

    setBusy(true)

    try {
      const created = await api.request<{ id: string }>({
        method: 'POST',
        path: 'jobs/time-jobs',
        body: {
          ...tree,
          ...(scheduledAt ? { scheduledAt } : {}),
          ...(timeZoneId ? { timeZoneId } : {}),
          ...(description ? { description } : {}),
          ...(schedulePolicyName ? { schedulePolicyName, violationAction } : {}),
          retries: Number(retries) || 0,
          ...(delays.value ? { retryDelaySeconds: delays.value } : {}),
        },
      })
      onCreated(created.id)
    } catch (caught) {
      const refused = bindErrors(caught, root, chain)
      setErrors(refused.steps)
      setFieldErrors(refused.fields)
      setError(refused.rest)
    } finally {
      setBusy(false)
    }
  }

  // Errors are named by field path, which another function or a removed list item no longer matches.
  const clearArgumentErrors = (key: number) =>
    setErrors((current) => ({ ...current, [key]: { ...current[key], arguments: undefined } }))

  const stepFields = (step: Step) => (
    <>
      <SelectField
        label="Function"
        isRequired
        value={step.function}
        onChange={(value) => {
          clearArgumentErrors(step.key)
          update(step.key, (current) => ({
            ...current,
            ...changeFunction(functions.named(current.function), functions.named(value), current),
            function: value,
          }))
        }}
        options={functions.options}
        error={errors[step.key]?.function}
      />
      <ArgumentsFields
        key={step.function}
        item={functions.named(step.function)}
        draft={step}
        onChange={(draft) => {
          clearArgumentErrors(step.key)
          update(step.key, (current) => ({ ...current, ...draft }))
        }}
        errors={errors[step.key]?.arguments}
      />
      {errors[step.key]?.other ? (
        <Text as="p" tone="error" role="alert">
          {errors[step.key]?.other}
        </Text>
      ) : null}
    </>
  )

  return (
    <DetailPanel
      label={title}
      name={title}
      actions={
        <>
          <SegmentedControl
            label="Kind"
            options={kinds}
            value={chain ? 'chain' : 'single'}
            onChange={(value) => onChainChange(value === 'chain')}
          />
          <Button
            variant="primary"
            isPending={busy}
            disabledReason={stale ? staleReason : null}
            onPress={() => void submit()}
          >
            {chain ? 'Create chain' : 'Create job'}
          </Button>
          <Button variant="ghost" onPress={onCancel}>
            Cancel
          </Button>
        </>
      }
    >
      <form
        aria-label={chain ? 'First step' : 'Time job'}
        onSubmit={(event) => {
          event.preventDefault()
          void submit()
        }}
      >
        <FieldGroup>{stepFields(root)}</FieldGroup>
        <TextInputField label="Description" value={description} onChange={setDescription} />
        <TextInputField
          label={`Runs at, ${timeZoneId || 'scheduler zone'}`}
          description="A wall-clock time such as 2026-11-06T14:30. Blank runs it now."
          width="medium"
          value={scheduledAt}
          onChange={setScheduledAt}
          error={fieldErrors.scheduledAt}
        />
        <TextInputField
          label="Time zone"
          description="An IANA zone. Blank uses the scheduler's zone."
          width="medium"
          value={timeZoneId}
          onChange={setTimeZoneId}
          error={fieldErrors.timeZoneId}
        />
        <SelectField
          label="Schedule policy"
          description={policies.failed ? 'Could not load the schedule policies.' : undefined}
          width="medium"
          value={schedulePolicyName}
          onChange={setSchedulePolicyName}
          options={policies.options}
        />
        {schedulePolicyName ? (
          <SelectField
            label="When outside policy"
            isRequired
            width="medium"
            value={violationAction}
            onChange={setViolationAction}
            options={violationActions}
          />
        ) : null}
        <TextInputField label="Retries" inputMode="numeric" width="short" value={retries} onChange={setRetries} />
        <TextInputField
          label="Retry delays (seconds)"
          width="medium"
          description="The wait before each retry, such as 30, 60, 300; the last repeats. Blank uses the function's retry policy."
          value={retryDelays}
          onChange={setRetryDelays}
          error={retryDelaysError}
        />
        {error ? (
          <Text as="p" tone="error" role="alert">
            {error}
          </Text>
        ) : null}
      </form>
      {chain ? (
        <section aria-label="Steps after the first">
          <Text as="h3" tone="label">
            Runs after it
          </Text>
          {stepsAfter(root).map(({ step, parent }) => (
            <FieldGroup key={step.key}>
              <Text
                as="p"
                tone="faint"
              >{`After ${parent === root ? 'the first step' : parent.function || 'the step above'}`}</Text>
              {stepFields(step)}
              <SelectField
                label="Runs"
                isRequired
                value={step.runCondition}
                onChange={(value) => update(step.key, (current) => ({ ...current, runCondition: value }))}
                options={runConditions}
              />
              <Actions>
                <Button
                  onPress={() =>
                    update(step.key, (current) => ({ ...current, children: [...current.children, newStep()] }))
                  }
                >
                  Add step after this
                </Button>
                <Button variant="ghost" onPress={() => remove(step.key)}>
                  Remove step
                </Button>
              </Actions>
            </FieldGroup>
          ))}
          <span>
            <Button
              onPress={() =>
                update(root.key, (current) => ({ ...current, children: [...current.children, newStep()] }))
              }
            >
              Add step
            </Button>
          </span>
        </section>
      ) : null}
    </DetailPanel>
  )
}

export function CronJobForm({ onCreated, onCancel }: CreateFormProps) {
  const { api } = useDashboard()
  const format = useFormat()
  const stale = useStale()
  const functions = useFunctionOptions()
  const policies = useSchedulePolicyOptions()
  const [schedulePolicyName, setSchedulePolicyName] = useState('')
  const [fn, setFunction] = useState('')
  const [expression, setExpression] = useState('')
  const [timeZoneId, setTimeZoneId] = useState('')
  const [draft, setDraft] = useState<RequestDraft>({ request: '', raw: false })
  const [description, setDescription] = useState('')
  const [retries, setRetries] = useState('0')
  const [retryDelays, setRetryDelays] = useState('')
  const [retryDelaysError, setRetryDelaysError] = useState<string>()
  const [fieldErrors, setFieldErrors] = useState<{
    function?: string
    arguments?: RequestErrors
    timeZoneId?: string
  }>({})
  const [error, setError] = useState<string>()
  const [busy, setBusy] = useState(false)
  const preview = useQuery({
    queryKey: ['jobs', 'cron-preview', expression, timeZoneId, schedulePolicyName],
    queryFn: () => fetchPreview(api, expression, timeZoneId, schedulePolicyName),
    enabled: expression.trim() !== '',
    staleTime: 0,
  })

  async function submit() {
    if (stale || busy) {
      return
    }

    const request = readRequest(functions.named(fn), draft)
    const delays = parseRetryDelays(retryDelays)
    const found = { function: fn ? undefined : chooseFunction, arguments: request.errors }
    setFieldErrors(found)
    setRetryDelaysError(delays.error)
    setError(undefined)

    if (found.function || found.arguments || delays.error) {
      return
    }

    setBusy(true)

    try {
      const created = await api.request<{ id: string }>({
        method: 'POST',
        path: 'jobs/cron-jobs',
        body: {
          function: fn,
          expression,
          ...(timeZoneId ? { timeZoneId } : {}),
          ...(schedulePolicyName ? { schedulePolicyName } : {}),
          ...(request.value !== undefined ? { request: request.value } : {}),
          ...(description ? { description } : {}),
          retries: Number(retries) || 0,
          ...(delays.value ? { retryDelaySeconds: delays.value } : {}),
        },
      })
      onCreated(created.id)
    } catch (caught) {
      const step = { ...newStep(), function: fn, ...draft }
      const refused = bindErrors(caught, step, false)
      setFieldErrors({ ...refused.steps[step.key], timeZoneId: refused.fields.timeZoneId })
      setError(refused.rest)
    } finally {
      setBusy(false)
    }
  }

  const answer = preview.data
  const previewZone = usableTimeZone(answer?.timeZoneId)

  return (
    <DetailPanel
      label="Add recurring job"
      name="Add recurring job"
      actions={
        <>
          <Button
            variant="primary"
            isPending={busy}
            disabledReason={stale ? staleReason : null}
            onPress={() => void submit()}
          >
            Create recurring job
          </Button>
          <Button variant="ghost" onPress={onCancel}>
            Cancel
          </Button>
        </>
      }
    >
      <form
        aria-label="Recurring job"
        onSubmit={(event) => {
          event.preventDefault()
          void submit()
        }}
      >
        <SelectField
          label="Function"
          isRequired
          value={fn}
          onChange={(value) => {
            setFieldErrors((current) => ({ ...current, arguments: undefined }))
            setDraft(changeFunction(functions.named(fn), functions.named(value), draft))
            setFunction(value)
          }}
          options={functions.options}
          error={fieldErrors.function}
        />
        <TextInputField label="Description" value={description} onChange={setDescription} />
        <TextInputField
          label="Expression"
          isRequired
          width="medium"
          value={expression}
          onChange={setExpression}
          error={answer?.validationMessage}
        />
        <TextInputField
          label="Time zone"
          description="An IANA zone. Blank uses the scheduler's zone."
          width="medium"
          value={timeZoneId}
          onChange={setTimeZoneId}
          error={fieldErrors.timeZoneId}
        />
        <SelectField
          label="Schedule policy"
          description={policies.failed ? 'Could not load the schedule policies.' : undefined}
          width="medium"
          value={schedulePolicyName}
          onChange={setSchedulePolicyName}
          options={policies.options}
        />
        <ArgumentsFields
          key={fn}
          item={functions.named(fn)}
          draft={draft}
          onChange={(next) => {
            setFieldErrors((current) => ({ ...current, arguments: undefined }))
            setDraft(next)
          }}
          errors={fieldErrors.arguments}
        />
        <TextInputField label="Retries" inputMode="numeric" width="short" value={retries} onChange={setRetries} />
        <TextInputField
          label="Retry delays (seconds)"
          description="The wait before each retry, such as 30, 60, 300; the last repeats. Blank uses the function's retry policy."
          width="medium"
          value={retryDelays}
          onChange={setRetryDelays}
          error={retryDelaysError}
        />
        {error ? (
          <Text as="p" tone="error" role="alert">
            {error}
          </Text>
        ) : null}
      </form>
      <section aria-label="Schedule preview">
        <Text as="h3" tone="label">
          {!preview.isError && answer && !answer.validationMessage
            ? `Next fires, ${answer.timeZoneId}`
            : 'Schedule preview'}
        </Text>
        {preview.isError ? (
          <LoadError message={preview.error.message} onRetry={() => void preview.refetch()} />
        ) : answer && !answer.validationMessage ? (
          <>
            <p>{answer.reading}</p>
            <ol aria-label={`Next fires, ${answer.timeZoneId}`}>
              {answer.nextFires.map((fire) => (
                <li key={fire}>{previewZone ? format.zonedTime(fire, previewZone) : format.exactTime(fire)}</li>
              ))}
            </ol>
            <SkippedFires skipped={answer.skipped} zone={previewZone} />
          </>
        ) : (
          <Text as="p" tone="hint">
            Type an expression to see how the server reads it and when it fires next.
          </Text>
        )}
      </section>
    </DetailPanel>
  )
}
