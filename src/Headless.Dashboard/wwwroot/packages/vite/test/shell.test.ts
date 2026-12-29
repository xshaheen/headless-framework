import { existsSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build, type Plugin } from 'vite'
import { describe, expect, it } from 'vitest'
import { precompress } from '../src/compress.ts'
import { isSharedSpecifier } from '../src/shared.ts'
import { englishOnlyReactAriaPlugin, sdkSpecifiers } from '../src/shell.ts'

const entryId = '\0react-aria-table-entry'

/** Bundles React Aria's table, the component whose string tables carry the most locales, and returns the output. */
async function bundleReactAriaTable(plugins: Plugin[]) {
  const entry: Plugin = {
    name: 'entry',
    resolveId: (id) => (id === entryId ? id : null),
    load: (id) => (id === entryId ? `export { Table } from 'react-aria-components'\n` : null),
  }

  const result = await build({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    logLevel: 'silent',
    plugins: [entry, ...plugins],
    build: {
      write: false,
      minify: false,
      rolldownOptions: {
        input: entryId,
        // A Vite app build drops an entry's exports, which would tree-shake the whole table away.
        preserveEntrySignatures: 'exports-only',
        external: (id) => id === 'react' || id === 'react-dom' || id.startsWith('react/') || id.startsWith('react-dom/'),
      },
    },
  })

  const outputs = Array.isArray(result) ? result : [result]

  return outputs
    .flatMap((output) => ('output' in output ? output.output : []))
    .map((file) => (file.type === 'chunk' ? file.code : ''))
    .join('\n')
}

describe('shell build', () => {
  it("keeps React Aria's English strings and drops the other locales'", async () => {
    const plain = await bundleReactAriaTable([])
    const englishOnly = await bundleReactAriaTable([englishOnlyReactAriaPlugin()])

    // Without the plugin the German table strings ship, so their absence below is the plugin's doing.
    expect(plain).toContain('aufsteigend')
    expect(englishOnly).toContain('sorted by column')
    expect(englishOnly).not.toContain('aufsteigend')
    expect(englishOnly).not.toContain('sortiert nach Spalte')
  }, 60_000)
})

describe('SDK import map', () => {
  it('maps every browser entry and leaves out the test-only ones, so no test tool ships in the shell', () => {
    const specifiers = sdkSpecifiers(fileURLToPath(new URL('../../../apps/shell', import.meta.url)))

    expect(specifiers).toContain('@headless/dashboard-sdk/components')
    expect(specifiers.filter((specifier) => specifier.includes('/testing'))).toEqual([])
    expect(isSharedSpecifier('@headless/dashboard-sdk/components')).toBe(true)
    expect(isSharedSpecifier('@headless/dashboard-sdk/testing')).toBe(false)
    expect(isSharedSpecifier('@headless/dashboard-sdk/testing/axe')).toBe(false)
  })
})

describe('precompress', () => {
  it('removes stale .br and .gz siblings when a rebuilt file shrinks below minBytes or is incompressible', () => {
    const dir = mkdtempSync(join(tmpdir(), 'headless-precompress-'))

    try {
      const file = join(dir, 'asset.js')
      writeFileSync(file, 'console.log("hello");\n'.repeat(100))
      precompress([dir])
      expect(existsSync(`${file}.br`)).toBe(true)
      expect(existsSync(`${file}.gz`)).toBe(true)

      // File shrinks below 1024 bytes: stale compressed siblings must be removed.
      writeFileSync(file, 'export const ok = 1\n')
      precompress([dir])
      expect(existsSync(`${file}.br`)).toBe(false)
      expect(existsSync(`${file}.gz`)).toBe(false)
    } finally {
      rmSync(dir, { recursive: true, force: true })
    }
  })
})
