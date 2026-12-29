// The React Compiler's memo caches cost the shell more bytes than these rare renders save, and the shell's assets
// sit near their size budget.
'use no memo'

import { DashboardProvider, type DashboardEnvironment } from '@headless/dashboard-sdk'
import { DashboardApiError, type DashboardApi } from '@headless/dashboard-sdk/data'
import type { QueryClient } from '@headless/dashboard-sdk/query'
import { RouterProvider, type createBrowserRouter } from '@headless/dashboard-sdk/router'
import { StaleFeed, type DashboardStream } from '@headless/dashboard-sdk/stream'
import { useState } from 'react'
import type { BootstrapState } from './bootstrap.ts'
import type { ModuleLoader } from './module-loader.ts'
import { pausable } from './pause.ts'
import type { SessionGate } from './session-gate.ts'
import { ShellProvider } from './shell-context.tsx'

/**
 * Wraps the API client so an answer of `401` ends the page's session: the cookie expired or was revoked, and the
 * operator lands on the sign-in page once instead of seeing each view fail. Returning `false` from `onSessionEnded`
 * leaves the guard unlatched so a later 401 can still trigger recovery.
 */
export function withSessionEnd(api: DashboardApi, onSessionEnded: () => boolean | void): DashboardApi {
  let ended = false

  return {
    async request<T>(request: Parameters<DashboardApi['request']>[0]) {
      try {
        return await api.request<T>(request)
      } catch (error) {
        if (error instanceof DashboardApiError && error.status === 401 && !ended) {
          if (onSessionEnded() !== false) {
            ended = true
          }
        }

        throw error
      }
    },
  }
}

/** The permissions the inlined state grants: every listed module may be viewed, and some operated. */
function permissionsOf(state: BootstrapState): DashboardEnvironment['permissions'] {
  return Object.fromEntries(
    state.modules.map((module) => [
      module.id,
      { canView: true, canOperate: module.canOperate, canReadPayload: module.canReadPayload },
    ]),
  )
}

interface ShellAppProps {
  state: BootstrapState
  router: ReturnType<typeof createBrowserRouter>
  client: QueryClient
  api: DashboardApi
  stream: DashboardStream
  loader: ModuleLoader
  signOut: () => Promise<void>
  sessionGate?: SessionGate
}

/**
 * The signed-in shell: the dashboard environment every module reads, and the router built from the manifest. Every
 * view reads the stream through this tab's pause, so Pause holds the same changes in each of them.
 */
export function ShellApp({ state, router, client, api, stream, loader, signOut, sessionGate }: ShellAppProps) {
  const [live] = useState(() => pausable(stream))

  return (
    <DashboardProvider
      client={client}
      environment={{
        basePath: state.basePath,
        apiBase: state.apiBase,
        session: { authenticated: state.session.authenticated, name: state.session.name ?? undefined },
        permissions: permissionsOf(state),
        stream: live,
        api,
        traceLinkTemplate: state.traceLinkTemplate,
      }}
    >
      <StaleFeed stream={stream} />
      <ShellProvider value={{ state, loader, signOut, live, sessionGate }}>
        <RouterProvider router={router} />
      </ShellProvider>
    </DashboardProvider>
  )
}
