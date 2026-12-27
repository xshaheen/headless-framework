import { createDashboardClient, setObject } from '@headless/dashboard-sdk'
import { createDashboardApi } from '@headless/dashboard-sdk/data'
import { createBrowserRouter } from '@headless/dashboard-sdk/router'
import { createStreamClient } from '@headless/dashboard-sdk/stream'
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { ShellApp, withSessionEnd } from './app.tsx'
import {
  isSignedIn,
  readBootstrapState,
  restoreFragment,
  returnUrlOf,
  safeReturnUrl,
  sessionChannel,
  settleSession,
  signInUrl,
  streamScope,
  type BootstrapState,
} from './bootstrap.ts'
import { applyTheme, readTheme } from './layout/theme.tsx'
import { createModuleLoader } from './module-loader.ts'
import { buildRoutes } from './router.tsx'
import { createSessionGate } from './session-gate.ts'

function sessionStorageOrUndefined() {
  try {
    return window.sessionStorage
  } catch {
    return undefined
  }
}

/** Where sign-in returns to: this page, its fragment kept in this tab rather than sent in the return URL. */
function currentUrl(state: BootstrapState) {
  return returnUrlOf(state.basePath, location, sessionStorageOrUndefined())
}

function isSignInPath(state: BootstrapState) {
  return location.pathname.replace(/\/+$/, '') === `${state.basePath}/sign-in`
}

async function renderSignIn(state: BootstrapState, root: HTMLElement) {
  if (!isSignInPath(state)) {
    // A deep link opened while signed out: the sign-in page returns the operator to it.
    history.replaceState(null, '', signInUrl(state.basePath, { returnUrl: currentUrl(state) }))
  }

  const { SignInPage } = await import('./views/sign-in.tsx')

  createRoot(root).render(
    <StrictMode>
      <SignInPage
        state={state}
        search={location.search}
        fetch={fetch.bind(window)}
        assign={(url) => location.assign(url)}
      />
    </StrictMode>,
  )
}

async function renderShell(state: BootstrapState, root: HTMLElement) {
  // A signed-in shell load completed a host sign-in cycle, so a future session expiry may auto-redirect again.
  try {
    window.sessionStorage.removeItem(`headless-dashboard:session-ended-redirect:${state.basePath}`)
  } catch {
    // Storage may be blocked.
  }

  if (isSignInPath(state)) {
    // Signed in already: the sign-in page has nothing to do, so go where it would have returned.
    const returnUrl = new URLSearchParams(location.search).get('returnUrl')
    history.replaceState(null, '', safeReturnUrl(state.basePath, returnUrl))
  }

  // Back from sign-in: the fragment the return URL left out, such as the id a trace link carried, goes back on.
  const restored = restoreFragment(state.basePath, location, sessionStorageOrUndefined())

  if (restored) {
    history.replaceState(null, '', restored)
  }

  const toSignIn = (signInState: 'signed-out' | 'session-ended' | 'forbidden') =>
    location.assign(
      signInUrl(state.basePath, {
        state: signInState,
        returnUrl: signInState === 'session-ended' ? currentUrl(state) : undefined,
      }),
    )

  const sessionGate = createSessionGate(toSignIn)
  const api = withSessionEnd(createDashboardApi({ apiBase: state.apiBase }), () => sessionGate.end('session-ended'))
  const stream = createStreamClient({
    url: state.streamUrl,
    scope: await streamScope(state),
    sessionChannel: sessionChannel(state),
    // Another tab signed out, or the stream's reconnect found the session expired: this tab follows, to the same page.
    onSignedOut: (reason) => sessionGate.end(reason),
  })
  // A closed tab must leave the stream: its topics stay subscribed, and keep their readers polling, until the leader
  // hears `bye`. `pagehide` fires on every way a tab goes away, where `visibilitychange` also fires for a tab that is
  // only in the background. A page kept in the back-forward cache comes back with its stream closed, so it reloads.
  window.addEventListener('pagehide', () => stream.close())
  window.addEventListener('pageshow', (event) => {
    if (event.persisted) {
      location.reload()
    }
  })

  const client = createDashboardClient()
  const loader = createModuleLoader()
  const router = createBrowserRouter(buildRoutes(state, loader), { basename: state.basePath || '/' })

  // Modules read the session from the shared data client, the same instance the shell fills.
  setObject(client, 'session', 'current', state.session)

  async function signOut() {
    await api.request({ method: 'POST', path: 'auth/sign-out' })
    // Every tab of this browser closes the shared stream and lands on the sign-in page, this one included.
    stream.signOut()
  }

  createRoot(root).render(
    <StrictMode>
      <ShellApp
        state={state}
        router={router}
        client={client}
        api={api}
        stream={stream}
        loader={loader}
        signOut={signOut}
        sessionGate={sessionGate}
      />
    </StrictMode>,
  )
}

async function start() {
  const root = document.getElementById('root')

  if (!root) {
    throw new Error('The page has no #root element; the dashboard renders into it.')
  }

  applyTheme(readTheme())

  const state = readBootstrapState(document)
  const settle = settleSession(state, {
    fetch: fetch.bind(window),
    storage: sessionStorageOrUndefined(),
    reload: () => location.reload(),
  })

  if (isSignedIn(state)) {
    // Signed in: draw at once from the inlined state; a changed permission still reloads once when the answer lands.
    await renderShell(state, root)
    await settle
    return
  }

  // Signed out by the inlined state: wait for the server's answer, because a page loaded right after sign-in can
  // predate the cookie, and showing the sign-in page first would be wrong.
  if ((await settle).status === 'ready') {
    await renderSignIn(state, root)
  }
}

function renderStartupError(error: unknown) {
  console.error(error)
  const target = document.getElementById('root') ?? document.body
  const message = error instanceof Error && error.message ? error.message : 'An unexpected error prevented startup.'
  const card = document.createElement('div')
  card.setAttribute('role', 'alert')
  card.className = 'mx-auto my-12 max-w-md rounded-lg border border-border bg-card p-6 text-foreground'

  const heading = document.createElement('h1')
  heading.className = 'text-base font-semibold'
  heading.textContent = 'The dashboard could not start.'

  const detail = document.createElement('p')
  detail.className = 'mt-2 text-sm text-muted-foreground'
  detail.textContent = message

  const reload = document.createElement('button')
  reload.type = 'button'
  reload.className = 'mt-4 rounded-md border border-border bg-secondary px-3 py-1.5 text-sm'
  reload.textContent = 'Reload'
  reload.addEventListener('click', () => location.reload())

  card.append(heading, detail, reload)
  target.replaceChildren(card)
}

void start().catch(renderStartupError)
