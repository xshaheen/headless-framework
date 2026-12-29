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
const limited = jobFunction({
  name: 'billing.limit',
  requestType: 'Billing.LimitRequest',
  requestSchema: {
    type: 'object',
    // What long.MaxValue becomes once the browser has parsed it.
    properties: { ceiling: { type: 'integer', default: 9223372036854776000 } },
  },
})
const defaulted = jobFunction({
  name: 'billing.notify',
  requestType: 'Billing.NotifyRequest',
  requestSchema: {
    type: 'object',
    properties: {
      amount: { type: 'number' },
      attempts: { type: 'integer', default: 3 },
      notify: { type: 'boolean' },
      override: { type: ['object', 'null'], properties: { force: { type: 'boolean', default: true } } },
      urgent: { type: 'boolean' },
    },
    required: ['urgent'],
  },
})
const recursive = jobFunction({
  name: 'billing.tree',
  requestType: 'Billing.TreeRequest',
  requestSchema: { $ref: '#/$defs/Node', $defs: { Node: { type: 'object', properties: {} } } },
})
const functions = [typed, unshaped, requestless, mapped, defaulted, limited, recursive]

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

  it('sends what the fields show: schema defaults, a required box, and nothing for what is not set', async () => {
    const { actor, form, submitted } = await addJob('billing.notify')

    await actor.type(within(form).getByRole('textbox', { name: /amount/ }), '1.50')
    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    await waitFor(() => expect(submitted()).toBeTruthy())
    expect((submitted() as { request: unknown }).request).toEqual({ amount: 1.5, attempts: 3, urgent: false })
  })

  it('refuses a whole number it cannot send exactly', async () => {
    const { actor, form, submitted } = await addJob('billing.raw')

    await actor.type(within(form).getByRole('textbox', { name: /Arguments/ }), '{{"id": 9007199254740993}')
    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    expect(within(form).getByText('9007199254740993 cannot be sent exactly.')).toBeTruthy()
    expect(submitted()).toBeUndefined()
  })

  it.each(['12345678901234567.89', '1e400', '1e-400'])(
    'refuses %s, which would reach the job changed',
    async (typed) => {
      const { actor, form, submitted } = await addJob('billing.raw')

      await actor.type(within(form).getByRole('textbox', { name: /Arguments/ }), `{{"id": ${typed}}`)
      await actor.click(within(form).getByRole('button', { name: 'Create job' }))

      expect(within(form).getByText(`${typed} cannot be sent exactly.`)).toBeTruthy()
      expect(submitted()).toBeUndefined()
    },
  )

  it('keeps the typed field while a whole number grows past what it can send', async () => {
    const { actor, form, submitted } = await addJob('billing.invoice')
    const invoice = within(form).getByRole('textbox', { name: /invoiceId/ }) as HTMLInputElement

    await actor.type(invoice, '10000000000000000')
    await actor.click(within(form).getByRole('button', { name: 'Create job' }))

    expect(invoice.isConnected).toBe(true)
    expect(invoice.value).toBe('10000000000000000')
    expect(invoice.getAttribute('aria-invalid')).toBe('true')
    expect(submitted()).toBeUndefined()
  })

  it('leaves out a default it cannot send exactly, so the job keeps its own', async () => {
    const { form } = await addJob('billing.limit')

    expect((within(form).getByRole('textbox', { name: /ceiling/ }) as HTMLInputElement).value).toBe('')
    expect(within(form).queryByRole('alert')).toBeNull()
  })

  it('stays in Raw JSON for a member the schema does not name', async () => {
    const { actor, form } = await addJob('billing.invoice')

    await actor.click(within(form).getByRole('button', { name: 'Raw JSON' }))
    const raw = within(form).getByRole('textbox', { name: /Arguments/ }) as HTMLTextAreaElement
    await actor.clear(raw)
    await actor.type(raw, '{{"InvoiceId": 5}')
    await actor.click(within(form).getByRole('button', { name: 'Form' }))

    expect(within(form).getByRole('alert').textContent).toContain('the form cannot show')
    expect(raw.value).toBe('{"InvoiceId": 5}')
  })

  it('drops the old fields’ values when the function changes', async () => {
    const { actor, form } = await addJob('billing.invoice')

    await actor.type(within(form).getByRole('textbox', { name: /invoiceId/ }), '7')
    await actor.selectOptions(within(form).getByRole('combobox', { name: 'Function' }), 'billing.raw')

    expect((within(form).getByRole('textbox', { name: /Arguments/ }) as HTMLTextAreaElement).value).toBe('')
  })

  it('takes raw JSON for a type that holds itself', async () => {
    const { form } = await addJob('billing.tree')

    expect(within(form).getByRole('textbox', { name: /Arguments \(JSON\)/ })).toBeTruthy()
    expect(within(form).queryByRole('button', { name: 'Form' })).toBeNull()
  })

  it('keeps unreadable JSON as typed and stays in Raw JSON', async () => {
    const { actor, form } = await addJob('billing.invoice')

    await actor.click(within(form).getByRole('button', { name: 'Raw JSON' }))
    const raw = within(form).getByRole('textbox', { name: /Arguments/ }) as HTMLTextAreaElement
    await actor.clear(raw)
    await actor.type(raw, '{{"invoiceId":')
    await actor.click(within(form).getByRole('button', { name: 'Form' }))

    expect(raw.value).toBe('{"invoiceId":')
    expect(within(form).getByRole('alert').textContent).toContain('Arguments must be JSON')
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
    expect(within(preview).getByRole('heading', { name: 'Request' })).toBeTruthy()
    expect(within(preview).getByText('Schema')).toBeTruthy()
    expect(within(preview).getByText('Example')).toBeTruthy()
    expect(preview.textContent).toContain('"invoiceId"')
  })
})
