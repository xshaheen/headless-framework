import { describe, expect, it, vi } from 'vitest'
import {
  fetchAuthInfo,
  isSignedIn,
  moduleSidebarEntries,
  readBootstrapState,
  restoreFragment,
  returnUrlOf,
  safeReturnUrl,
  sessionChannel,
  sessionMatches,
  settleSession,
  stateElementId,
  streamScope,
  type AuthInfo,
} from '../src/bootstrap.ts'
import { moduleManifest, shellState } from './fixtures/modules.tsx'

function fakeFetch(info: AuthInfo) {
  return vi.fn<typeof fetch>(
    async () => new Response(JSON.stringify(info), { status: 200, headers: { 'Content-Type': 'application/json' } }),
  )
}

function memoryStorage() {
  const items = new Map<string, string>()

  return {
    getItem: (key: string) => items.get(key) ?? null,
    setItem: (key: string, value: string) => void items.set(key, value),
    removeItem: (key: string) => void items.delete(key),
  }
}

const signedIn: AuthInfo = {
  mode: 'host',
  enabled: true,
  signInAvailable: true,
  authenticated: true,
  name: 'Mona Haddad',
  canOperate: true,
  modules: { diag: { canView: true, canOperate: true, canReadPayload: true } },
}

describe('bootstrap', () => {
  it('reads the inlined page state, and refuses a block that is not the dashboard state', () => {
    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify(shellState([moduleManifest('diag')]))}</script>`
    expect(readBootstrapState(document).modules[0]?.id).toBe('diag')

    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">{"basePath":"/x"}</script>`
    expect(() => readBootstrapState(document)).toThrow(/does not hold the dashboard's page state/)
  })

  it('reads the anonymous mode as signed in, and refuses a mode it does not know', () => {
    const state = shellState([], { authMode: 'anonymous', session: { authenticated: false } })
    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify(state)}</script>`
    expect(isSignedIn(readBootstrapState(document))).toBe(true)

    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify({ ...state, authMode: 'none' })}</script>`
    expect(() => readBootstrapState(document)).toThrow(/does not hold the dashboard's page state/)
  })

  it('reads each module’s payload permission, and a module the server sends without one as refused', () => {
    // A module from a server that predates the payload permission carries no flag.
    const older = Object.fromEntries(
      Object.entries(moduleManifest('legacy')).filter(([key]) => key !== 'canReadPayload'),
    )
    const state = shellState([
      moduleManifest('diag', { canReadPayload: true }),
      moduleManifest('audit', { canReadPayload: false }),
    ])
    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify({ ...state, modules: [...state.modules, older] })}</script>`

    expect(readBootstrapState(document).modules.map((module) => [module.id, module.canReadPayload])).toEqual([
      ['diag', true],
      ['audit', false],
      ['legacy', false],
    ])
  })

  it('reads each product with its sidebar, and refuses a sidebar entry without a route', () => {
    const state = shellState([moduleManifest('diag')])
    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify(state)}</script>`

    expect(readBootstrapState(document).products).toEqual(state.products)
    expect(moduleSidebarEntries(state, 'diag').map((entry) => entry.id)).toEqual(['diag.nav.runs', 'diag.nav.settings'])

    const broken = {
      ...state,
      products: [{ ...state.products[0], sections: [{ module: 'diag', entries: [{ id: 'x', label: 'X' }] }] }],
    }
    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify(broken)}</script>`
    expect(() => readBootstrapState(document)).toThrow(/does not hold the dashboard's page state/)
  })

  it('reads a development-only product as such, and any other value of the flag as an ordinary product', () => {
    const base = shellState([moduleManifest('diag')])
    const product = base.products[0]!
    const state = {
      ...base,
      products: [
        { ...product, id: 'dev-inbox', developmentOnly: true },
        { ...product, id: 'jobs' },
        { ...product, id: 'cluster', developmentOnly: 'yes' },
      ],
    }
    document.body.innerHTML = `<script type="application/json" id="${stateElementId}">${JSON.stringify(state)}</script>`

    expect(readBootstrapState(document).products.map((item) => item.developmentOnly)).toEqual([
      true,
      undefined,
      undefined,
    ])
  })

  it('reloads once when the inlined state is signed out but the server reports a session, then renders', async () => {
    const state = shellState([], { session: { authenticated: false } })
    const storage = memoryStorage()
    const reload = vi.fn()
    const fetcher = fakeFetch(signedIn)

    expect((await settleSession(state, { fetch: fetcher, storage, reload })).status).toBe('reloading')
    expect(reload).toHaveBeenCalledTimes(1)
    expect(fetcher.mock.calls[0]?.[0]).toBe('/headless/api/auth/info')

    // The reloaded page still differs: it renders instead of reloading in a loop.
    expect((await settleSession(state, { fetch: fetcher, storage, reload })).status).toBe('ready')
    expect(reload).toHaveBeenCalledTimes(1)
  })

  it('does not reload when sessionStorage is unavailable or refuses writes', async () => {
    const state = shellState([], { session: { authenticated: false } })
    const reload = vi.fn()
    const fetcher = fakeFetch(signedIn)

    expect((await settleSession(state, { fetch: fetcher, storage: undefined, reload })).status).toBe('ready')
    expect(reload).not.toHaveBeenCalled()

    const blockedStorage = {
      getItem: () => {
        throw new Error('blocked')
      },
      setItem: () => {
        throw new Error('blocked')
      },
      removeItem: () => {
        throw new Error('blocked')
      },
    }

    expect((await settleSession(state, { fetch: fetcher, storage: blockedStorage, reload })).status).toBe('ready')
    expect(reload).not.toHaveBeenCalled()
  })

  it('does not reload when the inlined state matches the server', async () => {
    const reload = vi.fn()
    const state = shellState([moduleManifest('diag')])

    expect((await settleSession(state, { fetch: fakeFetch(signedIn), storage: memoryStorage(), reload })).status).toBe(
      'ready',
    )
    expect(reload).not.toHaveBeenCalled()
  })

  it('treats a changed operate permission as a different session', () => {
    const state = shellState([moduleManifest('diag', { canOperate: false })])

    expect(sessionMatches(state, signedIn)).toBe(false)
  })

  it('reads a module the server sends without a payload permission as one whose payloads stay hidden', async () => {
    const older = { ...signedIn, modules: { diag: { canView: true, canOperate: true } } } as unknown as AuthInfo

    const info = await fetchAuthInfo('/headless/api', fakeFetch(older))

    expect(info.modules?.diag?.canReadPayload).toBe(false)
  })

  it('treats a changed payload permission as a different session', () => {
    const state = shellState([moduleManifest('diag', { canReadPayload: false })])

    expect(sessionMatches(state, signedIn)).toBe(false)
  })

  it('follows only return URLs under the base path', () => {
    expect(safeReturnUrl('/headless', '/headless/diag/runs?x=1')).toBe('/headless/diag/runs?x=1')
    expect(safeReturnUrl('/headless', 'https://evil.example/headless')).toBe('/headless/')
    expect(safeReturnUrl('/headless', '//evil.example')).toBe('/headless/')
    expect(safeReturnUrl('/headless', '/headless/../admin')).toBe('/headless/')
    expect(safeReturnUrl('/headless', '/admin')).toBe('/headless/')
  })

  it('scopes the shared stream to the signed-in user and what they may see, without naming the user', async () => {
    const mona = shellState([moduleManifest('diag', { canOperate: true })])
    const sami = shellState([moduleManifest('diag', { canOperate: true })], {
      session: { authenticated: true, name: 'Sami Nasser' },
    })
    const monaViewOnly = shellState([moduleManifest('diag', { canOperate: false })])

    const scope = await streamScope(mona)

    expect(await streamScope(shellState([moduleManifest('diag', { canOperate: true })]))).toBe(scope)
    expect(await streamScope(sami)).not.toBe(scope)
    expect(await streamScope(monaViewOnly)).not.toBe(scope)
    expect(await streamScope(shellState([moduleManifest('diag', { canReadPayload: false })]))).not.toBe(scope)
    expect(scope).toMatch(/^headless-dashboard:\/headless:[0-9a-f]{24}$/)
    expect(scope).not.toContain('Mona')
  })

  it('computes a distinct stream scope without SubtleCrypto in a non-secure HTTP context', async () => {
    const anon = shellState([moduleManifest('diag')], { authMode: 'anonymous', session: { authenticated: false } })
    const mona = shellState([moduleManifest('diag', { canOperate: true })])
    const sami = shellState([moduleManifest('diag', { canOperate: true })], {
      session: { authenticated: true, name: 'Sami Nasser' },
    })

    const subtle = Object.getOwnPropertyDescriptor(globalThis.crypto, 'subtle')
    Object.defineProperty(globalThis.crypto, 'subtle', { value: undefined, configurable: true })

    try {
      const anonScope = await streamScope(anon)
      const monaScope = await streamScope(mona)
      const samiScope = await streamScope(sami)

      expect(anonScope).toMatch(/^headless-dashboard:\/headless:[0-9a-f]{24}$/)
      expect(monaScope).toMatch(/^headless-dashboard:\/headless:[0-9a-f]{24}$/)
      expect(monaScope).not.toContain('Mona')
      expect(monaScope).not.toBe(samiScope)
      expect(anonScope).not.toBe(monaScope)
    } finally {
      if (subtle) {
        Object.defineProperty(globalThis.crypto, 'subtle', subtle)
      }
    }
  })

  it('signs every tab at the base path out on one channel, whoever loaded it', () => {
    const mona = shellState([moduleManifest('diag', { canOperate: true })])
    const sami = shellState([moduleManifest('diag', { canOperate: false })], {
      session: { authenticated: true, name: 'Sami Nasser' },
    })

    expect(sessionChannel(mona)).toBe('headless-dashboard:/headless:session')
    expect(sessionChannel(sami)).toBe(sessionChannel(mona))
  })
})

describe('the fragment a return URL leaves out', () => {
  function memoryStorage() {
    const values = new Map<string, string>()

    return {
      getItem: (key: string) => values.get(key) ?? null,
      setItem: (key: string, value: string) => void values.set(key, value),
      removeItem: (key: string) => void values.delete(key),
    }
  }

  it('returns to the page without its fragment, and puts the fragment back once on that page only', () => {
    const storage = memoryStorage()

    expect(returnUrlOf('/headless', { pathname: '/headless/trace', search: '', hash: '#ord-7' }, storage)).toBe(
      '/headless/trace',
    )
    expect(restoreFragment('/headless', { pathname: '/headless/jobs', search: '', hash: '' }, storage)).toBeUndefined()

    returnUrlOf('/headless', { pathname: '/headless/trace', search: '', hash: '#ord-7' }, storage)
    expect(restoreFragment('/headless', { pathname: '/headless/trace', search: '', hash: '' }, storage)).toBe(
      '/headless/trace#ord-7',
    )
    expect(restoreFragment('/headless', { pathname: '/headless/trace', search: '', hash: '' }, storage)).toBeUndefined()
  })

  it('returns without the fragment when storage throws, as it does in a private window', () => {
    const storage = {
      getItem: () => {
        throw new Error('blocked')
      },
      setItem: () => {
        throw new Error('blocked')
      },
      removeItem: () => {
        throw new Error('blocked')
      },
    }

    expect(returnUrlOf('/headless', { pathname: '/headless/trace', search: '', hash: '#ord-7' }, storage)).toBe(
      '/headless/trace',
    )
    expect(restoreFragment('/headless', { pathname: '/headless/trace', search: '', hash: '' }, storage)).toBeUndefined()
  })
})
