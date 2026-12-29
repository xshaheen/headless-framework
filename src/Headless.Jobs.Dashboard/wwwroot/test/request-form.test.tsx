import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { restoreRealTimers } from '@headless/dashboard-sdk/testing/timers'
import { axeViolations } from '@headless/dashboard-sdk/testing/axe'
import { jobFunction, now, open, user } from './fake-server.ts'

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(now)
})

afterEach(async () => {
  await restoreRealTimers()
  localStorage.clear()
})

const schema = {
  $schema: 'https://json-schema.org/draft/2020-12/schema',
  type: 'object',
  properties: {
    express: { type: 'boolean' },
    invoiceId: { type: 'integer' },
    lines: {
      type: 'array',
      items: { type: 'object', properties: { sku: { type: 'string' } }, required: ['sku'] },
    },
    priority: {
      oneOf: [
        { const: 0, title: 'Low' },
        { const: 1, title: 'High' },
      ],
    },
  },
  required: ['invoiceId', 'priority'],
}

const typed = jobFunction({
  name: 'billing.invoice',
  requestType: 'Billing.InvoiceRequest',
  requestSchema: schema,
  requestExample: { invoiceId: 42, priority: 1, express: true, lines: [{ sku: 'A-1' }] },
})
const unshaped = jobFunction({ name: 'billing.raw', requestType: 'Billing.RawRequest' })
const requestless = jobFunction({ name: 'billing.sweep' })
const mapped = jobFunction({
  name: 'billing.label',
  requestType: 'Billing.LabelRequest',
  requestSchema: {
    type: 'object',
    properties: { labels: { type: 'object', additionalProperties: { type: 'string' } } },
  },
  requestExample: { labels: { team: 'billing' } },
})
const functions = [typed, unshaped, requestless, mapped]

/** The add form for one time job, with the chosen function; `refusal` answers its submit. */
async function addJob(name: string, refusal?: DashboardApiError) {
  const actor = user()
  const view = open(
    {
      functions,
      extra: (request) => {
        if (request.method === 'POST' && request.path === 'jobs/time-jobs') {
          if (refusal) {
            throw refusal
          }

          return { id: 'a0000000-0000-0000-0000-00000000000c' }
        }

        return undefined
      },
    },
    { path: 'runs?create=time-job' },
  )

  const form = await screen.findByRole('region', { name: 'Add time job' })
  await within(form).findByRole('option', { name })
  await actor.selectOptions(within(form).getByRole('combobox', { name: 'Function' }), name)

  const submitted = () => view.requests.find((request) => request.method === 'POST')?.body

  return { actor, form, submitted }
}

describe('jobs request form', () => {
  it('draws typed fields from the schema and sends what they hold', async () => {
    const { actor, form, submitted } = await addJob('billing.invoice')

    await actor.type(within(form).getByRole('textbox', { name: /invoiceId/ }), '7')
    await actor.selectOptions(within(form).getByRole('combobox', { name: /priority/ }), 'High')
    await actor.click(within(form).getByRole('button', { name: 'Add to lines' }))
    await actor.type(within(form).getByRole('textbox', { name: /lines\[0\]\.sku/ }), 'B-2')
    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    await waitFor(() => expect(submitted()).toBeTruthy())
    expect((submitted() as { request: unknown }).request).toEqual({
      invoiceId: 7,
      priority: 1,
      lines: [{ sku: 'B-2' }],
    })
  })

  it('refuses the submit while a required field is empty, and says which', async () => {
    const { actor, form, submitted } = await addJob('billing.invoice')

    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    expect(
      within(form)
        .getByRole('textbox', { name: /invoiceId/ })
        .getAttribute('aria-invalid'),
    ).toBe('true')
    expect(
      within(form)
        .getByRole('combobox', { name: /priority/ })
        .getAttribute('aria-invalid'),
    ).toBe('true')
    expect(submitted()).toBeUndefined()
  })

  it('fills the example and sends it', async () => {
    const { actor, form, submitted } = await addJob('billing.invoice')

    await actor.click(within(form).getByRole('button', { name: 'Fill example' }))
    expect((within(form).getByRole('textbox', { name: /lines\[0\]\.sku/ }) as HTMLInputElement).value).toBe('A-1')
    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    await waitFor(() => expect(submitted()).toBeTruthy())
    expect((submitted() as { request: unknown }).request).toEqual(typed.requestExample)
  })

  it('replaces a hand-typed dictionary with the example', async () => {
    const { actor, form } = await addJob('billing.label')
    const labels = within(form).getByRole('textbox', { name: /labels/ }) as HTMLTextAreaElement

    await actor.type(labels, '{{"a":"b"}')
    await actor.click(within(form).getByRole('button', { name: 'Fill example' }))

    expect(labels.value).toBe('{"team":"billing"}')
  })

  it('keeps unreadable JSON as typed and stays in Raw JSON', async () => {
    const { actor, form } = await addJob('billing.invoice')

    await actor.click(within(form).getByRole('button', { name: 'Raw JSON' }))
    const raw = within(form).getByRole('textbox', { name: /Arguments/ }) as HTMLTextAreaElement
    await actor.clear(raw)
    await actor.type(raw, '{{"invoiceId":')
    await actor.click(within(form).getByRole('button', { name: 'Form' }))

    expect(raw.value).toBe('{"invoiceId":')
    expect(raw.getAttribute('aria-invalid')).toBe('true')
    expect(within(form).queryByRole('textbox', { name: /invoiceId/ })).toBeNull()
  })

  it('types JSON for a request the server gives no schema for', async () => {
    const { form } = await addJob('billing.raw')

    expect(within(form).getByRole('textbox', { name: /Arguments \(JSON\)/ })).toBeTruthy()
    expect(within(form).queryByRole('button', { name: 'Fill example' })).toBeNull()
  })

  it('asks for no arguments from a function that takes none', async () => {
    const { actor, form, submitted } = await addJob('billing.sweep')

    expect(within(form).queryByRole('textbox', { name: /Arguments/ })).toBeNull()
    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    await waitFor(() => expect(submitted()).toBeTruthy())
    expect(submitted()).not.toHaveProperty('request')
  })

  it('shows a refused step’s message on that step', async () => {
    const message = 'The request does not match the argument type.'
    const { actor, form } = await addJob(
      'billing.sweep',
      new DashboardApiError(400, 'Invalid', { 'children[0].request': [message] }),
    )

    await actor.click(within(form).getByRole('button', { name: 'Chain' }))
    const chain = await screen.findByRole('region', { name: 'Add chain' })
    await actor.click(within(chain).getByRole('button', { name: 'Add step' }))
    await actor.selectOptions(within(chain).getAllByRole('combobox', { name: 'Function' })[1]!, 'billing.raw')
    await actor.click(within(chain).getByRole('button', { name: 'Create chain' }))

    const raw = await within(chain).findByRole('textbox', { name: /Arguments/ })
    await waitFor(() => expect(raw.getAttribute('aria-invalid')).toBe('true'))
    expect(within(chain).getByText(message)).toBeTruthy()
  })

  it('breaks no WCAG A or AA rule axe checks', async () => {
    const { actor, form } = await addJob('billing.invoice')
    await actor.click(within(form).getByRole('button', { name: 'Fill example' }))

    // Scoped to the form: React Aria's announcer leaves unnamed nodes in the body from earlier selections.
    expect(await axeViolations(form)).toEqual([])
  })

  it('previews the schema and example on the function’s page', async () => {
    open({ functions }, { path: 'functions/billing.invoice' })

    const preview = await screen.findByRole('region', { name: 'Request' })
    expect(within(preview).getByRole('heading', { name: 'Schema' })).toBeTruthy()
    expect(within(preview).getByRole('heading', { name: 'Example' })).toBeTruthy()
    expect(preview.textContent).toContain('"invoiceId"')
  })
})
