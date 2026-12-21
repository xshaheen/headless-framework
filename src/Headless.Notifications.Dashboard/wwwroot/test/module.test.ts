import { describe, expect, it } from 'vitest'
import notifications from '../src/module.ts'

describe('notifications module definition', () => {
  it('serves the platform product under the notifications id', () => {
    expect(notifications.id).toBe('notifications')
    expect(notifications.product).toBe('platform')
  })

  it('shows one Notifications entry with the bell icon and the stored-sends count', () => {
    const entries = notifications.sidebar.flatMap((section) => section.entries)

    expect(entries).toEqual([
      { id: 'notifications.nav.notifications', label: 'Notifications', route: '', icon: 'bell', countKey: 'sends' },
    ])
  })

  it('loads the view as its own lazy chunk', () => {
    expect(notifications.routes.map((route) => route.path)).toEqual([''])
    expect(typeof notifications.routes[0]?.lazy).toBe('function')
  })

  it('opens a send in the list by its GUID', () => {
    expect(notifications.objectKinds['notification-send'].route('01950000-0000-7000-8000-000000000001')).toBe(
      '?open=01950000-0000-7000-8000-000000000001',
    )
  })
})
