// Shared by the live-stack scripts: brings a second person into an organization the way a
// person gets there, so the account it returns is signed in and a member.
// On a stack that mails (AppHost, with Mailpit) neither the invitation link nor a session is
// handed out by the API: both come from the mail, so E2E_MAILPIT_URL is required there.
import assert from 'node:assert/strict'
import process from 'node:process'
import { setTimeout } from 'node:timers'
const { fetch } = globalThis

async function linkFromMail(address, route) {
  const mailpit = process.env.E2E_MAILPIT_URL
  assert.ok(mailpit, 'This stack sends mail: set E2E_MAILPIT_URL to read the links from it')
  const deadline = Date.now() + 30000
  do {
    const search = await fetch(`${mailpit}/api/v1/search?query=${encodeURIComponent(`to:"${address}"`)}`)
    for (const { ID } of (await search.json()).messages ?? []) {
      const { Text } = await (await fetch(`${mailpit}/api/v1/message/${ID}`)).json()
      const token = new RegExp(`/${route}/([\\w-]+)`).exec(Text)?.[1]
      if (token) return token
    }
    await new Promise((resolve) => setTimeout(resolve, 500))
  } while (Date.now() < deadline)
  throw new Error(`No ${route} mail arrived for ${address}`)
}

/** `api(context, method, path, body)` is the calling script's own request helper. */
export async function joinOrganization({ api, inviter, context, slug, role, account }) {
  const invitation = await api(inviter, 'POST', `/orgs/${slug}/invitations/`, { email: account.email, role })
  const token = invitation.token ?? await linkFromMail(account.email, 'invite')
  const registered = await api(context, 'POST', '/auth/register', { ...account, next: `/invite/${token}` })
  if (registered.emailConfirmationRequired) {
    await api(context, 'POST', '/auth/verify-email', { token: await linkFromMail(account.email, 'verify-email') })
    await api(context, 'POST', '/auth/login', { email: account.email, password: account.password })
  }
  await api(context, 'POST', `/invitations/${token}/accept`)
}
