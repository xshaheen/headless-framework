import { screen } from '@testing-library/react'
import { expect, it } from 'vitest'
import { open } from './fake-server.ts'

it.each([
  ['emails', 'emails', 'Call IEmailSender.SendAsync on your development sender with a test email to capture it here.'],
  ['sms', 'SMS', 'Call ISmsSender.SendAsync on your development sender with a test SMS to capture it here.'],
])('names the development sender call for the empty %s inbox', async (path, messages, guidance) => {
  open({}, { path })

  expect(await screen.findByText(`No ${messages} captured yet`)).toBeTruthy()
  expect(screen.getByText(guidance)).toBeTruthy()
})
