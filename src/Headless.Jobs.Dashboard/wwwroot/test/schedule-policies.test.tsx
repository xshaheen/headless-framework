import { screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import type { SchedulePolicy } from '../src/cron.ts'
import { now, open, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

function policy(overrides: Partial<SchedulePolicy> = {}): SchedulePolicy {
  return {
    name: 'office-hours',
    timeZoneId: 'Africa/Cairo',
    allowedDaysOfWeek: ['Sunday', 'Monday'],
    timeWindows: [{ start: '09:00:00', end: '17:00:00' }],
    excludedDates: ['2026-11-12'],
    excludedAnnualDates: [],
    dateProviderNames: [],
    providedExcludedDates: [],
    requiredPolicyNames: [],
    excludedPolicyNames: [],
    version: 1,
    definedInCode: false,
    cronJobs: [],
    referencingPolicyNames: [],
    ...overrides,
  }
}

describe('jobs schedule policies', () => {
  it('lists each policy with its zone and where it was declared', async () => {
    open(
      { schedulePolicies: [policy(), policy({ name: 'holidays', definedInCode: true })] },
      { path: 'schedule-policies' },
    )

    const holidays = await screen.findByRole('row', { name: /holidays/ })
    expect(holidays.textContent).toContain('Africa/Cairo')
    expect(holidays.textContent).toContain('Defined in code')
    expect(screen.getByRole('row', { name: /office-hours/ }).textContent).toContain('Created at run time')
  })

  it('shows a policy page with its calendar and keeps delete disabled for a policy defined in code', async () => {
    open({ schedulePolicies: [policy({ definedInCode: true })] }, { path: 'schedule-policies/office-hours' })

    const panel = await screen.findByRole('region', { name: 'Schedule policy office-hours' })
    expect(panel.textContent).toContain('Sunday, Monday')
    expect(panel.textContent).toContain('09:00:00 to 17:00:00')
    const remove = await within(panel).findByRole('button', { name: 'Delete' })
    await vi.waitFor(() => expect(remove.getAttribute('aria-disabled')).toBe('true'))
  })

  it('says so when the policy no longer exists', async () => {
    open({}, { path: 'schedule-policies/gone' })

    expect(await screen.findByText('This schedule policy no longer exists.')).toBeTruthy()
  })

  it('previews and creates a recurring job under the chosen policy', async () => {
    const actor = user()
    const view = open(
      {
        schedulePolicies: [policy()],
        extra: (request) =>
          request.method === 'POST' && request.path === 'jobs/cron-jobs'
            ? { id: 'c0000000-0000-0000-0000-00000000000c' }
            : undefined,
      },
      { path: 'cron-jobs' },
    )

    await actor.click(await screen.findByRole('button', { name: 'Add recurring job' }))
    const form = await screen.findByRole('region', { name: 'Add recurring job' })
    await actor.selectOptions(within(form).getByRole('combobox', { name: 'Function' }), 'billing.charge')
    await actor.type(within(form).getByRole('textbox', { name: /Expression/ }), '0 2 * * *')
    await actor.selectOptions(within(form).getByRole('combobox', { name: /Schedule policy/ }), 'office-hours')
    await vi.waitFor(() =>
      expect(
        view.requests.some(
          (request) => request.path === 'jobs/cron-preview' && request.query?.schedulePolicy === 'office-hours',
        ),
      ).toBe(true),
    )
    await actor.click(within(form).getByRole('button', { name: 'Create recurring job' }))

    await vi.waitFor(() =>
      expect(
        view.requests.find((request) => request.method === 'POST' && request.path === 'jobs/cron-jobs')?.body,
      ).toMatchObject({ schedulePolicyName: 'office-hours' }),
    )
  })
})
