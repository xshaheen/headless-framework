import { screen } from '@testing-library/react'
import { axeViolations } from '@headless/dashboard-sdk/testing/axe'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  acmeCancelledEmail,
  acmeFailedSms,
  acmeSentEmail,
  globexDeniedEmail,
  hostUnknownPush,
  now,
  open,
} from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

describe('notifications accessibility', () => {
  const fake = { sends: [acmeSentEmail, acmeFailedSms, hostUnknownPush, globexDeniedEmail, acmeCancelledEmail] }

  it.each(['', `?open=${encodeURIComponent(acmeFailedSms.id)}`, `?open=${encodeURIComponent(acmeCancelledEmail.id)}`])(
    'the list at "%s" breaks no WCAG A or AA rule axe checks',
    async (path) => {
      open(fake, { path })

      await screen.findByRole('grid')
      await screen.findAllByRole('row', { name: /orders\.shipped/ })
      expect(await axeViolations()).toEqual([])
    },
  )

  it('the empty list breaks no rule', async () => {
    open({ sends: [] })

    await screen.findByText('No notification sends yet')
    expect(await axeViolations()).toEqual([])
  })

  it('the failed list breaks no rule', async () => {
    open({ failure: { status: 503, message: 'The notification ledger store is unavailable.' } })

    await screen.findAllByRole('alert')
    expect(await axeViolations()).toEqual([])
  })
})
