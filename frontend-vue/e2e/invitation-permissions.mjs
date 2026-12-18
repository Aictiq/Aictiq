/**
 * Fixture-backed browser regression: resend and revoke follow the inviting ladder (AICTIQ-156).
 * An Admin manages Member and Guest invitations; an Admin invitation stays with the Owners.
 * Start Vite, then run:
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/invitation-permissions.mjs
 * Optional: E2E_BASE_URL, CHROMIUM_PATH, E2E_ARTIFACT_DIR.
 * No live account or backend is used; screenshots are saved only after all checks pass.
 */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '../.artifacts/AICTIQ-156')
const now = '2026-12-17T12:00:00Z'

const invitation = (id, email, role, status = 'pending') => ({
    id,
    email,
    role,
    canOperateFactory: role !== 'guest',
    invitedByName: 'Fixture Owner',
    createdAt: now,
    expiresAt: '2026-12-24T12:00:00Z',
    status,
    projectId: null,
    projectKey: null,
    projectRole: null,
})

const invitations = [
    invitation('inv-admin', 'new-admin@example.invalid', 'admin'),
    invitation('inv-admin-expired', 'late-admin@example.invalid', 'admin', 'expired'),
    invitation('inv-member', 'new-member@example.invalid', 'member'),
    invitation('inv-guest', 'new-guest@example.invalid', 'guest', 'expired'),
]

async function openAs(browser, role) {
    const org = {
        id: 'org-fixture',
        slug: 'fixture',
        name: 'Fixture Studio',
        role,
        canOperateFactory: true,
    }
    const context = await browser.newContext({
        baseURL,
        viewport: { width: 1280, height: 720 },
        colorScheme: 'dark',
    })
    context.setDefaultTimeout(10000)
    const errors = []
    const unexpected = []
    await context.route('**/*', async (route) => {
        const request = route.request()
        const url = new URL(request.url())
        if (url.origin !== new URL(baseURL).origin) return route.abort()
        if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
        if (!url.pathname.startsWith('/api/')) return route.continue()
        const path = url.pathname
        const json = (body, status = 200) =>
            route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) })
        if (path === '/api/v1/auth/session')
            return json({
                id: 'user-fixture',
                email: 'reviewer@example.invalid',
                firstName: 'Fixture',
                lastName: 'Reviewer',
                fullName: 'Fixture Reviewer',
                roles: [],
                isAgent: false,
                avatarKey: null,
                timeZone: 'UTC',
                unreadCount: 0,
            })
        if (path === '/api/v1/meta')
            return json({ version: 'fixture', updateCheck: { enabled: false, repository: null } })
        if (path === '/api/v1/me/onboarding')
            return json({
                tourVersion: 1,
                status: 'completed',
                lastStepId: null,
                completedAt: now,
                updatedAt: now,
                version: 1,
            })
        if (path === '/api/v1/me/notifications') return json([])
        if (path === '/api/v1/orgs') return json([org])
        if (path === '/api/v1/orgs/fixture') return json(org)
        if (path.endsWith('/projects')) return json([])
        if (path.endsWith('/fleet/status'))
            return json({
                availability: 'hidden',
                enabled: false,
                active: false,
                downgraded: false,
                knownTags: [],
            })
        if (path.endsWith('/billing/subscription'))
            return json({
                mode: 'self_hosted',
                enabled: false,
                plan: 'selfHosted',
                status: 'none',
                readOnly: false,
                seats: { human: 1, agent: 0 },
                plans: [],
                evaluation: null,
            })
        if (path === '/api/v1/orgs/fixture/invitations' && request.method() === 'GET')
            return json(invitations)
        unexpected.push(`${request.method()} ${path}`)
        return json({}, 404)
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => errors.push(error.message))
    await page.goto('/o/fixture/settings/invitations')
    await page.getByText('new-admin@example.invalid', { exact: true }).waitFor()
    return { context, page, errors, unexpected }
}

const row = (page, email) => page.getByRole('row').filter({ hasText: email })

test('resend and revoke follow the inviting ladder', { timeout: 120000 }, async () => {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    const screenshots = []
    try {
        // An Admin: the Owner's Admin invitations, pending or expired, offer no actions.
        const admin = await openAs(browser, 'admin')
        for (const email of ['new-admin@example.invalid', 'late-admin@example.invalid']) {
            const r = row(admin.page, email)
            await r.getByText('Owner only', { exact: true }).waitFor()
            assert.equal(await r.getByRole('button').count(), 0, `${email} must offer no actions`)
        }
        for (const email of ['new-member@example.invalid', 'new-guest@example.invalid']) {
            const r = row(admin.page, email)
            await r.getByRole('button', { name: `Send a new link to ${email}` }).waitFor()
            await r.getByRole('button', { name: 'Revoke', exact: true }).waitFor()
            assert.equal(await r.getByText('Owner only').count(), 0)
        }
        assert.deepEqual(admin.errors, [])
        assert.deepEqual(admin.unexpected, [])
        screenshots.push([
            'admin-view.png',
            await admin.page.screenshot({ animations: 'disabled' }),
        ])
        await admin.context.close()

        // An Owner: every open invitation can be resent or revoked.
        const owner = await openAs(browser, 'owner')
        for (const { email } of invitations) {
            const r = row(owner.page, email)
            await r.getByRole('button', { name: `Send a new link to ${email}` }).waitFor()
            await r.getByRole('button', { name: 'Revoke', exact: true }).waitFor()
        }
        assert.equal(await owner.page.getByText('Owner only').count(), 0)
        assert.deepEqual(owner.errors, [])
        assert.deepEqual(owner.unexpected, [])
        screenshots.push([
            'owner-view.png',
            await owner.page.screenshot({ animations: 'disabled' }),
        ])
        await owner.context.close()

        await mkdir(artifactDirectory, { recursive: true })
        for (const [name, bytes] of screenshots)
            await writeFile(resolve(artifactDirectory, name), bytes)
    } finally {
        await browser.close()
    }
})
