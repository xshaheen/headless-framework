import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { screen, waitFor, within } from '@testing-library/react'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { now, open, template, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

describe('templates view', () => {
  it('names AddDevInboxTemplates and AddHeadlessHtmlRendering when no templates are registered', async () => {
    open({ templates: [] }, { path: 'templates' })

    expect(await screen.findByText('No templates registered.')).toBeTruthy()
    expect(screen.getByText(/AddDevInboxTemplates/)).toBeTruthy()
    expect(screen.getByText(/AddHeadlessHtmlRendering/)).toBeTruthy()
  })

  it('lists registered templates with Auto/Custom plain text tags and filters them through search', async () => {
    const actor = user()
    open(
      {
        templates: [
          template({ id: 'welcome', name: 'Welcome email', category: 'Identity', plainTextSource: 'custom' }),
          template({ id: 'invoice', name: 'Invoice receipt', category: 'Billing', plainTextSource: 'derived' }),
        ],
      },
      { path: 'templates' },
    )

    const welcomeRow = await screen.findByRole('row', { name: /Welcome email/ })
    expect(within(welcomeRow).getByText('Identity')).toBeTruthy()
    expect(within(welcomeRow).getByText('Custom')).toBeTruthy()

    const invoiceRow = screen.getByRole('row', { name: /Invoice receipt/ })
    expect(within(invoiceRow).getByText('Auto')).toBeTruthy()

    await actor.type(screen.getByRole('searchbox', { name: 'Search templates' }), 'invoice')

    await waitFor(() => expect(screen.queryByRole('row', { name: /Welcome email/ })).toBeNull())
    expect(screen.getByRole('row', { name: /Invoice receipt/ })).toBeTruthy()
  })

  it('switches culture (LTR/RTL) and sample variant, updating both preview frame and text tab', async () => {
    const actor = user()
    const item = template({
      id: 'welcome',
      name: 'Welcome email',
      samples: [
        { key: 'default', label: 'Default' },
        { key: 'vip', label: 'VIP customer' },
      ],
    })
    open({ templates: [item] }, { path: 'templates?open=welcome' })

    const frame = await screen.findByTitle('Welcome email: Welcome email (en-US)')
    expect(frame.getAttribute('src')).toContain('dev-inbox/templates/welcome/html')
    expect(frame.getAttribute('src')).toContain('sample=default')
    expect(frame.getAttribute('src')).toContain('culture=en-US')

    const facts = screen.getByRole('region', { name: 'Template' })
    expect(within(facts).getByText('LTR')).toBeTruthy()
    expect(within(facts).getByText('Auto-derived from HTML')).toBeTruthy()

    // Switch culture to Arabic RTL via the segmented control
    await actor.click(screen.getByRole('button', { name: 'Arabic (ar-EG) · RTL' }))

    const rtlFrame = await screen.findByTitle('Welcome email: Welcome email (ar-EG)')
    expect(rtlFrame.getAttribute('src')).toContain('culture=ar-EG')
    expect(within(screen.getByRole('region', { name: 'Template' })).getByText('RTL')).toBeTruthy()

    // Switch sample via FilterSelect
    await actor.click(screen.getByRole('button', { name: /Default/ }))
    await actor.click(await screen.findByRole('option', { name: 'VIP customer' }))

    await waitFor(() =>
      expect(screen.getByTitle('Welcome email: Welcome email (ar-EG)').getAttribute('src')).toContain('sample=vip'),
    )

    // Switch to Text tab and verify plain text updates for selected sample and culture
    await actor.click(screen.getByRole('tab', { name: 'Text' }))
    expect(await screen.findByText('Plain text for VIP customer in ar-EG')).toBeTruthy()
  })

  it('omits the Text tab when preview returns no plain text', async () => {
    open(
      {
        templates: [
          template({ id: 'html-only', name: 'HTML only', plainTextSource: 'custom' }, (sample, culture) => ({
            id: 'html-only',
            sample,
            sampleLabel: 'Default',
            culture,
            cultureLabel: 'English (en-US)',
            formatCulture: 'en-US',
            uiCulture: 'en-US',
            direction: 'ltr',
            hasHtml: true,
            textBody: null,
            plainTextSource: null,
          })),
        ],
      },
      { path: 'templates?open=html-only' },
    )

    await screen.findByTitle(/HTML only/)
    expect(screen.queryByRole('tab', { name: 'Text' })).toBeNull()
  })

  it('shows the exception block and mounts no iframe when rendering fails', async () => {
    const broken = template({ id: 'broken', name: 'Broken email', plainTextSource: 'derived' }, (sample, culture) => ({
      id: 'broken',
      sample,
      sampleLabel: 'Default',
      culture,
      cultureLabel: 'English (en-US)',
      formatCulture: 'en-US',
      uiCulture: 'en-US',
      direction: 'ltr',
      hasHtml: false,
      renderError: {
        type: 'System.InvalidOperationException',
        message: 'Missing required model property.',
        stackTrace: '   at WelcomeEmail.BuildRenderTree() in WelcomeEmail.razor:line 12',
      },
    }))
    open({ templates: [broken] }, { path: 'templates?open=broken' })

    expect(await screen.findByText(/Missing required model property/)).toBeTruthy()
    expect(screen.getByRole('tab', { name: 'Error' })).toBeTruthy()
    expect(screen.queryByTitle(/Broken email/)).toBeNull()
  })

  it('alerts when opening an unregistered template id', async () => {
    open({ templates: [template()] }, { path: 'templates?open=unknown-template' })

    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toContain('This template is not registered.')
  })

  it('shows LoadError and suppresses SandboxedHtmlFrame when a cached preview fails on refetch', async () => {
    const actor = user()
    let enUsCalls = 0
    const flaky = template({ id: 'welcome', name: 'Welcome email' }, (sample, culture) => {
      if (culture === 'en-US') {
        enUsCalls += 1
        if (enUsCalls > 1) {
          throw new DashboardApiError(500, 'Template service unavailable')
        }
      }

      return {
        id: 'welcome',
        sample,
        sampleLabel: 'Default',
        culture,
        cultureLabel: culture === 'ar-EG' ? 'Arabic (ar-EG)' : 'English (en-US)',
        formatCulture: culture,
        uiCulture: culture,
        direction: culture === 'ar-EG' ? 'rtl' : 'ltr',
        subject: `Welcome email (${culture})`,
        hasHtml: true,
        textBody: `Text for ${culture}`,
        plainTextSource: 'derived',
      }
    })
    open({ templates: [flaky] }, { path: 'templates?open=welcome' })

    // First load caches (welcome, default, en-US) and mounts the preview iframe.
    expect(await screen.findByTitle('Welcome email: Welcome email (en-US)')).toBeTruthy()

    // Switch away to ar-EG, then switch back to en-US where the refetch now fails.
    await actor.click(screen.getByRole('button', { name: 'Arabic (ar-EG) · RTL' }))
    expect(await screen.findByTitle('Welcome email: Welcome email (ar-EG)')).toBeTruthy()

    await actor.click(screen.getByRole('button', { name: 'English (en-US) · LTR' }))

    expect(await screen.findByText('Template service unavailable')).toBeTruthy()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeTruthy()
    expect(screen.queryByTitle(/Welcome email/)).toBeNull()
  })
})
