import { useDashboard } from '@headless/dashboard-sdk'
import { EmptyState, QueryState, usePageTitle } from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { RecurringIcon } from '@headless/dashboard-sdk/icons'
import { useQuery } from '@headless/dashboard-sdk/query'
import { Link, useNavigate, useParams } from '@headless/dashboard-sdk/router'
import { fetchSchedulePolicy } from '../cron.ts'
import { StaleNotice } from '../parts.tsx'
import { SchedulePolicyPanel } from './schedule-policies.tsx'

export default function SchedulePolicyPage() {
  const { api } = useDashboard()
  const navigate = useNavigate()
  const name = useParams().name ?? ''
  const policy = useQuery({
    queryKey: ['jobs', 'schedule-policies', name],
    staleTime: 0,
    refetchOnMount: 'always',
    queryFn: () => fetchSchedulePolicy(api, name),
  })
  const isGone = policy.error instanceof DashboardApiError && policy.error.status === 404

  usePageTitle(isGone ? 'Schedule policy not found' : `${name} schedule policy`)

  if (isGone) {
    return (
      <section aria-label="Schedule policy not found">
        <EmptyState
          role="alert"
          placement="page"
          icon={RecurringIcon}
          title="This schedule policy no longer exists."
          action={<Link to="/jobs/schedule-policies">Back to schedule policies</Link>}
        />
      </section>
    )
  }

  return (
    <QueryState query={policy} label="Loading the schedule policy" rows={3}>
      {(data) => (
        <>
          <StaleNotice what="this schedule policy" onRefresh={() => void policy.refetch()} failed={policy.isError} />
          <SchedulePolicyPanel policy={data} page onDeleted={() => void navigate('/jobs/schedule-policies')} />
        </>
      )}
    </QueryState>
  )
}
