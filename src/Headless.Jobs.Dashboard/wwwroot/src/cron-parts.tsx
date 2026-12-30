import { useDashboard, useModule } from '@headless/dashboard-sdk'
import { CommandAction, createCommandsApi, type RowResult, useAllowedActions } from '@headless/dashboard-sdk/commands'
import {
  Button,
  DetailPanel,
  EmptyState,
  FieldGrid,
  Fields,
  GridField,
  HistoryList,
  LoadError,
  Mono,
  Skeleton,
  Text,
  Timestamp,
  Banner,
} from '@headless/dashboard-sdk/components'
import { listKey, useDashboardKeysetList, useDashboardObject } from '@headless/dashboard-sdk/data'
import { DeleteIcon, PauseIcon, PlayIcon, RecurringIcon, ResumeIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQuery } from '@headless/dashboard-sdk/query'
import { Link } from '@headless/dashboard-sdk/router'
import { useStreamEvent } from '@headless/dashboard-sdk/stream'
import { useEffect, useState } from 'react'
import { cronJobsTopic, cronStatusMark, fetchCronJob, fetchPreview, usableTimeZone, type CronJob } from './cron.ts'
import { useRunsPerDay } from './insight.tsx'
import {
  firstLine,
  RunProgress,
  StartedWorkflow,
  useRefetchOnMount,
  useRunRemovals,
  useRunsReread,
  useWorkflowsReread,
} from './parts.tsx'
import {
  fetchRuns,
  readRunProjection,
  runStatusMark,
  runsTopic,
  statusLabel,
  useJobsCommands,
  viewOnlyReason,
  type Run,
} from './runs.ts'

const hour = 3_600_000

/** The zone a cron job fires in: its own, or the scheduler's as the server names it. */
export function useCronZone(cronJob: Pick<CronJob, 'expression' | 'timeZoneId'>) {
  const { api } = useDashboard()
  const preview = useQuery({
    queryKey: ['jobs', 'cron-preview', cronJob.expression, cronJob.timeZoneId],
    queryFn: () => fetchPreview(api, cronJob.expression, cronJob.timeZoneId),
    enabled: cronJob.timeZoneId === '',
  })

  return cronJob.timeZoneId || preview.data?.timeZoneId
}

/**
 * One cron job with its next fires. The list row carries no fires, and a live change carries none either, so the
 * cron job is read again on mount, when `id` changes, and whenever its change arrives.
 */
export function useCronJob(id: string) {
  const { api } = useDashboard()
  const cronJob = useDashboardObject({ topic: cronJobsTopic, id, fetch: () => fetchCronJob(api, id) })
  const { refetch } = cronJob

  useRefetchOnMount(refetch, id)

  useStreamEvent('change', (change) => {
    if (change.topic === cronJobsTopic && change.id === id) {
      void refetch()
    }
  })

  return cronJob
}

/** `value` once it has stayed the same for `delayMs`, so a preview asks the server once per pause in typing. */
function useSettled(value: string, delayMs = 250) {
  const [settled, setSettled] = useState(value)

  useEffect(() => {
    const timer = setTimeout(() => setSettled(value), delayMs)

    return () => clearTimeout(timer)
  }, [value, delayMs])

  return settled
}

/** The next fires the server computed, in the zone the cron job fires in; `fires` is unset while they load. */
export function NextFires({
  fires,
  zone,
  paused,
  failed,
}: {
  fires: readonly string[] | undefined
  zone: string | undefined
  paused: boolean
  failed?: boolean
}) {
  const format = useFormat()
  const label = `Next fires, ${zone ?? 'scheduler zone'}`
  const displayZone = usableTimeZone(zone)

  if (!fires && !paused && !failed) {
    return <Skeleton label="Loading the next fires" rows={5} shape="lines" />
  }

  return (
    <Fields label="Next fires">
      <Text as="h3" tone="label">
        {label}
      </Text>
      {paused ? (
        <Text as="p" tone="hint" role="status">
          No fires scheduled. Resume the cron job to schedule its next fires.
        </Text>
      ) : !fires ? (
        <Text as="p" tone="hint">
          The next fires could not be read.
        </Text>
      ) : !fires.length ? (
        <Text as="p" tone="hint" role="status">
          No fires scheduled.
        </Text>
      ) : (
        <ol aria-label={label}>
          {fires.map((fire) => (
            <li key={fire}>
              <time dateTime={fire}>
                <Mono>{displayZone ? format.zonedTime(fire, displayZone) : format.exactTime(fire)}</Mono>
              </time>
            </li>
          ))}
        </ol>
      )}
    </Fields>
  )
}

/**
 * A cron job's fields. The expression and zone are editable in place: while the operator types, the server's plain
 * reading and next five fires show below; `Enter` or blur commits through `Edit schedule` only when the server reads
 * the expression as valid, and its message shows inline when it does not. A cron job defined in code keeps both
 * read-only, and so does every field the server offers no command to change.
 */
export function CronFields({ cronJob }: { cronJob: CronJob }) {
  const { api } = useDashboard()
  const module = useModule()
  const format = useFormat()
  const { editCron } = useJobsCommands()
  const zone = useCronZone(cronJob)
  const [draft, setDraft] = useState<{ field: 'expression' | 'timeZoneId'; value: string } | null>(null)
  const policy = cronJob.schedulePolicyName ?? ''
  const [seen, setSeen] = useState({
    id: cronJob.id,
    expression: cronJob.expression,
    timeZoneId: cronJob.timeZoneId,
  })

  if (seen.id !== cronJob.id || seen.expression !== cronJob.expression || seen.timeZoneId !== cronJob.timeZoneId) {
    setSeen({ id: cronJob.id, expression: cronJob.expression, timeZoneId: cronJob.timeZoneId })
    setDraft(null)
  }

  const draftExpression = draft?.field === 'expression' ? draft.value : cronJob.expression
  const draftZone = draft?.field === 'timeZoneId' ? draft.value : cronJob.timeZoneId
  const typed = useSettled(draft ? `${draftExpression}\n${draftZone}` : '')
  const [typedExpression = '', typedZone = ''] = typed.split('\n')
  const preview = useQuery({
    queryKey: ['jobs', 'cron-preview', typedExpression, typedZone, policy],
    queryFn: () => fetchPreview(api, typedExpression, typedZone, policy),
    enabled: typedExpression.trim() !== '',
    staleTime: 0,
  })
  const locked = cronJob.definedInCode
    ? 'Defined in code'
    : !module.canOperate || (editCron && !editCron.canRun)
      ? (editCron?.disabledReason ?? viewOnlyReason)
      : null

  async function commitPolicy(schedulePolicyName: string) {
    const latest = await fetchCronJob(api, cronJob.id)
    const [row] = await createCommandsApi(api, module.id).run(`${module.id}.edit-cron`, {
      ids: [cronJob.id],
      arguments: {
        expression: latest.expression,
        ...(latest.timeZoneId ? { timeZoneId: latest.timeZoneId } : {}),
        schedulePolicyName,
      },
    })

    if (row && row.outcome !== 'done') {
      throw new Error(row.reason ?? 'The server did not change the schedule.')
    }
  }

  async function commit(field: 'expression' | 'timeZoneId', value: string) {
    // `jobs.edit-cron` sends both fields, and the rendered cron job can lag behind a prior edit or another operator's
    // change; read the server's current schedule first so the untouched field keeps its latest value.
    const latest = await fetchCronJob(api, cronJob.id)
    const expression = field === 'expression' ? value : latest.expression
    const timeZoneId = field === 'timeZoneId' ? value : latest.timeZoneId
    const checked = await fetchPreview(api, expression, timeZoneId, latest.schedulePolicyName)

    if (checked.validationMessage) {
      throw new Error(checked.validationMessage)
    }

    const [row] = await createCommandsApi(api, module.id).run(`${module.id}.edit-cron`, {
      ids: [cronJob.id],
      arguments: { expression, ...(timeZoneId ? { timeZoneId } : {}) },
    })

    if (row && row.outcome !== 'done') {
      throw new Error(row.reason ?? 'The server did not change the schedule.')
    }

    setDraft(null)
  }

  const shown = preview.data
  const previewZone = usableTimeZone(shown?.timeZoneId)
  const draftPreview =
    draft && preview.isError ? (
      <span>{preview.error.message}</span>
    ) : draft && shown ? (
      shown.validationMessage ? (
        <span>{shown.validationMessage}</span>
      ) : (
        <span>
          {shown.reading}
          <ol aria-label={`Next fires, ${shown.timeZoneId}`}>
            {shown.nextFires.map((fire) => (
              <li key={fire}>
                <Mono>{previewZone ? format.zonedTime(fire, previewZone) : format.exactTime(fire)}</Mono>
              </li>
            ))}
          </ol>
          <SkippedFires skipped={shown.skipped} zone={previewZone} />
        </span>
      )
    ) : undefined

  return (
    <>
      <FieldGrid label="Job" columns={2}>
        <GridField label="Function">
          <Link to={`/jobs/functions/${encodeURIComponent(cronJob.function)}`}>
            <Mono>{cronJob.function}</Mono>
          </Link>
        </GridField>
        <GridField label="Description">{cronJob.description || 'None'}</GridField>
        <GridField label="Overlap">{cronJob.onOverlap === 'Skip' ? 'Skip while running' : 'Allow'}</GridField>
        <GridField label="Retries">{format.number(cronJob.retries)}</GridField>
        {cronJob.culture ? (
          <GridField label="Culture">
            <Mono>{cronJob.culture}</Mono>
          </GridField>
        ) : null}
        {cronJob.uiCulture ? (
          <GridField label="UI culture">
            <Mono>{cronJob.uiCulture}</Mono>
          </GridField>
        ) : null}
      </FieldGrid>
      <FieldGrid label="Schedule" columns={2}>
        {locked ? (
          <>
            <GridField label="Expression" action={<Text tone="hint">{locked}</Text>}>
              <Mono>{cronJob.expression}</Mono>
            </GridField>
            <GridField label="Time zone">
              {cronJob.timeZoneId || `${zone ?? 'Scheduler zone'} (scheduler zone)`}
            </GridField>
            <GridField label="Schedule policy" span={2}>
              <PolicyLink name={cronJob.schedulePolicyName} />
            </GridField>
          </>
        ) : (
          <>
            <GridField
              label="Expression"
              edit={{
                value: cronJob.expression,
                onDraftChange: (expression) => setDraft({ field: 'expression', value: expression }),
                preview: draftPreview,
                onCommit: (expression) => commit('expression', expression),
              }}
            />
            <GridField
              label="Time zone"
              edit={{
                // A cron job with no zone of its own fires in the scheduler's, so the field shows that one, not a blank.
                value: cronJob.timeZoneId || zone || '',
                onDraftChange: (timeZoneId) => setDraft({ field: 'timeZoneId', value: timeZoneId }),
                onCommit: (timeZoneId) => commit('timeZoneId', timeZoneId),
              }}
            />
            <GridField
              label="Schedule policy"
              span={2}
              action={cronJob.schedulePolicyName ? <PolicyLink name={cronJob.schedulePolicyName} /> : undefined}
              edit={{ value: policy, onCommit: commitPolicy }}
            />
          </>
        )}
        <GridField label="Reads" span={2}>
          {cronJob.reading ?? cronJob.validationMessage ?? ''}
        </GridField>
        <GridField label="Next due" span={2}>
          {cronJob.isPaused ? 'Paused' : <Timestamp value={cronJob.nextDueAt} zone={usableTimeZone(zone)} scheduled />}
        </GridField>
      </FieldGrid>
    </>
  )
}

/** What a done delete says: the server's count of the stored occurrences that went with the cron job. */
export function deletedText(outcome: string) {
  return outcome ? `Deleted: ${outcome}` : 'Deleted'
}

/** How many occurrences the store holds for a cron job, which a delete removes with it: one row read for its count. */
function useStoredOccurrences(cronJobId: string, enabled: boolean) {
  const { api } = useDashboard()
  const answer = useQuery({
    queryKey: ['jobs', 'stored-occurrences', cronJobId],
    queryFn: async () => {
      const page = await api.request<{ count: number; countCapped: boolean }>({
        method: 'GET',
        path: 'jobs/runs',
        query: { cronJobId, limit: '1' },
      })

      return { value: page.count, capped: page.countCapped }
    },
    enabled,
    staleTime: 0,
    refetchOnMount: 'always',
  })

  // A new occurrence of this cron job changes the count the delete confirmation states. A change with no projection
  // names no cron job, and may be a removed occurrence, so it is read again too, once per burst.
  useRunsReread(['jobs', 'stored-occurrences', cronJobId], (change) => {
    const run = readRunProjection(change.projection)

    return !run || run.cronJobId === cronJobId
  })

  return answer.data
}

/**
 * The actions the server allows now on a cron job: `Run now`, which returns the new occurrence, `Pause` or `Resume`,
 * each the other's Undo, and `Delete`. A refused one renders disabled with the server's reason.
 */
export function CronActions({ cronJob, onDeleted }: { cronJob: CronJob; onDeleted?: (outcome: string) => void }) {
  const module = useModule()
  const format = useFormat()
  const commands = useJobsCommands()
  const refusal = useAllowedActions('cron-job', [cronJob])
  const [started, setStarted] = useState<RowResult>()
  const [deleted, setDeleted] = useState<string>()
  const toggle = cronJob.isPaused ? commands.resume : commands.pause
  const listed = commands.all.find((command) => command.id === `${module.id}.delete-cron`)
  // A viewer sees Delete disabled with the reason, as every other Jobs action reads for them.
  const remove =
    listed && !module.canOperate
      ? { ...listed, canRun: false, disabledReason: listed.disabledReason ?? viewOnlyReason }
      : listed
  const stored = useStoredOccurrences(cronJob.id, remove !== undefined)

  return (
    <>
      {/* A recurring workflow's occurrence only records that it started, so the workflow it created is the thing to open. */}
      {started?.created?.kind === 'workflow' ? (
        <Link to={`/jobs/workflows/${encodeURIComponent(started.created.id)}`}>Open the new workflow</Link>
      ) : started?.reason ? (
        <Link to={`/jobs/runs/${encodeURIComponent(started.reason)}`}>Open the new run</Link>
      ) : null}
      {commands.runNow ? (
        <CommandAction
          module={module.id}
          command={commands.runNow}
          ids={[cronJob.id]}
          noun="cron job"
          variant="primary"
          icon={PlayIcon}
          commands={commands.all}
          disabledReason={refusal(commands.runNow.id)}
          onDone={(rows) => setStarted(rows.find((row) => row.outcome === 'done'))}
        />
      ) : null}
      {toggle ? (
        <CommandAction
          module={module.id}
          command={toggle}
          ids={[cronJob.id]}
          noun="cron job"
          icon={cronJob.isPaused ? ResumeIcon : PauseIcon}
          appearance="icon"
          commands={commands.all}
          disabledReason={refusal(toggle.id)}
        />
      ) : null}
      {remove ? (
        <CommandAction
          module={module.id}
          command={remove}
          ids={[cronJob.id]}
          noun="cron job"
          variant="danger"
          icon={DeleteIcon}
          appearance="icon"
          commands={commands.all}
          disabledReason={refusal(remove.id)}
          reach={
            stored
              ? `${format.count(stored)} stored ${stored.value === 1 && !stored.capped ? 'occurrence goes' : 'occurrences go'} with it`
              : undefined
          }
          // The server says how many stored occurrences went with it; the cron job itself leaves the list on its change.
          onDone={(rows) => {
            const done = rows.find((row) => row.outcome === 'done')

            if (done) {
              setDeleted(done.reason ?? '')
              onDeleted?.(done.reason ?? '')
            }
          }}
        />
      ) : null}
      {deleted !== undefined ? (
        <Text role="status" tone="hint">
          {deletedText(deleted)}
        </Text>
      ) : null}
    </>
  )
}

function occurrenceNote(run: Run) {
  return run.skippedReason ?? firstLine(run.exceptionMessage) ?? run.node
}

/** The cron job's occurrences per day by status over a chosen range, as the server counts them. */
function CronRunsPerDay({ cronJob }: { cronJob: CronJob }) {
  const { control, body } = useRunsPerDay({ cronJobId: cronJob.id, unit: 'occurrences', unitOne: 'occurrence' })

  return (
    <Fields label="Occurrences per day">
      <Text as="h3" tone="label">
        Occurrences per day
      </Text>
      {control}
      {body}
    </Fields>
  )
}

/**
 * The cron job's occurrences due in the last 24 hours, newest first, each with its progress while it runs and a link to
 * its run.
 */
function CronOccurrences({ cronJob }: { cronJob: CronJob }) {
  const { api } = useDashboard()
  const [stableWindowStart] = useState(() => Date.now() - 24 * hour)
  const filter = { cronJobId: cronJob.id, from: new Date(stableWindowStart).toISOString() }
  useRunRemovals()
  const occurrences = useDashboardKeysetList<Run>({
    topic: runsTopic,
    params: filter,
    fetchPage: (cursor) => fetchRuns(api, filter, cursor),
  })
  const rows = occurrences.rows
  useWorkflowsReread(listKey(runsTopic), (change) => rows.some((run) => run.workflowInstanceId === change.id))

  if (occurrences.query.isError) {
    return <LoadError message={occurrences.query.error.message} onRetry={() => void occurrences.query.refetch()} />
  }

  if (occurrences.query.isPending) {
    return <Skeleton label="Loading the occurrences" rows={3} shape="rows" />
  }

  return (
    <div>
      {rows.length === 0 ? (
        <EmptyState icon={RecurringIcon} title="No occurrences in the last 24 hours.">
          One appears each time the cron job fires.
        </EmptyState>
      ) : (
        <>
          <HistoryList
            label="Occurrences"
            items={rows.map((run) => ({
              key: run.id,
              time: <Timestamp value={run.scheduledAt ?? run.createdAt} />,
              tone: runStatusMark(run).tone,
              state: statusLabel(run.status),
              // Progress joins the note rather than replacing it, so the node, a skip reason, or a failure's first
              // line stays readable on an occurrence that also reported progress.
              note:
                run.progressPercent !== undefined ? (
                  <>
                    {occurrenceNote(run)} <RunProgress run={run} compact />
                  </>
                ) : (
                  occurrenceNote(run)
                ),
              actions: (
                <>
                  {run.workflowInstanceId && run.workflowStatus ? (
                    <StartedWorkflow id={run.workflowInstanceId} status={run.workflowStatus} />
                  ) : null}
                  <Link to={`/jobs/runs/${encodeURIComponent(run.id)}`}>Open run</Link>
                </>
              ),
            }))}
          />
          {occurrences.loadMoreError ? (
            <Text as="p" tone="error">
              {occurrences.loadMoreError}
            </Text>
          ) : null}
          {occurrences.hasMore ? (
            <Button variant="ghost" isPending={occurrences.isLoadingMore} onPress={occurrences.retryLoadMore}>
              {occurrences.loadMoreError ? 'Retry loading more' : 'Load more'}
            </Button>
          ) : null}
        </>
      )}
    </div>
  )
}

export function SkippedFires({
  skipped,
  zone,
}: {
  skipped: { at: string; reason: string }[] | undefined
  zone: ReturnType<typeof usableTimeZone>
}) {
  const format = useFormat()

  // The visible caption keeps this list from reading as more fire times under the ones above it.
  return skipped?.length ? (
    <>
      <strong>Skipped by the schedule policy</strong>
      <ol aria-label="Skipped by the schedule policy">
        {skipped.map((skip) => (
          <li key={skip.at}>
            <Mono>{zone ? format.zonedTime(skip.at, zone) : format.exactTime(skip.at)}</Mono> {skip.reason}
          </li>
        ))}
      </ol>
    </>
  ) : null
}

function PolicyLink({ name }: { name: string | undefined }) {
  return name ? (
    <Link to={`/jobs/schedule-policies/${encodeURIComponent(name)}`}>
      <Mono>{name}</Mono>
    </Link>
  ) : (
    'None'
  )
}

/** `read` is the cron job's own read, the only one that carries its next fires. */
export function CronPanel({
  cronJob,
  read,
  page,
  onDeleted,
}: {
  cronJob: CronJob
  read: ReturnType<typeof useCronJob>
  page?: boolean
  onDeleted?: (outcome: string) => void
}) {
  const zone = useCronZone(cronJob)
  const fires = read.data?.nextFires
  // A paused cron job is read without fires, so after it resumes, an empty list says nothing until a new read succeeds.
  const known = fires?.length || (read.isSuccess && !read.isFetching) ? fires : undefined

  return (
    <DetailPanel
      label={`Cron job ${cronJob.id}`}
      name={cronJob.function}
      id={cronJob.id}
      status={cronStatusMark(cronJob)}
      detachTo={page ? undefined : `/jobs/cron-jobs/${encodeURIComponent(cronJob.id)}`}
      actions={<CronActions cronJob={cronJob} onDeleted={onDeleted} />}
      tabs={[
        {
          id: 'schedule',
          label: 'Schedule',
          content: (
            <>
              {cronJob.policyExclusion ? (
                <Banner tone="warn">
                  {`Outside its schedule policy now: ${cronJob.policyExclusion}. Run now still fires immediately, as an operator override.`}
                </Banner>
              ) : null}
              <div>
                <CronFields key={cronJob.id} cronJob={cronJob} />
              </div>
              <div>
                <NextFires
                  fires={known}
                  zone={zone}
                  paused={cronJob.isPaused}
                  failed={read.isError && !read.isFetching}
                />
              </div>
            </>
          ),
        },
        {
          id: 'occurrences',
          label: 'Occurrences',
          content: (
            <>
              <div>
                <CronRunsPerDay cronJob={cronJob} />
              </div>
              <div>
                <CronOccurrences cronJob={cronJob} />
              </div>
            </>
          ),
        },
      ]}
    />
  )
}
