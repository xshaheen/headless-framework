import { QueryObserver, type QueryClient } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bindStreamToClient } from '../src/data/bind.ts'
import { createDashboardClient, listKey, objectKey } from '../src/data/client.tsx'
import { capCount, formatCount } from '../src/data/counts.ts'
import {
  applyChange,
  compareVersions,
  getNewRows,
  isNewerVersion,
  isNewRowsCapped,
  maxNewRows,
  mergeFetchedPage,
  showNewRows,
  type DashboardListPage,
} from '../src/data/patch.ts'
import { createFakeStream } from '../src/testing/fake-stream.ts'

interface Run {
  id: string
  version?: string
  status: string
}

function change(id: string, version: string, projection?: Record<string, unknown> | null) {
  return { module: 'diag', kind: 'run', id, topic: 'diag.run', version, projection }
}

describe('data patching', () => {
  let client: QueryClient
  const stops: (() => void)[] = []

  /** Mounts an observer, as a view would, so the query is active and refetches when invalidated. */
  async function watch(key: readonly unknown[], fetch: () => Promise<unknown>) {
    const observer = new QueryObserver(client, { queryKey: key, queryFn: fetch })
    stops.push(observer.subscribe(() => undefined))
    await vi.waitFor(() => expect(client.getQueryData(key)).toBeDefined())
  }

  beforeEach(() => {
    client = createDashboardClient()
  })

  afterEach(() => {
    stops.splice(0).forEach((stop) => stop())
    client.clear()
  })

  it('patches a list row and the cached object in place, without refetching the list', async () => {
    const fetchList = vi.fn(async (): Promise<DashboardListPage<Run>> => ({
      items: [
        { id: 'r1', version: '1', status: 'Queued' },
        { id: 'r2', version: '1', status: 'Queued' },
      ],
    }))
    await watch(listKey('diag.run', { status: 'all' }), fetchList)
    client.setQueryData(objectKey('diag.run', 'r1'), { id: 'r1', version: '1', status: 'Queued' })

    expect(applyChange(client, change('r1', '2', { status: 'Failed' }))).toBe('patched')

    const page = client.getQueryData<DashboardListPage<Run>>(
      listKey('diag.run', { status: 'all' }),
    )
    expect(page?.items).toEqual([
      { id: 'r1', version: '2', status: 'Failed' },
      { id: 'r2', version: '1', status: 'Queued' },
    ])
    expect(client.getQueryData(objectKey('diag.run', 'r1'))).toEqual({ id: 'r1', version: '2', status: 'Failed' })
    expect(fetchList).toHaveBeenCalledTimes(1)
  })

  it('ignores an event whose version is older than the cached object', () => {
    client.setQueryData(objectKey('diag.run', 'r1'), { id: 'r1', version: '10', status: 'Failed' })

    expect(applyChange(client, change('r1', '9', { status: 'Queued' }))).toBe('ignored')
    expect(applyChange(client, change('r1', '10', { status: 'Queued' }))).toBe('ignored')
    expect(client.getQueryData(objectKey('diag.run', 'r1'))).toEqual({ id: 'r1', version: '10', status: 'Failed' })
  })

  it('patches every holder older than the change when another list already holds its version', () => {
    client.setQueryData(listKey('diag.run', { status: 'failed' }), { items: [{ id: 'r1', version: '2', status: 'Failed' }] })
    client.setQueryData(listKey('diag.run', { status: 'all' }), { items: [{ id: 'r1', version: '1', status: 'Queued' }] })
    client.setQueryData(objectKey('diag.run', 'r1'), { id: 'r1', version: '1', status: 'Queued' })

    expect(applyChange(client, change('r1', '2', { status: 'Failed' }))).toBe('patched')

    expect(client.getQueryData(listKey('diag.run', { status: 'all' }))).toEqual({
      items: [{ id: 'r1', version: '2', status: 'Failed' }],
    })
    expect(client.getQueryData(objectKey('diag.run', 'r1'))).toEqual({ id: 'r1', version: '2', status: 'Failed' })
  })

  it('refetches only the holders older than a change without a projection', async () => {
    const fresh = vi.fn(async (): Promise<DashboardListPage<Run>> => ({ items: [{ id: 'r1', version: '2', status: 'Failed' }] }))
    const older = vi.fn(async (): Promise<DashboardListPage<Run>> => ({ items: [{ id: 'r1', version: '1', status: 'Queued' }] }))
    await watch(listKey('diag.run', { status: 'failed' }), fresh)
    await watch(listKey('diag.run', { status: 'all' }), older)

    expect(applyChange(client, change('r1', '2', null))).toBe('refetch')

    await vi.waitFor(() => expect(older).toHaveBeenCalledTimes(2))
    expect(fresh).toHaveBeenCalledTimes(1)
  })

  it('orders numeric versions of any length as numbers', () => {
    expect(compareVersions('10', '9')).toBe(1)
    expect(compareVersions('18446744073709551617', '18446744073709551616')).toBe(1)
    expect(compareVersions('2026-11-05T10:00:00.5Z', '2026-11-05T10:00:00.4Z')).toBe(1)
  })

  it('orders other versions ordinally, as the server does, never by locale or natural order', () => {
    // Natural order would put `v10` after `v9`, and a locale would put `a` before `B`; the server orders neither way.
    expect(compareVersions('v10', 'v9')).toBe(-1)
    expect(compareVersions('B', 'a')).toBe(-1)
    expect(compareVersions('m1:7', 'm1:7')).toBe(0)
  })

  it('treats a holder with no version as older than any version, and no version as newer than nothing', () => {
    expect(isNewerVersion('1', undefined)).toBe(true)
    expect(isNewerVersion(undefined, '1')).toBe(false)
    expect(isNewerVersion(undefined, undefined)).toBe(false)
    expect(isNewerVersion('2', '2')).toBe(false)
  })

  it('keeps a fetched row with no version over a cached patched one, since the server answered it now', async () => {
    const stream = createFakeStream()
    stream.subscribe(['diag.run'])
    stops.push(bindStreamToClient(stream, client))
    let status = 'Queued'
    const fetchList = vi.fn(async (): Promise<DashboardListPage<Run>> => ({ items: [{ id: 'r1', status }] }))
    await watch(listKey('diag.run'), async () => mergeFetchedPage(client, 'diag.run', await fetchList()))

    stream.push('change', change('r1', '5', { status: 'Failed' }))
    expect(client.getQueryData<DashboardListPage<Run>>(listKey('diag.run'))?.items[0]).toMatchObject({ version: '5' })

    status = 'Succeeded'
    stream.push('reset', {})

    await vi.waitFor(() =>
      expect(client.getQueryData<DashboardListPage<Run>>(listKey('diag.run'))?.items[0]?.status).toBe('Succeeded'),
    )
  })

  it('refetches the object when a change carries no projection', async () => {
    const fetchObject = vi.fn(async () => ({ id: 'r1', version: '1', status: 'Queued' }))
    await watch(objectKey('diag.run', 'r1'), fetchObject)

    expect(applyChange(client, change('r1', '2', null))).toBe('refetch')
    await vi.waitFor(() => expect(fetchObject).toHaveBeenCalledTimes(2))
  })

  it('counts a change no loaded list holds as a new row, and shows it on request', async () => {
    const fetchList = vi.fn(async (): Promise<DashboardListPage> => ({ items: [] }))
    await watch(listKey('diag.run'), fetchList)

    expect(applyChange(client, change('r9', '1', { status: 'Failed' }))).toBe('new')
    expect(applyChange(client, change('r9', '2', { status: 'Failed' }))).toBe('new')
    expect(getNewRows(client, 'diag.run').size).toBe(1)

    await showNewRows(client, 'diag.run')

    expect(getNewRows(client, 'diag.run').size).toBe(0)
    expect(fetchList).toHaveBeenCalledTimes(2)
  })

  it('refetches only the queries of newly added topics after subscribed', async () => {
    const stream = createFakeStream()
    stops.push(bindStreamToClient(stream, client))
    const runs = vi.fn(async () => ({ items: [] }))
    const nodes = vi.fn(async () => ({ items: [] }))
    await watch(listKey('diag.run'), runs)
    await watch(listKey('diag.node'), nodes)

    stream.push('subscribed', { topics: ['diag.run', 'diag.node'], added: ['diag.node'] })

    await vi.waitFor(() => expect(nodes).toHaveBeenCalledTimes(2))
    expect(runs).toHaveBeenCalledTimes(1)
  })

  it('keeps at most 500 new rows per topic, dropping the oldest and reading as capped until shown', async () => {
    await watch(listKey('diag.run'), async () => ({ items: [] }))

    for (let index = 0; index <= maxNewRows; index++) {
      applyChange(client, change(`r${index}`, '1', { status: 'Failed' }))
    }

    const rows = getNewRows(client, 'diag.run')
    expect(rows.size).toBe(maxNewRows)
    expect(rows.has('r0')).toBe(false)
    expect(rows.has(`r${maxNewRows}`)).toBe(true)
    expect(isNewRowsCapped(client, 'diag.run')).toBe(true)

    await showNewRows(client, 'diag.run')

    expect(isNewRowsCapped(client, 'diag.run')).toBe(false)
  })

  it('refetches on reset the reads no change patches, such as a node list or a series', async () => {
    const stream = createFakeStream()
    stops.push(bindStreamToClient(stream, client))
    const nodes = vi.fn(async () => [{ name: 'node-a' }])
    const series = vi.fn(async () => ({ days: [] }))
    await watch(['jobs', 'nodes'], nodes)
    await watch(['jobs', 'series', 'daily'], series)

    stream.push('reset', {})

    await vi.waitFor(() => expect(nodes).toHaveBeenCalledTimes(2))
    await vi.waitFor(() => expect(series).toHaveBeenCalledTimes(2))
  })

  it('refetches every subscribed query on reset', async () => {
    const stream = createFakeStream()
    stops.push(bindStreamToClient(stream, client))
    const runs = vi.fn(async () => ({ items: [] }))
    const run = vi.fn(async () => ({ id: 'r1' }))
    await watch(listKey('diag.run'), runs)
    await watch(objectKey('diag.run', 'r1'), run)

    stream.push('reset', {})

    await vi.waitFor(() => expect(runs).toHaveBeenCalledTimes(2))
    await vi.waitFor(() => expect(run).toHaveBeenCalledTimes(2))
  })

  it('formats a capped count with a plus', () => {
    expect(formatCount(capCount(12_345, 10_000), 'en')).toBe('10,000+')
    expect(formatCount(capCount(312, 10_000), 'en')).toBe('312')
  })

  it('records a live arrival for an active filtered list even when an inactive list or object cache holds the id', async () => {
    // Inactive All runs list and object detail cache already hold r1 as Running.
    client.setQueryData(listKey('diag.run', { status: 'all' }), {
      items: [{ id: 'r1', version: '1', status: 'Running' }],
    })
    client.setQueryData(objectKey('diag.run', 'r1'), { id: 'r1', version: '1', status: 'Running' })

    // Active Failed runs list does not contain r1.
    await watch(listKey('diag.run', { status: 'Failed' }), async (): Promise<DashboardListPage<Run>> => ({ items: [] }))

    expect(applyChange(client, change('r1', '2', { status: 'Failed' }))).toBe('patched')

    // Inactive caches were still patched AND the arrival was recorded for the active Failed list.
    expect(client.getQueryData(objectKey('diag.run', 'r1'))).toEqual({ id: 'r1', version: '2', status: 'Failed' })
    expect(getNewRows(client, 'diag.run').get('r1')).toEqual({ status: 'Failed' })
  })

  it('does not file unheld removals into newRows, does not cap arrivals, and allows same-id recreation', async () => {
    const removedVersion = '9223372036854775807'
    await watch(listKey('diag.run'), async (): Promise<DashboardListPage<Run>> => ({ items: [] }))

    for (let index = 0; index <= maxNewRows; index++) {
      applyChange(client, change(`gone-${index}`, removedVersion, null))
    }

    expect(getNewRows(client, 'diag.run').size).toBe(0)
    expect(isNewRowsCapped(client, 'diag.run')).toBe(false)

    // Removing a row that was waiting in newRows clears it from newRows.
    applyChange(client, change('r1', '2', { status: 'Failed' }))
    expect(getNewRows(client, 'diag.run').has('r1')).toBe(true)
    applyChange(client, change('r1', removedVersion, null))
    expect(getNewRows(client, 'diag.run').has('r1')).toBe(false)

    // A later recreation under the same id with a lower version is accepted as a new arrival.
    applyChange(client, change('r1', '1', { status: 'Queued' }))
    expect(getNewRows(client, 'diag.run').get('r1')).toEqual({ status: 'Queued' })
  })
})
