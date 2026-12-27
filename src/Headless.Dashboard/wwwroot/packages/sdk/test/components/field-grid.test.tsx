import { act, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { ExceptionBlock } from '../../src/components/frame/exception-block.tsx'
import { FieldGrid, GridField } from '../../src/components/frame/field-grid.tsx'
import { HistoryList } from '../../src/components/frame/history-list.tsx'

function Tenant({ save }: { save: (value: string) => Promise<void> }) {
  const [stored, setStored] = useState('acme')

  return (
    <FieldGrid footnote="Counted since the last restart.">
      <GridField label="Tries">3 of 5</GridField>
      <GridField label="Correlation" span={2} action={<a href="/trace/7f2e">Open trace</a>}>
        7f2e8c04
      </GridField>
      <GridField
        label="Tenant"
        edit={{
          value: stored,
          onCommit: async (value) => {
            await save(value)
            setStored(value)
          },
        }}
      />
    </FieldGrid>
  )
}

describe('FieldGrid', () => {
  it('lays out labels over values, a long value across two columns, a mini action, and a footnote', () => {
    render(<Tenant save={vi.fn(async () => undefined)} />)

    expect(screen.getByText('Tries').nextElementSibling?.textContent).toBe('3 of 5')
    expect(screen.getByText('Correlation').parentElement?.className).toBe('hd-span-2')
    expect(screen.getByRole('link', { name: 'Open trace' })).toBeTruthy()
    expect(screen.getByText('Counted since the last restart.')).toBeTruthy()
  })

  it('commits an edited value on Enter, and shows a refusal where the operator typed', async () => {
    const user = userEvent.setup()
    const save = vi.fn(async (value: string) => {
      if (value === 'bad') {
        throw new Error('Tenant bad does not exist.')
      }
    })
    render(<Tenant save={save} />)

    const field = screen.getByRole('textbox', { name: 'Tenant' })
    await user.clear(field)
    await user.type(field, 'globex{Enter}')

    expect(save).toHaveBeenCalledExactlyOnceWith('globex')

    await user.clear(field)
    await user.type(field, 'bad{Enter}')

    expect(screen.getByRole('alert').textContent).toBe('Tenant bad does not exist.')
    expect(field.getAttribute('aria-invalid')).toBe('true')
  })

  it('clears stale errors on live updates, preserves active typing, retries on Enter, and ignores stale concurrent commits', async () => {
    const user = userEvent.setup()
    let failNext = true
    const save = vi.fn(async () => {
      if (failNext) {
        failNext = false
        throw new Error('Temporary outage')
      }
    })

    const { rerender } = render(
      <FieldGrid>
        <GridField label="Cron" edit={{ value: '0 * * * *', onCommit: save }} />
      </FieldGrid>,
    )

    const field = screen.getByRole('textbox', { name: 'Cron' }) as HTMLInputElement
    await user.clear(field)
    await user.type(field, '*/5 * * * *{Enter}')
    expect(screen.getByRole('alert').textContent).toBe('Temporary outage')

    // Pressing Enter again retries the same value after a transient error.
    await user.type(field, '{Enter}')
    expect(save).toHaveBeenCalledTimes(2)
    expect(screen.queryByRole('alert')).toBeNull()

    // Live update clears an error when unfocused, but does not overwrite unsaved typing while focused.
    failNext = true
    await user.clear(field)
    await user.type(field, 'bad-expr{Enter}')
    expect(screen.getByRole('alert').textContent).toBe('Temporary outage')

    await user.tab()
    rerender(
      <FieldGrid>
        <GridField label="Cron" edit={{ value: '0 0 * * *', onCommit: save }} />
      </FieldGrid>,
    )
    expect(field.value).toBe('0 0 * * *')
    expect(screen.queryByRole('alert')).toBeNull()
    expect(field.getAttribute('aria-invalid')).toBeNull()

    await user.click(field)
    await user.type(field, ' draft')
    rerender(
      <FieldGrid>
        <GridField label="Cron" edit={{ value: '0 1 * * *', onCommit: save }} />
      </FieldGrid>,
    )
    expect(field.value).toBe('0 0 * * * draft')

    // Server normalization: pressing Enter commits trimmed text and accepts the stored value without saving twice on blur.
    const normalizedSave = vi.fn<(next: string) => Promise<void>>(async () => undefined)
    let setStored!: (next: string) => void

    function NormalizedField() {
      const [stored, updateStored] = useState('initial')
      setStored = updateStored

      return (
        <FieldGrid>
          <GridField
            label="Normalized"
            edit={{
              value: stored,
              onCommit: async (next) => {
                await normalizedSave(next)
                updateStored(next.trim())
              },
            }}
          />
        </FieldGrid>
      )
    }

    const normView = render(<NormalizedField />)
    const normInput = normView.getByRole('textbox', { name: 'Normalized' }) as HTMLInputElement
    await user.clear(normInput)
    await user.type(normInput, 'abc {Enter}')
    expect(normInput.value).toBe('abc')
    await user.tab()
    expect(normalizedSave).toHaveBeenCalledTimes(1)
    expect(setStored).toBeTypeOf('function')

    // Concurrent select commits: a slower earlier failure must not overwrite a newer commit or revert to a stale value.
    let rejectFirst!: (reason: Error) => void
    let resolveSecond!: () => void
    let calls = 0
    const saveZone = vi.fn(
      () =>
        new Promise<void>((resolve, reject) => {
          calls += 1

          if (calls === 1) {
            rejectFirst = reject
          } else {
            resolveSecond = resolve
          }
        }),
    )

    const zoneView = render(
      <FieldGrid>
        <GridField
          label="Zone"
          edit={{
            value: 'UTC',
            options: [
              { value: 'UTC', label: 'UTC' },
              { value: 'Africa/Cairo', label: 'Africa/Cairo' },
              { value: 'Europe/Berlin', label: 'Europe/Berlin' },
            ],
            onCommit: saveZone,
          }}
        />
      </FieldGrid>,
    )

    const select = zoneView.getByRole('combobox', { name: 'Zone' }) as HTMLSelectElement
    await user.selectOptions(select, 'Africa/Cairo')
    await user.selectOptions(select, 'Europe/Berlin')

    await act(async () => {
      resolveSecond()
      await Promise.resolve()
    })
    zoneView.rerender(
      <FieldGrid>
        <GridField
          label="Zone"
          edit={{
            value: 'Europe/Berlin',
            options: [
              { value: 'UTC', label: 'UTC' },
              { value: 'Africa/Cairo', label: 'Africa/Cairo' },
              { value: 'Europe/Berlin', label: 'Europe/Berlin' },
            ],
            onCommit: saveZone,
          }}
        />
      </FieldGrid>,
    )

    await act(async () => {
      rejectFirst(new Error('Stale Cairo error'))
      await Promise.resolve()
    })

    expect(select.value).toBe('Europe/Berlin')
    expect(zoneView.queryByRole('alert')).toBeNull()
  })
})

describe('HistoryList', () => {
  it('lists each event with its time, state, and note under its heading', () => {
    render(
      <HistoryList
        label="History"
        items={[
          { time: '14:20:01', tone: 'enq', state: 'Queued' },
          { time: '14:20:03', tone: 'fail', state: 'Failed', note: 'attempt 3 of 3' },
        ]}
      />,
    )

    const rows = screen.getAllByRole('listitem')
    expect(screen.getByRole('region', { name: 'History' })).toBeTruthy()
    expect(rows.map((row) => row.textContent)).toEqual(['14:20:01Queued', '14:20:03Failed attempt 3 of 3'])
  })
})

describe('ExceptionBlock', () => {
  const stack = ['at Billing.Charge()', 'at Billing.Run()', 'at Jobs.Runner.Run()', 'at Jobs.Host.Loop()'].join('\n')

  it('shows the first lines until Full stack, and copies the whole exception', async () => {
    const user = userEvent.setup()
    const writeText = vi.fn(async () => undefined)
    vi.stubGlobal('navigator', { ...navigator, clipboard: { writeText } })
    render(<ExceptionBlock type="System.TimeoutException" message="The charge timed out." stack={stack} />)

    const shown = () => document.querySelector('pre')!.textContent
    expect(shown()).not.toContain('Jobs.Host.Loop')

    await user.click(screen.getByRole('button', { name: 'Full stack' }))

    expect(screen.getByRole('button', { name: 'Full stack' }).getAttribute('aria-expanded')).toBe('true')
    expect(shown()).toContain('   at Jobs.Host.Loop()')

    await user.click(screen.getByRole('button', { name: 'Copy exception' }))

    // The stack as stored, not the re-indented lines the block shows.
    expect(writeText).toHaveBeenCalledExactlyOnceWith(`System.TimeoutException: The charge timed out.\n${stack}`)
    vi.unstubAllGlobals()
  })

  it('offers no Full stack when every line already shows', () => {
    render(
      <ExceptionBlock
        type="System.InvalidOperationException"
        message="No handler."
        stack={'at Billing.Charge()\nat Billing.Run()'}
      />,
    )

    expect(screen.queryByRole('button', { name: 'Full stack' })).toBeNull()
  })

  it('shows an inner exception as its own line, not as a frame', () => {
    const nested = [
      'at Billing.Charge()',
      'TimeoutException: The gateway did not answer.',
      'at Gateway.Send()',
      '--- End of inner exception stack trace ---',
    ].join('\n')
    render(<ExceptionBlock type="System.InvalidOperationException" message="Charge failed." stack={nested} />)

    expect(screen.getByText(/Charge failed/).closest('pre')?.textContent).toBe(
      'System.InvalidOperationException: Charge failed.\n   at Billing.Charge()\nTimeoutException: The gateway did not answer.\n   at Gateway.Send()',
    )
  })

  it('colours the type a typeless message starts with, as a served type', () => {
    render(<ExceptionBlock message="TimeoutException: The gateway did not answer." stack="at Gateway.Send()" />)

    const type = screen.getByText('TimeoutException:', { exact: false, selector: 'b' })
    expect(type.className).toBe('text-destructive')
    expect(type.closest('pre')?.textContent).toBe(
      'TimeoutException: The gateway did not answer.\n   at Gateway.Send()',
    )
  })

  it('leaves a typeless message that names no type as it is', () => {
    render(<ExceptionBlock message="Lease expired: the node stopped." />)

    expect(document.querySelector('pre b')).toBeNull()
    expect(document.querySelector('pre')?.textContent).toBe('Lease expired: the node stopped.')
  })

  it('colours a real nested .NET stack: inner headings as headings, frames by part, and every line kept', async () => {
    const user = userEvent.setup()
    const writeText = vi.fn(async () => undefined)
    vi.stubGlobal('navigator', { ...navigator, clipboard: { writeText } })
    // The shape Exception.ToString() writes, Windows path and all.
    const stored = [
      ' ---> System.TimeoutException: The gateway did not answer.',
      '   at Gateway.Client.SendAsync(Request request) in C:\\src\\Gateway\\Client.cs:line 42',
      '   --- End of inner exception stack trace ---',
      '   at Billing.Charge.RunAsync[T](CancellationToken token) in /app/Billing/Charge.cs:line 7',
      'Parameter name: id',
    ].join('\n')
    render(<ExceptionBlock type="System.InvalidOperationException" message="Charge failed." stack={stored} />)
    await user.click(screen.getByRole('button', { name: 'Full stack' }))

    const pre = document.querySelector('pre')!
    expect(pre.textContent).toBe(
      [
        'System.InvalidOperationException: Charge failed.',
        '---> System.TimeoutException: The gateway did not answer.',
        '   at Gateway.Client.SendAsync(Request request) in C:\\src\\Gateway\\Client.cs:line 42',
        '--- End of inner exception stack trace ---',
        '   at Billing.Charge.RunAsync[T](CancellationToken token) in /app/Billing/Charge.cs:line 7',
        'Parameter name: id',
      ].join('\n'),
    )

    const heading = screen.getByText('System.TimeoutException:', { exact: false, selector: 'span' })
    expect(heading.className).toBe('text-destructive')
    expect(heading.textContent).toBe('System.TimeoutException: ')
    expect(screen.getByText('Gateway.Client.').className).toBe('text-syntax-key')
    expect(screen.getByText('SendAsync').className).toBe('text-syntax-method')
    expect(screen.getByText('C:\\src\\Gateway\\Client.cs').className).toBe('text-muted-foreground')
    expect(screen.getByText('42').className).toBe('text-syntax-number')
    expect(screen.getByText('RunAsync[T]').className).toBe('text-syntax-method')
    expect(screen.getByText('--- End of inner exception stack trace ---').className).toBe('text-faint')
    // A message line that only looks like `Type: message` is not a heading.
    expect(screen.getByText('Parameter name: id').className).toBe('text-faint')

    await user.click(screen.getByRole('button', { name: 'Copy exception' }))

    expect(writeText).toHaveBeenCalledExactlyOnceWith(`System.InvalidOperationException: Charge failed.\n${stored}`)
    vi.unstubAllGlobals()
  })
})
