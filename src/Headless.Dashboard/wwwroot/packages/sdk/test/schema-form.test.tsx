import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import type { ArgumentSchema } from '../src/commands/api.ts'
import { checkArguments, SchemaForm } from '../src/commands/schema-form.tsx'

const schema: ArgumentSchema = {
  type: 'object',
  required: ['note', 'priority'],
  properties: {
    note: { type: 'string', title: 'Note', maxLength: 20 },
    attempts: { type: 'integer', title: 'Attempts', minimum: 1, maximum: 5 },
    priority: { type: 'string', title: 'Priority', enum: ['low', 'high'] },
    notify: { type: 'boolean', title: 'Notify the owner' },
  },
}

describe('schema form', () => {
  it('renders a field for string, number, enum, and boolean arguments', () => {
    render(<SchemaForm schema={schema} submitLabel="Requeue run" onSubmit={vi.fn()} />)

    expect(screen.getByRole('textbox', { name: /Note/ })).toBeTruthy()
    expect(screen.getByRole('textbox', { name: /Attempts/ }).getAttribute('inputmode')).toBe('numeric')
    expect(screen.getByRole('combobox', { name: 'Priority' })).toBeTruthy()
    expect(screen.getByRole('checkbox', { name: 'Notify the owner' })).toBeTruthy()
  })

  it('blocks submit on a violation and shows it on the field', async () => {
    const user = userEvent.setup()
    const onSubmit = vi.fn()
    render(<SchemaForm schema={schema} submitLabel="Requeue run" onSubmit={onSubmit} />)

    await user.type(screen.getByRole('textbox', { name: /Attempts/ }), '9')
    await user.click(screen.getByRole('button', { name: 'Requeue run' }))

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByText('Note is required.')).toBeTruthy()
    expect(screen.getByText('Attempts must be at most 5.')).toBeTruthy()
    expect(screen.getByText('Priority is required.')).toBeTruthy()
  })

  it('submits typed values once every rule holds', async () => {
    const user = userEvent.setup()
    const onSubmit = vi.fn()
    render(<SchemaForm schema={schema} submitLabel="Requeue run" onSubmit={onSubmit} />)

    await user.type(screen.getByRole('textbox', { name: /Note/ }), 'retry after fix')
    await user.type(screen.getByRole('textbox', { name: /Attempts/ }), '3')
    await user.selectOptions(screen.getByRole('combobox', { name: 'Priority' }), 'high')
    await user.click(screen.getByRole('checkbox', { name: 'Notify the owner' }))
    await user.click(screen.getByRole('button', { name: 'Requeue run' }))

    expect(onSubmit).toHaveBeenCalledWith({ note: 'retry after fix', attempts: 3, priority: 'high', notify: true })
  })

  it('refuses a fractional whole number and an enum value the schema does not list', () => {
    const result = checkArguments(schema, { note: 'x', attempts: '2.5', priority: 'urgent' })

    expect(result).toEqual({
      ok: false,
      errors: { attempts: 'Attempts must be a whole number.', priority: 'Choose one of the listed values for Priority.' },
    })
  })

  it('refuses unsafe integers, non-decimal or scientific numbers, and boolean values outside enum', () => {
    const strict: ArgumentSchema = {
      type: 'object',
      required: [],
      properties: {
        big: { type: 'integer', title: 'Big' },
        hex: { type: 'integer', title: 'Hex' },
        sci: { type: 'number', title: 'Sci' },
        confirm: { type: 'boolean', title: 'Confirm', enum: [true] },
      },
    }

    const result = checkArguments(strict, {
      big: '9007199254740993',
      hex: '0x10',
      sci: '1e30',
      confirm: false,
    })

    expect(result).toEqual({
      ok: false,
      errors: {
        big: 'Big must be a whole number.',
        hex: 'Hex must be a whole number.',
        sci: 'Sci must be a number.',
        confirm: 'Choose one of the listed values for Confirm.',
      },
    })
  })

  it('preserves surrounding whitespace on text arguments and counts maxLength in Unicode code points', async () => {
    const unicodeSchema: ArgumentSchema = {
      type: 'object',
      required: ['tag'],
      properties: {
        tag: { type: 'string', title: 'Tag', maxLength: 3 },
        padded: { type: 'string', title: 'Padded', maxLength: 10 },
      },
    }

    expect(checkArguments(unicodeSchema, { tag: 'a😀b', padded: '  hi  ' })).toEqual({
      ok: true,
      arguments: { tag: 'a😀b', padded: '  hi  ' },
    })

    expect(checkArguments(unicodeSchema, { tag: 'a😀bc' })).toEqual({
      ok: false,
      errors: { tag: 'Tag must be at most 3 characters.' },
    })

    // The input itself must not carry a UTF-16 HTML maxlength attribute that blocks a 3-rune string.
    render(<SchemaForm schema={unicodeSchema} submitLabel="Save" onSubmit={vi.fn()} />)
    expect(screen.getByRole('textbox', { name: /Tag/ }).getAttribute('maxlength')).toBeNull()
  })
})
