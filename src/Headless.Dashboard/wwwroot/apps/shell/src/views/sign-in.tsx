// The React Compiler's memo caches cost this view more bytes than its rare renders save, and the shell's assets
// sit at their size budget.
'use no memo'

import { Button } from '@headless/dashboard-sdk/components'
import { useEffect, useState, type FormEvent } from 'react'
import { fetchAuthInfo, safeReturnUrl, type BootstrapState, type SignInState } from '../bootstrap.ts'

interface SignInPageProps {
  state: BootstrapState
  /** The page's query string: `state` and `returnUrl`. */
  search: string
  fetch: typeof fetch
  /** Loads `url` as a new document, so the page renders with the new session. */
  assign: (url: string) => void
}

type Phase =
  | { kind: 'checking' }
  | { kind: 'ready' }
  | { kind: 'busy' }
  | { kind: 'refused'; message: string }
  | { kind: 'forbidden'; message: string }

function isSignInState(value: string | null): value is SignInState {
  return value === 'signed-out' || value === 'session-ended' || value === 'forbidden'
}

const stateText: Record<SignInState, string> = {
  'signed-out': 'Signed out. You stay signed out until you sign in again.',
  'session-ended': 'Your session ended. Sign in again to continue.',
  forbidden: "You can't view this dashboard. Ask for access to it.",
}

async function readProblem(response: Response) {
  try {
    const body: unknown = await response.json()

    if (typeof body === 'object' && body !== null) {
      const { detail, title } = body as { detail?: unknown; title?: unknown }

      if (typeof detail === 'string' && detail) {
        return detail
      }

      if (typeof title === 'string' && title) {
        return title
      }
    }
  } catch {
    // No problem details; the caller's own text stands.
  }

  return undefined
}

function utf8Base64(text: string) {
  let binary = ''

  for (const byte of new TextEncoder().encode(text)) {
    binary += String.fromCharCode(byte)
  }

  return btoa(binary)
}

/**
 * The sign-in page at `{base}/sign-in`, the one place a signed-out operator lands. Host mode hands off to the
 * application's own sign-in, and first tries the host user already signed in there; Basic and API key take the
 * credential once, after which the browser holds only the session cookie.
 */
export function SignInPage({ state, search, fetch: fetcher, assign }: SignInPageProps) {
  const query = new URLSearchParams(search)
  const shown = query.get('state')
  const notice = isSignInState(shown) ? shown : undefined
  const returnUrl = safeReturnUrl(state.basePath, query.get('returnUrl'))
  const mode = state.authMode
  // After an explicit sign-out, nothing signs the operator in again or leaves for the host until they choose Sign in.
  const trySilently = mode === 'host' && notice === undefined
  const hostSignIn = `${state.basePath}/auth/sign-in?returnUrl=${encodeURIComponent(returnUrl)}`
  const [phase, setPhase] = useState<Phase>(trySilently ? { kind: 'checking' } : { kind: 'ready' })
  const [signInAvailable, setSignInAvailable] = useState<boolean | undefined>(undefined)
  const [userName, setUserName] = useState('')
  const [password, setPassword] = useState('')
  const [apiKey, setApiKey] = useState('')

  async function exchange(authorization?: string) {
    const headers: Record<string, string> = { 'X-Requested-With': 'XMLHttpRequest', Accept: 'application/json' }

    if (authorization) {
      headers.Authorization = authorization
    }

    return fetcher(`${state.apiBase}/auth/session`, { method: 'POST', headers, credentials: 'same-origin' })
  }

  useEffect(() => {
    if (mode !== 'host') {
      return undefined
    }

    let current = true
    const ready = () => setPhase({ kind: 'ready' })
    const available = fetchAuthInfo(state.apiBase, fetcher).then(
      (info) => info.signInAvailable,
      () => false,
    )

    if (trySilently) {
      void exchange()
        .then(
          async (response) => {
            if (response.ok) {
              return () => assign(returnUrl)
            }

            if (response.status === 403) {
              const message = (await readProblem(response)) ?? stateText.forbidden
              return () => setPhase({ kind: 'forbidden', message })
            }

            // A first visit with no host user goes on to the host's sign-in, which brings the operator back here
            // signed in; the server answers a second failed return with 401, so this never loops.
            return (await available) ? () => assign(hostSignIn) : ready
          },
          () => ready,
        )
        .then((next) => {
          if (current) {
            next()
          }
        })
    }

    void available.then((isAvailable) => {
      if (!current) {
        return
      }

      // A session that ended on its own, unlike a sign-out, goes straight back through the host's sign-in too.
      if (notice === 'session-ended' && isAvailable) {
        assign(hostSignIn)
        return
      }

      setSignInAvailable(isAvailable)
    })

    return () => {
      current = false
    }
    // Runs once per page: the sign-in page is its own document load, and its inputs never change while it shows.
  }, [])

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()

    const credential =
      mode === 'basic'
        ? userName && password
          ? `Basic ${utf8Base64(`${userName}:${password}`)}`
          : undefined
        : apiKey
          ? `Bearer ${apiKey}`
          : undefined

    if (!credential) {
      setPhase({
        kind: 'refused',
        message: mode === 'basic' ? 'Enter your user name and password.' : 'Enter the API key.',
      })
      return
    }

    setPhase({ kind: 'busy' })

    try {
      const response = await exchange(credential)

      if (response.ok) {
        assign(returnUrl)
        return
      }

      setPhase({
        kind: 'refused',
        message:
          response.status === 401
            ? mode === 'basic'
              ? 'The user name or password is wrong. Check them and try again.'
              : 'The API key is wrong. Check it and try again.'
            : ((await readProblem(response)) ??
              `Sign-in failed: the dashboard answered ${response.status}. Try again.`),
      })
    } catch {
      setPhase({ kind: 'refused', message: 'The dashboard could not be reached. Check your connection and try again.' })
    }
  }

  const forbidden =
    phase.kind === 'forbidden' ? phase.message : notice === 'forbidden' ? stateText.forbidden : undefined
  const host = typeof location === 'undefined' ? 'the application' : location.host
  // A refusal is about the credential, so each field it covers reads invalid and points at why.
  const error = phase.kind === 'refused' ? errorId : undefined

  return (
    // Outside the frame, on a dot grid, in the stored theme.
    <div className="grid min-h-dvh place-items-center bg-dot-grid px-4 py-12">
      <main
        className="flex w-[min(var(--sign-in-width),100%)] flex-col gap-5 rounded-2xl border bg-card p-7 shadow-2xl line-icons [--icon-stroke:1.5]"
        aria-labelledby="sign-in-title"
      >
        <span className="inline-flex items-center gap-2.5 type-brand [letter-spacing:-0.01em]">
          <span
            className="inline-grid size-(--field-height) place-items-center rounded-xl bg-foreground text-card"
            aria-hidden="true"
          >
            <Icon d="M4.5 3v10M11.5 3v10M4.5 8h7" />
          </span>
          headless
        </span>
        <div className="flex flex-col gap-1">
          <h1 id="sign-in-title" className="type-hero [letter-spacing:-0.015em]">
            Sign in
          </h1>
          <p className="hd-hint">
            <span className="hd-mono">{host}</span> dashboard
          </p>
        </div>
        {forbidden ? (
          <p role="alert" className={alert}>
            {forbidden}
          </p>
        ) : notice ? (
          <p role="status" className="rounded-xl bg-deep px-3 py-2.5 type-small">
            {stateText[notice]}
          </p>
        ) : null}
        {mode === 'host' ? (
          phase.kind === 'checking' ? (
            <p role="status" className="hd-hint">
              Checking for your sign-in to the application…
            </p>
          ) : signInAvailable === false ? (
            <p className={prose}>
              Your session comes from the application. Sign in there, then open the dashboard again.{' '}
              <a href="/">Go to the application</a>
            </p>
          ) : (
            <a className={`hd-btn hd-btn-primary ${go}`} href={hostSignIn}>
              {`Sign in with ${host}`}
            </a>
          )
        ) : mode === 'anonymous' ? (
          <p className={prose}>
            This dashboard needs no sign-in. <a href={`${state.basePath}/`}>Open the dashboard</a>
          </p>
        ) : (
          <form className="flex flex-col gap-3.5" onSubmit={(event) => void submit(event)} noValidate>
            {phase.kind === 'refused' ? (
              <p id={errorId} role="alert" className={alert}>
                {phase.message}
              </p>
            ) : null}
            {mode === 'basic' ? (
              <>
                <SignInField
                  label="User name"
                  error={error}
                  icon={userIcon}
                  value={userName}
                  onChange={setUserName}
                  autoComplete="username"
                />
                <SignInField
                  label="Password"
                  error={error}
                  icon={keyIcon}
                  value={password}
                  onChange={setPassword}
                  secret
                  autoComplete="current-password"
                />
              </>
            ) : (
              <SignInField
                label="API key"
                error={error}
                icon={keyIcon}
                value={apiKey}
                onChange={setApiKey}
                secret
                autoComplete="off"
              />
            )}
            <Button type="submit" variant="primary" className={go} isPending={phase.kind === 'busy'}>
              Sign in
            </Button>
          </form>
        )}
      </main>
    </div>
  )
}

const errorId = 'sign-in-error'

// The sign-in page loads on its own, so it repeats the shell's running-text measure rather than import a view for it.
const prose = 'max-w-[72ch] type-body'
const alert = 'rounded-xl border border-destructive-edge px-3 py-2.5 text-destructive'
/** The primary action, as tall as the fields above it. */
const go = 'mt-1.5 h-(--sign-in-field-height) rounded-xl type-detail no-underline'

const userIcon = 'M8 8a3 3 0 1 0 0-6a3 3 0 0 0 0 6zM3 14c0-3 2-4 5-4s5 1 5 4'
const keyIcon = 'M4 7h8v7H4zM6 7V5a2 2 0 0 1 4 0v2'

function Icon({ d }: { d: string }) {
  return (
    <svg viewBox="0 0 16 16" aria-hidden="true">
      <path d={d} />
    </svg>
  )
}

interface SignInFieldProps {
  label: string
  icon: string
  value: string
  onChange: (value: string) => void
  autoComplete: string
  /** A password or key: hidden as typed, with a Show toggle and a Caps Lock hint. */
  secret?: boolean
  /** The id of the refusal the field is invalid by, after a failed sign-in. */
  error?: string
}

/**
 * A sign-in field: a native input, so password managers and the platform treat it as one. A secret field hides what
 * is typed until Show, and says when Caps Lock is on, since a wrong case reads as a wrong password.
 */
function SignInField({ label, icon, value, onChange, autoComplete, secret, error }: SignInFieldProps) {
  const id = `sign-in-${label.toLowerCase().replace(/\s+/g, '-')}`
  const [shown, setShown] = useState(false)
  const [caps, setCaps] = useState(false)

  return (
    <div className="hd-field">
      <label className="hd-label" htmlFor={id}>
        {label}
      </label>
      <span className="input-box h-(--sign-in-field-height) rounded-xl border border-input bg-deep ps-3 pe-1.5 focus-within:ring-3 focus-within:ring-primary-soft">
        <Icon d={icon} />
        <input
          id={id}
          type={secret && !shown ? 'password' : 'text'}
          required
          autoComplete={autoComplete}
          autoCapitalize="none"
          spellCheck={false}
          aria-invalid={error ? true : undefined}
          aria-describedby={[error, secret && caps ? `${id}-caps` : undefined].filter(Boolean).join(' ') || undefined}
          value={value}
          onChange={(event) => onChange(event.currentTarget.value)}
          onKeyUp={(event) => setCaps(event.getModifierState('CapsLock'))}
          onKeyDown={(event) => setCaps(event.getModifierState('CapsLock'))}
        />
        {secret ? (
          <Button
            variant="ghost"
            aria-label={shown ? `Hide ${label.toLowerCase()}` : `Show ${label.toLowerCase()}`}
            aria-pressed={shown}
            className="aria-pressed:text-primary"
            onPress={() => setShown(!shown)}
          >
            <Icon d="M1.5 8S4 3.5 8 3.5 14.5 8 14.5 8 12 12.5 8 12.5 1.5 8 1.5 8zM8 6.5a1.5 1.5 0 1 0 0 3a1.5 1.5 0 0 0 0-3z" />
          </Button>
        ) : null}
      </span>
      {secret && caps ? (
        <span id={`${id}-caps`} className="type-small text-muted-foreground before:text-proc before:content-['⇪_']">
          Caps Lock is on
        </span>
      ) : null}
    </div>
  )
}
