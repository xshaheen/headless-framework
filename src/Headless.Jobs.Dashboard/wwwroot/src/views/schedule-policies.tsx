import { useDashboard, useModule } from '@headless/dashboard-sdk'
import { CommandAction, useAllowedActions } from '@headless/dashboard-sdk/commands'
import {
  DetailPanel,
  FieldGrid,
  GridField,
  Mono,
  PageFrame,
  PageHeader,
  QueryState,
  usePageFrame,
} from '@headless/dashboard-sdk/components'
import { DeleteIcon, RecurringIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQuery } from '@headless/dashboard-sdk/query'
import { Link } from '@headless/dashboard-sdk/router'
import { DataTable } from '@headless/dashboard-sdk/table'
import { fetchSchedulePolicies, type SchedulePolicy } from '../cron.ts'
import { CellText, StaleNotice } from '../parts.tsx'
import { useJobsCommands } from '../runs.ts'

export default function SchedulePoliciesView() {
  const { api } = useDashboard()
  const format = useFormat()
  const policies = useQuery({
    queryKey: ['jobs', 'schedule-policies'],
    staleTime: 0,
    refetchOnMount: 'always',
    queryFn: () => fetchSchedulePolicies(api),
  })
  const rows = (policies.data ?? []).map((policy) => ({ ...policy, id: policy.name }))
  const frame = usePageFrame({ viewId: 'jobs.schedule-policies', rows })
  const open = rows.find((row) => row.id === frame.openId)

  return (
    <PageFrame
      frame={frame}
      header={
        <PageHeader
          title="Schedule policies"
          count={policies.data ? format.number(rows.length) : undefined}
          description="Named business calendars that decide when a job may be scheduled."
        />
      }
      panel={open ? <SchedulePolicyPanel policy={open} onDeleted={() => void policies.refetch()} /> : undefined}
    >
      <StaleNotice what="these policies" onRefresh={() => void policies.refetch()} failed={policies.isError} />
      <QueryState query={policies} label="Loading schedule policies" rows={4} shape="table">
        {() => (
          <DataTable
            label="Schedule policies"
            frame={frame}
            rows={rows}
            emptyIcon={RecurringIcon}
            emptyTitle="No schedule policies"
            emptyState="Declare one with SeedSchedulePolicy, or create one through the job scheduler."
            columns={[
              {
                id: 'name',
                header: 'Policy',
                cell: (row) => (
                  <CellText title={row.name}>
                    <Mono>{row.name}</Mono>
                  </CellText>
                ),
                isRowHeader: true,
                kind: 'id',
                width: '1.6fr',
              },
              { id: 'zone', header: 'Time zone', cell: (row) => <Mono>{row.timeZoneId}</Mono>, width: '1.2fr' },
              {
                id: 'cron-jobs',
                header: 'Cron jobs',
                cell: (row) => format.number(row.cronJobs.length),
                kind: 'number',
                width: 110,
              },
              {
                id: 'policies',
                header: 'Policies using it',
                cell: (row) => format.number(row.referencingPolicyNames.length),
                kind: 'number',
                priority: 2,
                width: 150,
              },
              {
                id: 'source',
                header: 'Source',
                cell: (row) => (row.definedInCode ? 'Defined in code' : 'Created at run time'),
                priority: 2,
                width: 170,
              },
            ]}
          />
        )}
      </QueryState>
    </PageFrame>
  )
}

function PolicyLink({ name }: { name: string }) {
  return (
    <Link to={`/jobs/schedule-policies/${encodeURIComponent(name)}`}>
      <Mono>{name}</Mono>
    </Link>
  )
}

function names(values: readonly string[]) {
  return values.length > 0 ? values.join(', ') : 'None'
}

function policyLinks(values: readonly string[]) {
  return values.length > 0 ? values.map((name) => <PolicyLink key={name} name={name} />) : 'None'
}

/** A policy's rules, what references it, and `Delete`, which renders disabled with the server's reason. */
export function SchedulePolicyPanel({
  policy,
  page,
  onDeleted,
}: {
  policy: SchedulePolicy
  page?: boolean
  onDeleted: () => void
}) {
  const module = useModule()
  const commands = useJobsCommands()
  const refusal = useAllowedActions('schedule-policy', [{ id: policy.name }])
  const remove = commands.deleteSchedulePolicy

  return (
    <DetailPanel
      label={`Schedule policy ${policy.name}`}
      name={policy.name}
      detachTo={page ? undefined : `/jobs/schedule-policies/${encodeURIComponent(policy.name)}`}
      actions={
        remove ? (
          <CommandAction
            module={module.id}
            command={remove}
            ids={[policy.name]}
            noun="schedule policy"
            variant="danger"
            icon={DeleteIcon}
            commands={commands.all}
            disabledReason={refusal(remove.id)}
            onDone={onDeleted}
          />
        ) : null
      }
    >
      <FieldGrid label="Calendar" columns={2}>
        <GridField label="Time zone">
          <Mono>{policy.timeZoneId}</Mono>
        </GridField>
        <GridField label="Source">{policy.definedInCode ? 'Defined in code' : 'Created at run time'}</GridField>
        <GridField label="Description" span={2}>
          {policy.description || 'None'}
        </GridField>
        <GridField label="Weekdays" span={2}>
          {policy.allowedDaysOfWeek.length > 0 ? policy.allowedDaysOfWeek.join(', ') : 'Every day'}
        </GridField>
        <GridField label="Time windows" span={2}>
          {policy.timeWindows.length > 0
            ? policy.timeWindows.map((window) => `${window.start} to ${window.end}`).join(', ')
            : 'All day'}
        </GridField>
        <GridField label="Excluded dates" span={2}>
          {names([...policy.excludedDates, ...policy.providedExcludedDates])}
        </GridField>
        <GridField label="Excluded every year" span={2}>
          {names(policy.excludedAnnualDates.map(({ month, day }) => `${month}-${day}`))}
        </GridField>
        <GridField label="Date providers" span={2}>
          {names(policy.dateProviderNames)}
        </GridField>
        <GridField label="Also requires" span={2}>
          {policyLinks(policy.requiredPolicyNames)}
        </GridField>
        <GridField label="Excludes the times of" span={2}>
          {policyLinks(policy.excludedPolicyNames)}
        </GridField>
      </FieldGrid>
      <FieldGrid label="Referenced by" columns={2}>
        <GridField label="Cron jobs" span={2}>
          {policy.cronJobs.length > 0
            ? policy.cronJobs.map((cronJob) => (
                <Link key={cronJob.id} to={`/jobs/cron-jobs/${encodeURIComponent(cronJob.id)}`}>
                  <Mono>{cronJob.function}</Mono>
                </Link>
              ))
            : 'None'}
        </GridField>
        <GridField label="Policies" span={2}>
          {policyLinks(policy.referencingPolicyNames)}
        </GridField>
      </FieldGrid>
    </DetailPanel>
  )
}
