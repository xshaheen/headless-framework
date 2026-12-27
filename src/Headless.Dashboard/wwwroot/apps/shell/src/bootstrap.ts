export const stateElementId = 'headless-dashboard-state'

export type Permission = 'view' | 'operate'

export interface BootstrapRoute {
  path: string
  /** The route chunk's absolute URL. */
  chunk?: string
}

export interface BootstrapSidebarEntry {
  id: string
  label: string
  /** The route the entry opens, relative to its section's module, with an optional query. */
  route: string
  icon?: string | null
  /** The colour role of the entry's state dot. */
  state?: string | null
  /** The key of the entry's count in its product's counts answer. */
  countKey?: string | null
  requires?: Permission | null
}

export interface BootstrapSidebarSection {
  /** The module that declares the section; each entry's route is relative to it. */
  module: string
  label?: string | null
  entries: BootstrapSidebarEntry[]
}

/** One product tab: the modules that join it and its sidebar, both in registration order. */
export interface BootstrapProduct {
  id: string
  label: string
  /** `true` when the product serves development only, such as the Dev inbox; its tab carries a `DEV` badge. */
  developmentOnly?: true
  modules: string[]
  sections: BootstrapSidebarSection[]
}

export interface BootstrapCommand {
  id: string
  label: string
  requires?: Permission | null
}

export interface BootstrapRefusal {
  builtAgainst?: string | null
  shellSdkVersion: string
  message: string
}

export interface BootstrapModule {
  id: string
  displayName: string
  canOperate: boolean
  /** Whether the user may read the module's stored payloads; a module without a payload policy follows view. */
  canReadPayload: boolean
  /** The entry chunk's absolute URL; absent for a refused module. */
  entry?: string
  css: string[]
  routes: BootstrapRoute[]
  /** The static fields of each object kind; the route to an object needs the module's entry. */
  objectKinds?: Record<string, unknown>
  commands: BootstrapCommand[]
  events: string[]
  refusal?: BootstrapRefusal
}

export type AuthMode = 'anonymous' | 'basic' | 'apiKey' | 'host'

/** The page state the server inlines, so the first render needs no API round trip. */
export interface BootstrapState {
  basePath: string
  apiBase: string
  streamUrl: string
  sdkVersion: string
  authMode: AuthMode
  session: { authenticated: boolean; name?: string | null }
  traceLinkTemplate?: string
  modules: BootstrapModule[]
  /** The products of the listed modules, in the dashboard's product order. */
  products: BootstrapProduct[]
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isAuthMode(value: unknown): value is AuthMode {
  return value === 'anonymous' || value === 'basic' || value === 'apiKey' || value === 'host'
}

function isPermission(value: unknown): value is Permission | null | undefined {
  return value === undefined || value === null || value === 'view' || value === 'operate'
}

function isOptionalString(value: unknown): value is string | null | undefined {
  return value === undefined || value === null || typeof value === 'string'
}

function isSidebarEntry(value: unknown): value is BootstrapSidebarEntry {
  return (
    isRecord(value) &&
    typeof value.id === 'string' &&
    typeof value.label === 'string' &&
    typeof value.route === 'string' &&
    isOptionalString(value.icon) &&
    isOptionalString(value.state) &&
    isOptionalString(value.countKey) &&
    isPermission(value.requires)
  )
}

function isSidebarSection(value: unknown): value is BootstrapSidebarSection {
  return (
    isRecord(value) &&
    typeof value.module === 'string' &&
    isOptionalString(value.label) &&
    Array.isArray(value.entries) &&
    value.entries.every(isSidebarEntry)
  )
}

/** The server sends `developmentOnly` only when it is true, so any other value leaves the product an ordinary one. */
function readProduct(value: unknown): BootstrapProduct | undefined {
  return isRecord(value) &&
    typeof value.id === 'string' &&
    typeof value.label === 'string' &&
    Array.isArray(value.modules) &&
    value.modules.every((id) => typeof id === 'string') &&
    Array.isArray(value.sections) &&
    value.sections.every(isSidebarSection)
    ? {
        id: value.id,
        label: value.label,
        ...(value.developmentOnly === true ? { developmentOnly: true } : {}),
        modules: value.modules,
        sections: value.sections,
      }
    : undefined
}

function isCommand(value: unknown): value is BootstrapCommand {
  return (
    isRecord(value) && typeof value.id === 'string' && typeof value.label === 'string' && isPermission(value.requires)
  )
}

function isRoute(value: unknown): value is BootstrapRoute {
  return (
    isRecord(value) && typeof value.path === 'string' && (value.chunk === undefined || typeof value.chunk === 'string')
  )
}

function isRefusal(value: unknown): value is BootstrapRefusal {
  return (
    isRecord(value) &&
    typeof value.shellSdkVersion === 'string' &&
    typeof value.message === 'string' &&
    (value.builtAgainst === undefined || value.builtAgainst === null || typeof value.builtAgainst === 'string')
  )
}

function arrayOf<T>(value: unknown, check: (item: unknown) => item is T): T[] | undefined {
  if (value === undefined || value === null) {
    return []
  }

  return Array.isArray(value) && value.every(check) ? value : undefined
}

function readModule(value: unknown): BootstrapModule | undefined {
  if (!isRecord(value) || typeof value.id !== 'string' || typeof value.displayName !== 'string') {
    return undefined
  }

  const routes = arrayOf(value.routes, isRoute)
  const commands = arrayOf(value.commands, isCommand)
  const css = arrayOf(value.css, (item): item is string => typeof item === 'string')
  const events = arrayOf(value.events, (item): item is string => typeof item === 'string')

  if (!routes || !commands || !css || !events) {
    return undefined
  }

  if (value.refusal !== undefined && value.refusal !== null && !isRefusal(value.refusal)) {
    return undefined
  }

  return {
    id: value.id,
    displayName: value.displayName,
    canOperate: value.canOperate === true,
    canReadPayload: value.canReadPayload === true,
    entry: typeof value.entry === 'string' ? value.entry : undefined,
    css,
    routes,
    objectKinds: isRecord(value.objectKinds) ? value.objectKinds : undefined,
    commands,
    events,
    refusal: isRefusal(value.refusal) ? value.refusal : undefined,
  }
}

function readState(value: unknown): BootstrapState | undefined {
  if (!isRecord(value) || !isRecord(value.session) || !Array.isArray(value.modules)) {
    return undefined
  }

  const { basePath, apiBase, streamUrl, sdkVersion, authMode, session, traceLinkTemplate } = value

  if (
    typeof basePath !== 'string' ||
    typeof apiBase !== 'string' ||
    typeof streamUrl !== 'string' ||
    typeof sdkVersion !== 'string' ||
    !isAuthMode(authMode) ||
    typeof session.authenticated !== 'boolean'
  ) {
    return undefined
  }

  const modules = value.modules.map(readModule)
  const products =
    value.products == null ? [] : Array.isArray(value.products) ? value.products.map(readProduct) : undefined

  if (
    !modules.every((module): module is BootstrapModule => module !== undefined) ||
    !products?.every((product): product is BootstrapProduct => product !== undefined)
  ) {
    return undefined
  }

  return {
    basePath,
    apiBase,
    streamUrl,
    sdkVersion,
    authMode,
    session: { authenticated: session.authenticated, name: typeof session.name === 'string' ? session.name : null },
    traceLinkTemplate: typeof traceLinkTemplate === 'string' ? traceLinkTemplate : undefined,
    modules,
    products,
  }
}

export function readBootstrapState(document: Document): BootstrapState {
  const text = document.getElementById(stateElementId)?.textContent

  if (!text) {
    throw new Error(`The page has no #${stateElementId} block; the dashboard's server renders this page.`)
  }

  const state = readState(JSON.parse(text) as unknown)

  if (!state) {
    throw new Error(`The #${stateElementId} block does not hold the dashboard's page state.`)
  }

  return state
}

/** The sidebar entries one module declares, in its sections' order. */
export function moduleSidebarEntries(state: BootstrapState, moduleId: string): BootstrapSidebarEntry[] {
  return state.products.flatMap((product) =>
    product.sections.filter((section) => section.module === moduleId).flatMap((section) => section.entries),
  )
}

function fallbackFingerprint(bytes: Uint8Array) {
  // Three seeded 32-bit FNV-1a passes produce a 24-hex-character fingerprint when SubtleCrypto is unavailable over
  // plain HTTP, keeping scope names opaque and distinct across users and permissions.
  const seeds = [0x811c9dc5, 0x9e3779b9, 0x517cc1b7]

  return seeds
    .map((seed) => {
      let hash = seed >>> 0

      for (const byte of bytes) {
        hash ^= byte
        hash = Math.imul(hash, 0x01000193) >>> 0
      }

      return hash.toString(16).padStart(8, '0')
    })
    .join('')
}

/**
 * The scope of the tabs that may share one live stream: the base path plus a fingerprint of the signed-in user and
 * what they may see. A user who signs out through the host app sends this dashboard no sign-out, so a new user's tab
 * opened in the same browser must not follow a tab still holding the previous user's stream and receive events
 * formatted for that user's permissions. The fingerprint is a truncated SHA-256 (or FNV-1a outside a secure context),
 * because lock and channel names are readable by any script on the origin and must not carry the user's name.
 */
export async function streamScope(state: BootstrapState, digest: SubtleCrypto | undefined = globalThis.crypto?.subtle) {
  const identity = JSON.stringify([
    state.authMode,
    state.session.authenticated,
    state.session.name ?? null,
    state.modules.map((module) => [module.id, module.canOperate, module.canReadPayload]).sort(),
  ])
  const bytes = new TextEncoder().encode(identity)
  const fingerprint = digest
    ? [...new Uint8Array(await digest.digest('SHA-256', bytes)).slice(0, 12)]
        .map((byte) => byte.toString(16).padStart(2, '0'))
        .join('')
    : fallbackFingerprint(bytes)

  return `headless-dashboard:${state.basePath}:${fingerprint}`
}

/**
 * The channel sign-out travels on: the base path alone, with no fingerprint. Every tab at the base path shares the
 * browser's session cookie, so a sign-out ends the session for all of them, even a tab whose stream scope differs
 * because it loaded under other permissions or another display name.
 */
export function sessionChannel(state: BootstrapState) {
  return `headless-dashboard:${state.basePath}:session`
}

/** Whether the page needs a signed-in session; a dashboard without sign-in is open to everyone. */
export function isSignedIn(state: BootstrapState) {
  return state.authMode === 'anonymous' || state.session.authenticated
}

/** What `GET api/auth/info` answers: the session now, which the inlined state may predate. */
export interface AuthInfo {
  mode: string
  enabled: boolean
  /** Whether Host mode has a challenge scheme, so the sign-in page can hand off to the host's sign-in. */
  signInAvailable: boolean
  authenticated: boolean
  name?: string | null
  canOperate: boolean
  modules?: Record<string, { canView: boolean; canOperate: boolean; canReadPayload: boolean }>
}

export async function fetchAuthInfo(apiBase: string, fetcher: typeof fetch): Promise<AuthInfo> {
  const response = await fetcher(`${apiBase}/auth/info`, {
    headers: { Accept: 'application/json' },
    credentials: 'same-origin',
    cache: 'no-store',
  })

  if (!response.ok) {
    throw new Error(`The dashboard answered ${response.status} for its sign-in state.`)
  }

  const info = readAuthInfo(await response.json())

  if (!info) {
    throw new Error('The dashboard answered its sign-in state in a shape this page does not read.')
  }

  return info
}

function readAuthInfo(value: unknown): AuthInfo | undefined {
  if (!isRecord(value) || typeof value.mode !== 'string' || typeof value.authenticated !== 'boolean') {
    return undefined
  }

  let modules: AuthInfo['modules']

  if (isRecord(value.modules)) {
    modules = {}

    for (const [id, access] of Object.entries(value.modules)) {
      if (!isRecord(access) || typeof access.canView !== 'boolean' || typeof access.canOperate !== 'boolean') {
        return undefined
      }

      // A server that predates the payload permission sends none; reading it as refused keeps payloads hidden.
      modules[id] = {
        canView: access.canView,
        canOperate: access.canOperate,
        canReadPayload: access.canReadPayload === true,
      }
    }
  }

  return {
    mode: value.mode,
    enabled: value.enabled === true,
    signInAvailable: value.signInAvailable === true,
    authenticated: value.authenticated,
    name: typeof value.name === 'string' ? value.name : null,
    canOperate: value.canOperate === true,
    modules,
  }
}

/**
 * Whether the inlined state shows the same session as `info`: the same sign-in, the same modules, and the same
 * operate and payload permissions in each. A refused module's permission is not compared, because its entry never carries one.
 */
export function sessionMatches(state: BootstrapState, info: AuthInfo) {
  if (state.authMode === 'anonymous') {
    return true
  }

  if (state.session.authenticated !== info.authenticated) {
    return false
  }

  if (!info.authenticated || !info.modules) {
    return true
  }

  const viewable = Object.entries(info.modules)
    .filter(([, access]) => access.canView)
    .map(([id]) => id)
    .sort()
  const inlined = state.modules.map((module) => module.id).sort()

  if (viewable.join('\n') !== inlined.join('\n')) {
    return false
  }

  return state.modules.every((module) => {
    const access = info.modules?.[module.id]

    return (
      module.refusal || (module.canOperate === access?.canOperate && module.canReadPayload === access.canReadPayload)
    )
  })
}

export interface SettleSessionOptions {
  fetch: typeof fetch
  /** Remembers, for this tab, that the page already reloaded once. */
  storage?: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>
  reload: () => void
}

export type SessionSettlement = { status: 'reloading' } | { status: 'ready'; info?: AuthInfo }

/**
 * Compares the inlined state with the session the server reports now, and reloads the page once when they differ.
 *
 * A page loaded right after a sign-in, such as the return from an identity provider's redirect, can be rendered
 * before the browser sent the new `SameSite=Strict` cookie, so the inlined state reads signed out although the
 * session exists. One reload fixes that; the marker in session storage keeps a lasting difference from reloading in a
 * loop, and the page then renders from the inlined state.
 */
export async function settleSession(state: BootstrapState, options: SettleSessionOptions): Promise<SessionSettlement> {
  if (state.authMode === 'anonymous') {
    return { status: 'ready' }
  }

  const marker = `headless-dashboard:reloaded:${state.basePath}`
  let info: AuthInfo

  try {
    info = await fetchAuthInfo(state.apiBase, options.fetch)
  } catch {
    // Without an answer there is nothing to compare; the inlined state is the best this page knows.
    return { status: 'ready' }
  }

  const storage = options.storage

  if (sessionMatches(state, info)) {
    safely(() => storage?.removeItem(marker))
    return { status: 'ready', info }
  }

  if (safely(() => storage?.getItem(marker)) === '1') {
    safely(() => storage?.removeItem(marker))
    return { status: 'ready', info }
  }

  // Only reload when session storage actually persists the guard; otherwise a lasting mismatch would reload forever.
  const marked =
    safely(() => {
      storage?.setItem(marker, '1')
      return storage?.getItem(marker)
    }) === '1'

  if (!marked) {
    return { status: 'ready', info }
  }

  options.reload()

  return { status: 'reloading' }
}

// Storage throws in a private window or with site data blocked; the reload guard is a convenience, never a blocker.
function safely<T>(action: () => T): T | undefined {
  try {
    return action()
  } catch {
    return undefined
  }
}

/** The parts of the page's address a return URL is built from. */
export interface PageAddress {
  pathname: string
  search: string
  hash: string
}

type FragmentStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>

function fragmentKey(basePath: string) {
  return `headless-dashboard:return-fragment:${basePath}`
}

/**
 * The URL the sign-in page returns to, without the page's fragment. A fragment can hold a correlation id
 * (`/trace#ord-7`), and a return URL travels to the server in a query string, so the fragment waits in this tab's
 * session storage instead, for `restoreFragment` to put back once the page it belongs to opens again.
 */
export function returnUrlOf(basePath: string, address: PageAddress, storage?: FragmentStorage) {
  const path = `${address.pathname}${address.search}`

  if (address.hash && address.hash !== '#') {
    safely(() => storage?.setItem(fragmentKey(basePath), JSON.stringify({ path, hash: address.hash })))
  }

  return path
}

/**
 * The page's URL with the fragment `returnUrlOf` kept back, when this is the page it was kept for and the address has
 * no fragment of its own; `undefined` otherwise. The kept fragment is used once.
 */
export function restoreFragment(basePath: string, address: PageAddress, storage?: FragmentStorage) {
  const key = fragmentKey(basePath)
  const text = safely(() => storage?.getItem(key))

  if (!text) {
    return undefined
  }

  safely(() => storage?.removeItem(key))

  let kept: unknown

  try {
    kept = JSON.parse(text)
  } catch {
    return undefined
  }

  const path = `${address.pathname}${address.search}`

  return typeof kept === 'object' &&
    kept !== null &&
    'path' in kept &&
    'hash' in kept &&
    kept.path === path &&
    typeof kept.hash === 'string' &&
    !address.hash
    ? `${path}${kept.hash}`
    : undefined
}

/** The states the sign-in page explains, carried in its `state` query parameter. */
export type SignInState = 'signed-out' | 'session-ended' | 'forbidden'

/** The sign-in page's URL, returning to `returnUrl` after sign-in. */
export function signInUrl(basePath: string, options: { state?: SignInState; returnUrl?: string } = {}) {
  const query = new URLSearchParams()

  if (options.state) {
    query.set('state', options.state)
  }

  if (options.returnUrl) {
    query.set('returnUrl', options.returnUrl)
  }

  const text = query.toString()

  return `${basePath}/sign-in${text ? `?${text}` : ''}`
}

/**
 * A return URL the shell will follow: a path under the dashboard's own base path, so the sign-in page never sends
 * the operator to another site or elsewhere in the host. Anything else returns to the dashboard's home.
 */
export function safeReturnUrl(basePath: string, returnUrl: string | null | undefined) {
  const home = `${basePath}/`

  if (!returnUrl || !returnUrl.startsWith('/') || returnUrl.startsWith('//') || returnUrl.includes('\\')) {
    return home
  }

  const path = returnUrl.split(/[?#]/)[0] ?? ''

  if (path.split('/').some((segment) => segment === '.' || segment === '..' || /%2e/i.test(segment))) {
    return home
  }

  const underBase = path === basePath || path.startsWith(home) || (basePath === '' && path.startsWith('/'))

  return underBase && !path.startsWith(`${basePath}/sign-in`) ? returnUrl : home
}
