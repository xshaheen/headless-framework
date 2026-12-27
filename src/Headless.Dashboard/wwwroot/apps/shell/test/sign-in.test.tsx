import { StrictMode } from 'react'
import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { AuthMode } from '../src/bootstrap.ts'
import { clearSessionEndedRedirect, SignInPage } from '../src/views/sign-in.tsx'
import { shellState } from './fixtures/modules.tsx'

interface Answers {
  signInAvailable?: boolean
  /** Overrides `GET api/auth/info` when testing outages, 429s, or slow responses. */
  infoResponse?: () => Promise<Response>
  /** The status `POST api/auth/session` answers. */
  session?: number
  sessionBody?: unknown
  sessionError?: Error
}

function renderSignIn(mode: AuthMode, search: string, answers: Answers = {}) {
  const calls: { url: string; init?: RequestInit }[] = []
  const fetcher = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    calls.push({ url, init })

    if (url.endsWith('/auth/info')) {
      if (answers.infoResponse) {
        return answers.infoResponse()
      }

      return Response.json({
        mode,
        enabled: true,
        signInAvailable: answers.signInAvailable ?? true,
        authenticated: false,
        canOperate: false,
      })
    }

    if (answers.sessionError) {
      throw answers.sessionError
    }

    const status = answers.session ?? 401

    return new Response(status === 204 ? null : JSON.stringify(answers.sessionBody ?? {}), { status })
  })
  const assign = vi.fn()
  const state = shellState([], { authMode: mode, session: { authenticated: false } })

  render(<SignInPage state={state} search={search} fetch={fetcher} assign={assign} />)

  return { calls, assign }
}

describe('sign-in page', () => {
  beforeEach(() => {
    window.sessionStorage.clear()
  })
  it('goes on to the host sign-in by itself on a first visit with no host user, returning to the page asked for', async () => {
    const { assign } = renderSignIn('host', '?returnUrl=%2Fheadless%2Fdiag%2Fruns')

    await vi.waitFor(() =>
      expect(assign).toHaveBeenCalledWith('/headless/auth/sign-in?returnUrl=%2Fheadless%2Fdiag%2Fruns'),
    )
    expect(assign).toHaveBeenCalledTimes(1)
  })

  it('offers Sign in with the host after a sign-out, returning to the page asked for', async () => {
    const { assign } = renderSignIn('host', '?state=signed-out&returnUrl=%2Fheadless%2Fdiag%2Fruns')

    const link = await screen.findByRole('link', { name: /^Sign in with / })
    expect(link.getAttribute('href')).toBe('/headless/auth/sign-in?returnUrl=%2Fheadless%2Fdiag%2Fruns')
    expect(assign).not.toHaveBeenCalled()
  })

  it('signs a host user already signed in to the application straight in', async () => {
    const { assign } = renderSignIn('host', '?returnUrl=%2Fheadless%2Fdiag', { session: 204 })

    await vi.waitFor(() => expect(assign).toHaveBeenCalledWith('/headless/diag'))
  })

  it('says the session comes from the application in Host mode without a challenge scheme', async () => {
    renderSignIn('host', '', { signInAvailable: false })

    expect(await screen.findByText(/Your session comes from the application/)).toBeTruthy()
    expect(screen.getByRole('link', { name: 'Go to the application' })).toBeTruthy()
    expect(screen.queryByRole('link', { name: /^Sign in with / })).toBeNull()
  })

  it('asks for nothing when the dashboard is anonymous, and links to the dashboard', () => {
    const { assign } = renderSignIn('anonymous', '')

    expect(screen.getByText(/This dashboard needs no sign-in/)).toBeTruthy()
    expect(screen.getByRole('link', { name: 'Open the dashboard' }).getAttribute('href')).toBe('/headless/')
    expect(screen.queryByRole('textbox')).toBeNull()
    expect(screen.queryByRole('button', { name: /sign in/i })).toBeNull()
    expect(assign).not.toHaveBeenCalled()
  })

  it('takes a user name and password in Basic mode, and the browser then holds only the cookie', async () => {
    const user = userEvent.setup()
    const { calls, assign } = renderSignIn('basic', '', { session: 204 })

    await user.type(screen.getByRole('textbox', { name: /User name/ }), 'ops')
    await user.type(screen.getByLabelText('Password'), 'secret')
    await user.click(screen.getByRole('button', { name: 'Sign in' }))

    await vi.waitFor(() => expect(assign).toHaveBeenCalledWith('/headless/'))
    const exchange = calls.find((call) => call.url === '/headless/api/auth/session')!
    const headers = exchange.init?.headers as Record<string, string>
    expect(headers.Authorization).toBe(`Basic ${btoa('ops:secret')}`)
    expect(headers['X-Requested-With']).toBe('XMLHttpRequest')
  })

  it('says a wrong password is wrong, in place', async () => {
    const user = userEvent.setup()
    renderSignIn('basic', '', { session: 401 })

    await user.type(screen.getByRole('textbox', { name: /User name/ }), 'ops')
    await user.type(screen.getByLabelText('Password'), 'nope')
    await user.click(screen.getByRole('button', { name: 'Sign in' }))

    expect((await screen.findByRole('alert')).textContent).toBe(
      'The user name or password is wrong. Check them and try again.',
    )
  })

  it('marks both fields invalid after a refused sign-in, each described by the refusal', async () => {
    const user = userEvent.setup()
    renderSignIn('basic', '', { session: 401 })
    const name = screen.getByRole('textbox', { name: /User name/ })
    const password = screen.getByLabelText('Password')

    expect(name.getAttribute('aria-invalid')).toBeNull()

    await user.type(name, 'ops')
    await user.type(password, 'nope')
    await user.click(screen.getByRole('button', { name: 'Sign in' }))

    const refusal = await screen.findByRole('alert')
    for (const field of [name, password]) {
      expect(field.getAttribute('aria-invalid')).toBe('true')
      expect(field.getAttribute('aria-describedby')).toBe(refusal.id)
    }
  })

  it('says when Caps Lock is on in the password, and shows the password on request', async () => {
    const user = userEvent.setup()
    renderSignIn('basic', '')
    const password = screen.getByLabelText('Password')

    await user.type(password, 'Se{CapsLock}CRET')

    const hint = screen.getByText('Caps Lock is on')
    expect(password.getAttribute('aria-describedby')).toBe(hint.id)
    expect(password.getAttribute('type')).toBe('password')

    const show = screen.getByRole('button', { name: 'Show password' })
    expect(show.getAttribute('aria-pressed')).toBe('false')
    await user.click(show)

    expect(password.getAttribute('type')).toBe('text')
    expect(screen.getByRole('button', { name: 'Hide password' }).getAttribute('aria-pressed')).toBe('true')
  })

  it('takes the key in API key mode', async () => {
    const user = userEvent.setup()
    const { calls } = renderSignIn('apiKey', '', { session: 204 })

    expect(screen.queryByRole('textbox', { name: /User name/ })).toBeNull()
    await user.type(screen.getByLabelText('API key'), 'k-123')
    await user.click(screen.getByRole('button', { name: 'Sign in' }))

    await vi.waitFor(() =>
      expect(
        (calls.find((call) => call.url.endsWith('/auth/session'))?.init?.headers as Record<string, string>)
          .Authorization,
      ).toBe('Bearer k-123'),
    )
  })

  it('shows Signed out and does not sign in again by itself', async () => {
    const { calls, assign } = renderSignIn('host', '?state=signed-out', { session: 204 })

    expect((await screen.findByRole('status')).textContent).toContain('Signed out')
    await screen.findByRole('link', { name: /^Sign in with / })
    expect(calls.some((call) => call.url.endsWith('/auth/session'))).toBe(false)
    expect(assign).not.toHaveBeenCalled()
  })

  it('shows Your session ended', () => {
    renderSignIn('basic', '?state=session-ended')

    expect(screen.getByRole('status').textContent).toBe('Your session ended. Sign in again to continue.')
  })

  it('goes back through the host sign-in by itself when the session ended and the host offers one', async () => {
    const { assign } = renderSignIn('host', '?state=session-ended&returnUrl=%2Fheadless%2Fdiag%2Fruns')

    await vi.waitFor(() =>
      expect(assign).toHaveBeenCalledWith('/headless/auth/sign-in?returnUrl=%2Fheadless%2Fdiag%2Fruns'),
    )
  })

  it('waits for Sign in when the session ended and the host offers no sign-in', async () => {
    const { assign } = renderSignIn('host', '?state=session-ended', { signInAvailable: false })

    expect(await screen.findByText(/Your session comes from the application/)).toBeTruthy()
    expect(assign).not.toHaveBeenCalled()
  })

  it("shows the server's 403 reason when no view policy allows the host user", async () => {
    renderSignIn('host', '', {
      session: 403,
      sessionBody: {
        title: 'No dashboard view policy allows this user.',
        detail: "The user passes none of the dashboard's view policies: ops.view.",
      },
    })

    expect((await screen.findByRole('alert')).textContent).toContain('ops.view')
  })

  it('shows an error alert with Retry when /auth/info fails instead of claiming the session comes from the application', async () => {
    const user = userEvent.setup()
    let infoCalls = 0
    renderSignIn('host', '?state=signed-out', {
      infoResponse: async () => {
        infoCalls += 1

        if (infoCalls === 1) {
          return new Response('', { status: 503 })
        }

        return Response.json({
          mode: 'host',
          enabled: true,
          signInAvailable: true,
          authenticated: false,
          canOperate: false,
        })
      },
    })

    expect((await screen.findByRole('alert')).textContent).toMatch(/503|sign-in/i)
    expect(screen.queryByText(/Your session comes from the application/)).toBeNull()

    await user.click(screen.getByRole('button', { name: 'Retry' }))
    expect(await screen.findByRole('link', { name: /^Sign in with / })).toBeTruthy()
  })

  it('shows an error alert with Retry instead of redirecting when silent session exchange returns 429', async () => {
    const { assign } = renderSignIn('host', '', { session: 429 })

    expect((await screen.findByRole('alert')).textContent).toMatch(/429|try again/i)
    expect(screen.getByRole('button', { name: 'Retry' })).toBeTruthy()
    expect(assign).not.toHaveBeenCalled()
  })

  it('shows a 403 refusal in place on session-ended and stops automatic redirects after one cycle', async () => {
    const first = renderSignIn('host', '?state=session-ended&returnUrl=%2Fheadless%2Fdiag%2Fruns', {
      session: 403,
      sessionBody: { detail: 'Role revoked.' },
    })

    expect((await screen.findByRole('alert')).textContent).toContain('Role revoked.')
    expect(first.assign).not.toHaveBeenCalled()

    // A 401 on session-ended auto-redirects once; arriving back on session-ended stops on the manual link.
    window.sessionStorage.clear()
    const attempt1 = renderSignIn('host', '?state=session-ended&returnUrl=%2Fheadless%2Fdiag%2Fruns', { session: 401 })
    await vi.waitFor(() =>
      expect(attempt1.assign).toHaveBeenCalledWith('/headless/auth/sign-in?returnUrl=%2Fheadless%2Fdiag%2Fruns'),
    )

    const attempt2 = renderSignIn('host', '?state=session-ended&returnUrl=%2Fheadless%2Fdiag%2Fruns', { session: 401 })
    expect(await screen.findAllByRole('link', { name: /^Sign in with / })).toBeTruthy()
    expect(attempt2.assign).not.toHaveBeenCalled()
  })

  it('does not render the host sign-in link while /auth/info is still loading', () => {
    renderSignIn('host', '?state=signed-out', { infoResponse: () => new Promise(() => undefined) })

    expect(screen.queryByRole('link', { name: /^Sign in with / })).toBeNull()
  })

  it('auto-redirects on session-ended under StrictMode and again after a successful shell load clears the guard', async () => {
    const fetcher = vi.fn<typeof fetch>(async (input) => {
      if (String(input).endsWith('/auth/info')) {
        return Response.json({
          mode: 'host',
          enabled: true,
          signInAvailable: true,
          authenticated: false,
          canOperate: false,
        })
      }

      return new Response(JSON.stringify({}), { status: 401 })
    })
    const assign1 = vi.fn()
    const state = shellState([], { authMode: 'host', session: { authenticated: false } })

    const view1 = render(
      <StrictMode>
        <SignInPage
          state={state}
          search="?state=session-ended&returnUrl=%2Fheadless%2Fdiag"
          fetch={fetcher}
          assign={assign1}
        />
      </StrictMode>,
    )

    await vi.waitFor(() => expect(assign1).toHaveBeenCalledWith('/headless/auth/sign-in?returnUrl=%2Fheadless%2Fdiag'))
    view1.unmount()

    clearSessionEndedRedirect(state.basePath)

    const assign2 = vi.fn()
    render(
      <StrictMode>
        <SignInPage
          state={state}
          search="?state=session-ended&returnUrl=%2Fheadless%2Fdiag"
          fetch={fetcher}
          assign={assign2}
        />
      </StrictMode>,
    )

    await vi.waitFor(() => expect(assign2).toHaveBeenCalledWith('/headless/auth/sign-in?returnUrl=%2Fheadless%2Fdiag'))
  })
})
