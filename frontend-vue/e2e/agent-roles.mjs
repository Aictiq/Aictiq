/**
 * Fixture-backed browser regression: an agent is a member or a guest (AICTIQ-159).
 * The members page offers an Owner every role for a person, and only member or guest for
 * an agent, because whoever may mint an agent's tokens would be handing out its role.
 * Start Vite, then run:
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/agent-roles.mjs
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
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '../.artifacts/AICTIQ-159')
const now = '2026-12-17T12:00:00Z'

const member = (userId, displayName, role, isAgent = false) => ({
    userId,
    displayName,
    email: isAgent ? `agent+${userId}@agents.fixture.invalid` : `${userId}@example.invalid`,
    avatarKey: null,
    isAgent,
    role,
    joinedAt: now,
    canOperateFactory: role !== 'guest',
})

const roster = [
    member('user-fixture', 'Fixture Owner', 'owner'),
    member('user-person', 'Pat Person', 'member'),
    member('agent-release', 'release-bot', 'member', true),
]

async function openAsOwner(browser) {
    const org = {
        id: 'org-fixture',
        slug: 'fixture',
        name: 'Fixture Studio',
        role: 'owner',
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
                email: 'user-fixture@example.invalid',
                firstName: 'Fixture',
                lastName: 'Owner',
                fullName: 'Fixture Owner',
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
                seats: { human: 2, agent: 1 },
                plans: [],
                evaluation: null,
            })
        if (path === '/api/v1/orgs/fixture/members' && request.method() === 'GET')
            return json({
                items: roster,
                page: 1,
                pageSize: 25,
                totalCount: roster.length,
                totalPages: 1,
            })
        unexpected.push(`${request.method()} ${path}`)
        return json({}, 404)
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => errors.push(error.message))
    await page.goto('/o/fixture/settings/members')
    await page.getByText('release-bot', { exact: true }).waitFor()
    return { context, page, errors, unexpected }
}

/** Which options of a role select can be picked, in order. */
const enabledRoles = (select) =>
    select.evaluate((element) =>
        [...element.options].filter((option) => !option.disabled).map((option) => option.value),
    )

test('an agent is offered member or guest, a person every role', { timeout: 120000 }, async () => {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    const screenshots = []
    try {
        const owner = await openAsOwner(browser)
        const agentSelect = owner.page.getByRole('combobox', { name: 'Role for release-bot' })
        const personSelect = owner.page.getByRole('combobox', { name: 'Role for Pat Person' })

        assert.deepEqual(await enabledRoles(agentSelect), ['member', 'guest'])
        assert.deepEqual(await enabledRoles(personSelect), ['owner', 'admin', 'member', 'guest'])
        assert.equal(await agentSelect.isEnabled(), true, 'an agent can still be made a guest')
        assert.deepEqual(owner.errors, [])
        assert.deepEqual(owner.unexpected, [])

        screenshots.push([
            'members-page.png',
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
