import { defineModule } from '@headless/dashboard-sdk'

export default defineModule({
  id: 'notifications',
  product: 'platform',
  // `sends` is the total number of stored sends the module's counts answer serves, capped at 10,000 per status.
  sidebar: [
    {
      label: 'Operations',
      entries: [
        { id: 'notifications.nav.notifications', label: 'Notifications', route: '', icon: 'bell', countKey: 'sends' },
      ],
    },
  ],
  routes: [{ path: '', lazy: () => import('./views/notifications.tsx') }],
  objectKinds: {
    'notification-send': { route: (id: string) => `?open=${encodeURIComponent(id)}` },
  },
})
