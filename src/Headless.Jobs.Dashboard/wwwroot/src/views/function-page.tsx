import { EmptyState, usePageTitle, QueryState } from '@headless/dashboard-sdk/components'
import { FunctionIcon } from '@headless/dashboard-sdk/icons'
import { Link, useParams } from '@headless/dashboard-sdk/router'
import { StaleNotice, useLiveFunctions } from '../parts.tsx'
import { FunctionPanel } from './functions.tsx'

export default function FunctionPage() {
  const name = useParams().name ?? ''
  const functions = useLiveFunctions()

  // The route names the function, so the page has its name before the list loads.
  usePageTitle(`${name} function`)

  return (
    <QueryState query={functions} label="Loading the function" rows={4}>
      {(items) => {
        const item = items.find((candidate) => candidate.name === name)

        if (!item) {
          return (
            <section aria-label="Function not found">
              <EmptyState
                role="alert"
                placement="page"
                icon={FunctionIcon}
                title={`No live node registers the function ${name}.`}
                action={<Link to="/jobs/functions">Back to functions</Link>}
              >
                A function appears once a live node declares it.
              </EmptyState>
            </section>
          )
        }

        return (
          <>
            <StaleNotice what="this function" onRefresh={() => void functions.refetch()} failed={functions.isError} />
            <FunctionPanel item={item} page />
          </>
        )
      }}
    </QueryState>
  )
}
