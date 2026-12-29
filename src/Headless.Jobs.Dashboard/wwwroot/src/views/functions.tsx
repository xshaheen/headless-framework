import { useDashboard, useModule } from '@headless/dashboard-sdk'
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
  PageFrame,
  PageHeader,
  PayloadView,
  Skeleton,
  Tag,
  Text,
  usePageFrame,
  Timestamp,
  QueryState,
} from '@headless/dashboard-sdk/components'
import { useDashboardKeysetList, useDashboardList } from '@headless/dashboard-sdk/data'
import { AddIcon, FunctionIcon, RecurringIcon, RunsIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { Link, useNavigate } from '@headless/dashboard-sdk/router'
import { DataTable } from '@headless/dashboard-sdk/table'
import { cronJobsTopic, cronStatusMark, fetchCronJobs, type CronJob, type JobFunction } from '../cron.ts'
import { CellText, JobsStats, StaleNotice, useLiveFunctions, useRunRemovals } from '../parts.tsx'
import { fetchRuns, runStatusMark, runsTopic, statusLabel, viewOnlyReason, type Run } from '../runs.ts'

/** A function declared with a cron expression is fired by its schedule; any other is added as a time job. */
function FunctionKind({ item }: { item: Pick<JobFunction, 'cronExpression'> }) {
  return item.cronExpression ? (
    <>
      <Tag variant="filled">cron</Tag> <Mono>{item.cronExpression}</Mono>
    </>
  ) : (
    <Tag variant="filled">time</Tag>
  )
}

/** The live nodes whose run filter claims the function, or why none runs it: its runs wait until one does. */
function RunsOn({ item }: { item: Pick<JobFunction, 'claimedBy'> }) {
  return item.claimedBy.length > 0 ? (
    <>
      {item.claimedBy.map((node) => (
        <Tag key={node} variant="square">
          {node}
        </Tag>
      ))}
    </>
  ) : (
    <Tag tone="fail" title="No live node's run filter claims it, so its runs wait.">
      no node runs it
    </Tag>
  )
}

function useLimit() {
  const format = useFormat()

  return (item: Pick<JobFunction, 'running' | 'maxConcurrency'>) =>
    `${format.number(item.running)} / ${item.maxConcurrency > 0 ? format.number(item.maxConcurrency) : 'no limit'}`
}

export default function FunctionsView() {
  const format = useFormat()
  const limit = useLimit()
  const functions = useLiveFunctions()
  const rows = (functions.data ?? []).map((item) => ({ ...item, id: item.name }))
  const frame = usePageFrame({ viewId: 'jobs.functions', rows })
  const open = rows.find((row) => row.id === frame.openId)
  const unclaimed = rows.filter((row) => row.claimedBy.length === 0).length

  return (
    <PageFrame
      frame={frame}
      stats={<JobsStats />}
      header={
        <PageHeader
          title="Functions"
          count={functions.data ? format.number(rows.length) : undefined}
          description={
            unclaimed > 0
              ? `${format.number(unclaimed)} not run by any live node; their runs wait until a node claims them.`
              : 'Every function the live nodes register, with what runs it and its last 24 hours.'
          }
        />
      }
      panel={open ? <FunctionPanel item={open} /> : undefined}
    >
      <StaleNotice what="these functions" onRefresh={() => void functions.refetch()} failed={functions.isError} />
      <QueryState query={functions} label="Loading functions" rows={4} shape="table">
        {() => (
          <DataTable
            label="Functions"
            frame={frame}
            rows={rows}
            emptyIcon={FunctionIcon}
            emptyTitle="No functions"
            emptyState="No live node registers one. A function appears once a host that declares it with [Job] starts."
            columns={[
              {
                id: 'name',
                header: 'Function',
                cell: (row) => (
                  <CellText title={row.name}>
                    <Mono>{row.name}</Mono>
                  </CellText>
                ),
                isRowHeader: true,
                kind: 'id',
                width: '1.6fr',
              },
              {
                id: 'kind',
                header: 'Kind',
                cell: (row) => (
                  <CellText title={row.cronExpression}>
                    <FunctionKind item={row} />
                  </CellText>
                ),
                width: '1.2fr',
              },
              {
                id: 'request',
                header: 'Request type',
                cell: (row) => (
                  <CellText title={row.requestType}>
                    <Mono>{row.requestType ?? '–'}</Mono>
                  </CellText>
                ),
                kind: 'id',
                priority: 2,
                width: '1.4fr',
              },
              {
                id: 'priority',
                header: 'Priority',
                cell: (row) => row.priority,
                priority: 2,
                width: 100,
              },
              {
                id: 'limit',
                header: 'Running / limit',
                cell: (row) => limit(row),
                kind: 'number',
                priority: 2,
                width: 120,
              },
              {
                id: 'runs-on',
                header: 'Runs on',
                cell: (row) => (
                  <CellText title={row.claimedBy.join(', ')}>
                    <RunsOn item={row} />
                  </CellText>
                ),
                width: '1.3fr',
              },
              {
                id: 'succeeded',
                header: 'Succeeded, 24 h',
                cell: (row) => format.number(row.succeeded),
                kind: 'number',
                priority: 2,
                width: 120,
              },
              {
                id: 'failed',
                header: 'Failed, 24 h',
                cell: (row) => format.number(row.failed),
                kind: 'number',
                width: 100,
              },
            ]}
          />
        )}
      </QueryState>
    </PageFrame>
  )
}

function FunctionFields({ item }: { item: JobFunction }) {
  const format = useFormat()
  const limit = useLimit()

  return (
    <>
      <FieldGrid label="Definition">
        <GridField label="Kind">
          <FunctionKind item={item} />
        </GridField>
        <GridField label="Contract version">
          <Mono>{item.contractVersion}</Mono>
        </GridField>
        <GridField label="Priority">{item.priority}</GridField>
        <GridField label="Running / limit">{limit(item)}</GridField>
        <GridField label="Execution timeout">
          {item.timeoutMilliseconds ? format.duration(item.timeoutMilliseconds) : 'No limit'}
        </GridField>
        <GridField label="Request type" span={2}>
          {item.requestType ? <Mono>{item.requestType}</Mono> : 'None'}
        </GridField>
      </FieldGrid>
      <FieldGrid label="Activity">
        <GridField label="Last run" span={2}>
          <Timestamp value={item.lastExecutedAt} />
        </GridField>
        <GridField label="Waiting">{format.number(item.waiting)}</GridField>
        <GridField label="Succeeded, 24 h">{format.number(item.succeeded)}</GridField>
        <GridField label="Failed, 24 h">{format.number(item.failed)}</GridField>
      </FieldGrid>
    </>
  )
}

function WhereItRuns({ item }: { item: JobFunction }) {
  const { api } = useDashboard()
  const filter = { function: item.name }
  const cronJobs = useDashboardList<CronJob>({
    topic: cronJobsTopic,
    params: filter,
    fetch: () => fetchCronJobs(api, item.name),
  })
  const listed = cronJobs.data?.items ?? []

  return (
    <div>
      <Fields label="Where it runs">
        <Text as="h3" tone="label">
          Where it runs
        </Text>
        {item.claimedBy.length > 0 ? (
          <div>
            {item.claimedBy.map((node) => (
              <Tag key={node} variant="square">
                <Link to={`/jobs/nodes?open=${encodeURIComponent(node)}`}>{node}</Link>
              </Tag>
            ))}
          </div>
        ) : (
          <p>
            <Tag tone="fail">no node runs it</Tag> No live node's run filter claims it, so its runs wait until one does.
          </p>
        )}
      </Fields>
      {cronJobs.isError ? (
        <LoadError message={cronJobs.error.message} onRetry={() => void cronJobs.refetch()} />
      ) : cronJobs.data && listed.length === 0 ? (
        <Fields label="Recurring jobs using it">
          <Text as="h3" tone="label">
            Recurring jobs using it
          </Text>
          <Text tone="hint">None. Add one to run this function on a schedule.</Text>
        </Fields>
      ) : (
        <HistoryList
          label="Recurring jobs using it"
          items={listed.map((cronJob) => ({
            key: cronJob.id,
            time: <Mono>{cronJob.expression}</Mono>,
            tone: cronStatusMark(cronJob).tone,
            state: cronJob.reading ?? cronStatusMark(cronJob).label,
            note: cronJob.isPaused ? 'paused' : undefined,
            actions: <Link to={`/jobs/cron-jobs?open=${encodeURIComponent(cronJob.id)}`}>Open</Link>,
          }))}
        />
      )}
    </div>
  )
}

function FunctionRuns({ name }: { name: string }) {
  const { api } = useDashboard()
  const filter = { function: name }
  useRunRemovals()
  const runs = useDashboardKeysetList<Run>({
    topic: runsTopic,
    params: filter,
    fetchPage: (cursor) => fetchRuns(api, filter, cursor),
  })

  if (runs.query.isError) {
    return <LoadError message={runs.query.error.message} onRetry={() => void runs.query.refetch()} />
  }

  if (runs.query.isPending) {
    return <Skeleton label="Loading the runs" rows={3} />
  }

  return (
    <div>
      {runs.rows.length === 0 ? (
        <EmptyState icon={RunsIcon}>No runs of this function yet.</EmptyState>
      ) : (
        <HistoryList
          label="Latest runs"
          items={runs.rows.map((run) => ({
            key: run.id,
            time: <Timestamp value={run.scheduledAt ?? run.createdAt} />,
            tone: runStatusMark(run).tone,
            state: statusLabel(run.status),
            note: run.node,
            actions: <Link to={`/jobs/runs/${encodeURIComponent(run.id)}`}>Open run</Link>,
          }))}
        />
      )}
      <Link to={`/jobs/runs?function=${encodeURIComponent(name)}`}>All runs of this function</Link>
    </div>
  )
}

/** What a caller of this function sends. Absent when the server has neither a schema nor an example to offer. */
function RequestContract({ item }: { item: JobFunction }) {
  const parts = [
    { heading: 'Schema', content: item.requestSchema },
    { heading: 'Example', content: item.requestExample },
  ].filter((part) => part.content !== undefined && part.content !== null)

  if (parts.length === 0) {
    return null
  }

  return (
    <Fields label="Request">
      <Text as="h3" tone="label">
        Request
      </Text>
      {parts.map((part) => (
        <div key={part.heading}>
          <Text as="p" tone="hint">
            {part.heading}
          </Text>
          <PayloadView content={JSON.stringify(part.content)} contentType="application/json" />
        </div>
      ))}
    </Fields>
  )
}

export function FunctionPanel({ item, page }: { item: JobFunction; page?: boolean }) {
  const module = useModule()
  const navigate = useNavigate()
  const addReason = module.canOperate ? null : viewOnlyReason

  return (
    <DetailPanel
      label={`Function ${item.name}`}
      name={item.name}
      status={item.claimedBy.length > 0 ? undefined : { tone: 'fail', label: 'No node runs it' }}
      detachTo={page ? undefined : `/jobs/functions/${encodeURIComponent(item.name)}`}
      actions={
        <>
          <Button
            variant="primary"
            icon={AddIcon}
            disabledReason={addReason}
            onPress={() => void navigate('/jobs/runs?create=time-job')}
          >
            Add time job
          </Button>
          <Button
            icon={RecurringIcon}
            aria-label="Add recurring job"
            disabledReason={addReason}
            onPress={() => void navigate('/jobs/cron-jobs?create=cron-job')}
          />
        </>
      }
      tabs={[
        {
          id: 'overview',
          label: 'Overview',
          content: (
            <>
              <div>
                <FunctionFields item={item} />
              </div>
              <RequestContract item={item} />
              <WhereItRuns item={item} />
            </>
          ),
        },
        { id: 'runs', label: 'Runs', content: <FunctionRuns name={item.name} /> },
      ]}
    />
  )
}
