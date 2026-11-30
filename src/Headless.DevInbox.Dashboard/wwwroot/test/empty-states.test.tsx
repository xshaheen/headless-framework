import { screen } from '@testing-library/react'
import { expect, it } from 'vitest'
import { open } from './fake-server.ts'

it.each([
  ['emails', 'emails', 'Send an email from the app to see it here.'],
  ['sms', 'SMS', 'Send an SMS from the app to see it here.'],
  ['push', 'push notifications', 'Send a push notification from the app to see it here.'],
])('shows how to populate the empty %s inbox', async (path, messages, guidance) => {
  open({}, { path })

  expect(await screen.findByText(`No ${messages} captured yet`)).toBeTruthy()
  expect(screen.getByText(guidance)).toBeTruthy()
})
