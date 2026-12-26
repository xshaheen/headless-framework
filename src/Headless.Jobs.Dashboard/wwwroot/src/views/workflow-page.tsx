import { useDashboard } from '@headless/dashboard-sdk'
import { EmptyState, QueryState, usePageTitle } from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { RunsIcon } from '@headless/dashboard-sdk/icons'
import { useQuery } from '@headless/dashboard-sdk/query'
import { Link, useParams } from '@headless/dashboard-sdk/router'
import { StaleNotice } from '../parts.tsx'
import { normalizeGuid } from '../runs.ts'
import { WorkflowPanel } from '../workflow-panel.tsx'
import { fetchWorkflow } from '../workflows.ts'

export default function WorkflowPage() {
  const { api } = useDashboard()
  const workflowId = normalizeGuid(useParams().workflowId ?? '')
  const workflow = useQuery({
    queryKey: ['jobs', 'workflow', workflowId],
    queryFn: () => fetchWorkflow(api, workflowId),
    staleTime: 0,
    refetchOnMount: 'always',
  })
  const isGone = workflow.error instanceof DashboardApiError && workflow.error.status === 404

  usePageTitle(
    isGone
      ? 'Workflow not found'
      : workflow.data
        ? `${workflow.data.name} workflow`
        : workflow.error
          ? 'Workflow'
          : undefined,
  )

  if (isGone) {
    return (
      <section aria-label="Workflow not found">
        <EmptyState
          role="alert"
          placement="page"
          icon={RunsIcon}
          title="This workflow no longer exists."
          action={<Link to="/jobs/workflows">Back to workflows</Link>}
        >
          It was deleted or purged.
        </EmptyState>
      </section>
    )
  }

  return (
    <QueryState query={workflow} label="Loading the workflow" rows={4}>
      {() => (
        <>
          <StaleNotice what="this workflow" onRefresh={() => void workflow.refetch()} failed={workflow.isError} />
          <WorkflowPanel key={workflowId} workflowId={workflowId} page />
        </>
      )}
    </QueryState>
  )
}
