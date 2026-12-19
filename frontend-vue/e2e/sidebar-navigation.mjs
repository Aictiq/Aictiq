/**
 * Fixture-backed browser check of the sidebar's project and team blocks in the real Vue app.
 * A single-team project shows one project block holding Backlog, Board and Sprints; a
 * multi-team project shows a "Team · <name>" block; My work, Items and Backlog have their own
 * icons; the two settings links say whose settings they are; and Board, like Backlog and
 * Sprints, opens the selected team's URL, from the rail and from "g then b".
 * Start Vite, then run PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs
 * node --test e2e/sidebar-navigation.mjs. No live backend or account is used.
 * Optional: E2E_BASE_URL, CHROMIUM_PATH, E2E_ARTIFACT_DIR. Only local requests are permitted,
 * and screenshots are written only after all checks pass.
 */
/* global document, localStorage -- Playwright callbacks execute in the browser. */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(
    process.env.E2E_ARTIFACT_DIR ?? 'node_modules/.artifacts/AICTIQ-167',
)
const now = '2026-12-19T09:00:00Z'

const org = {
    id: 'org-fixture',
    slug: 'fixture',
    name: 'Fixture kennel club',
    role: 'owner',
    canOperateFactory: true,
}
const project = {
    id: 'project-fixture',
    key: 'DEMO',
    name: 'Dog Show',
    description: null,
    visibility: 'organization',
    icon: null,
    color: null,
    isArchived: false,
    createdAt: now,
    role: 'admin',
    version: 1,
}
const team = (id, name, isDefault) => ({
    id,
    key: id.toUpperCase(),
    name,
    sprintLengthDays: 14,
    workingDays: [1, 2, 3, 4, 5],
    estimationUnit: 'points',
    timeZone: null,
    isDefault,
    memberCount: 1,
    isLead: true,
    version: 1,
})
// A new project's default team carries the project's own name - the case that read as a bug.
const defaultTeam = team('team-a', 'Dog Show', true)
const mobileTeam = team('team-b', 'Mobile', false)

async function open(browser, teams) {
    const state = { errors: [], unexpected: [] }
    const context = await browser.newContext({
        baseURL,
        viewport: { width: 1280, height: 820 },
        deviceScaleFactor: 2,
    })
    context.setDefaultTimeout(10000)
    await context.addInitScript(() => {
        localStorage.setItem(
            'aictiq.ui',
            JSON.stringify({ theme: 'dark', density: 'comfortable', sidebarCollapsed: false }),
        )
    })
    await context.routeWebSocket(/.*/, (socket) => {
        const url = new URL(socket.url())
        if (url.host !== new URL(baseURL).host) return socket.close()
        if (!url.pathname.startsWith('/hubs/')) return socket.connectToServer()
        socket.onMessage((message) => {
            for (const part of String(message).split('\x1e').filter(Boolean)) {
                const value = JSON.parse(part)
                if (value.protocol) socket.send('{}\x1e')
                else if (value.type === 1 && value.invocationId)
                    socket.send(
                        JSON.stringify({ type: 3, invocationId: value.invocationId }) + '\x1e',
                    )
            }
        })
    })
    await context.route('**/*', async (route) => {
        const url = new URL(route.request().url())
        if (url.origin !== new URL(baseURL).origin) return route.abort()
        const json = (body, status = 200) =>
            route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) })
        if (url.pathname.startsWith('/hubs/'))
            return json({
                negotiateVersion: 1,
                connectionId: 'fixture',
                connectionToken: 'fixture',
                availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
            })
        if (!url.pathname.startsWith('/api/')) return route.continue()
        const path = url.pathname.replace(/\/$/, '')
        if (path === '/api/v1/auth/session' || path === '/api/v1/me')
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
        if (path === '/api/v1/me/notifications') return json([])
        if (path === '/api/v1/me/onboarding')
            return json({
                tourVersion: 1,
                status: 'completed',
                lastStepId: null,
                completedAt: now,
                updatedAt: now,
                version: 1,
            })
        if (path === '/api/v1/orgs') return json([org])
        if (path === '/api/v1/orgs/fixture') return json(org)
        if (path.endsWith('/projects')) return json([project])
        if (path.endsWith('/projects/DEMO')) return json(project)
        if (path.endsWith('/projects/DEMO/teams')) return json(teams)
        const board = path.match(/\/teams\/(team-[ab])\/board$/)
        if (board)
            return json({
                id: `board-${board[1]}`,
                teamId: board[1],
                kind: 'kanban',
                swimlane: 'none',
                cardFields: [],
                types: ['story', 'bug'],
                version: 1,
                columns: [
                    {
                        id: 'column-todo',
                        name: 'To do',
                        stateIds: ['state-todo'],
                        generalState: 'new',
                        wipLimit: null,
                        count: 0,
                        wipExceeded: false,
                        cards: [],
                    },
                    {
                        id: 'column-doing',
                        name: 'Doing',
                        stateIds: ['state-doing'],
                        generalState: 'doing',
                        wipLimit: null,
                        count: 0,
                        wipExceeded: false,
                        cards: [],
                    },
                ],
            })
        if (/\/teams\/team-[ab]\/sprints$/.test(path)) return json([])
        if (path.endsWith('/projects/DEMO/members')) return json([])
        if (path === '/api/v1/orgs/fixture/members')
            return json({ items: [], page: 1, pageSize: 50, totalCount: 0 })
        if (path.endsWith('/projects/DEMO/chat'))
            return json({ messages: [], runnerOnline: true, runnerName: 'Fixture runner' })
        if (path.endsWith('/workflows'))
            return json([
                {
                    id: 'workflow-fixture',
                    name: 'Default',
                    isDefault: true,
                    states: [
                        { id: 'state-todo', name: 'To do', category: 'proposed', position: 0 },
                        { id: 'state-doing', name: 'Doing', category: 'active', position: 1 },
                    ],
                },
            ])
        if (['/labels', '/github/bindings', '/views'].some((suffix) => path.endsWith(suffix)))
            return json([])
        if (path.endsWith('/fleet/status'))
            return json({
                availability: 'hidden',
                enabled: false,
                active: false,
                downgraded: false,
                knownTags: [],
            })
        if (path.endsWith('/factory-settings'))
            return json({ multiRepoEnabled: false, multiRepoAvailability: 'hidden' })
        if (path.endsWith('/billing/subscription'))
            return json({
                mode: 'self_hosted',
                enabled: false,
                plan: 'selfHosted',
                status: 'none',
                readOnly: false,
                seats: { human: 1, agent: 1 },
                plans: [],
                evaluation: null,
            })
        state.unexpected.push(path)
        return json({}, 404)
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => state.errors.push(error.message))
    return { context, page, state }
}

const rail = (page) => page.locator('aside[aria-label="Primary"] nav')
const railLinks = (page) =>
    rail(page)
        .locator('a')
        .evaluateAll((links) => links.map((link) => link.textContent.trim()))
const headings = (page) =>
    rail(page)
        .locator('.font-label')
        .evaluateAll((labels) => labels.map((label) => label.textContent.trim()))
const link = (page, name) => rail(page).getByRole('link', { name, exact: true })
const iconOf = (page, name) =>
    link(page, name)
        .locator('svg')
        .evaluate((svg) =>
            [...svg.classList].find((name) => name.startsWith('lucide-') && name !== 'lucide-icon'),
        )

test('sidebar groups project and team links clearly', { timeout: 120000 }, async () => {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    const screenshots = []
    try {
        // One team: its links sit in the project block and nothing repeats the project name.
        {
            const { context, page, state } = await open(browser, [defaultTeam])
            await page.goto('/o/fixture/p/DEMO/teams/team-a/board')
            await page.getByRole('region', { name: 'Kanban board' }).waitFor()
            await link(page, 'Board').waitFor()

            assert.deepEqual(await headings(page), [
                'Workspace',
                'Projects',
                'Dog Show',
                'Organization',
            ])
            assert.deepEqual(await railLinks(page), [
                'My work',
                'Inbox',
                'All projects',
                'Overview',
                'Backlog',
                'Board',
                'Sprints',
                'Items',
                'Wiki',
                'Project settings',
                'Factory',
                'Agents',
                'Members',
                'Org settings',
            ])
            const icons = await Promise.all(['My work', 'Items', 'Backlog'].map((n) => iconOf(page, n)))
            assert.equal(new Set(icons).size, 3, `distinct icons: ${icons}`)
            assert.equal(await rail(page).locator('[data-tour="items-link"]').innerText(), 'Items')

            for (const [name, view] of [
                ['Backlog', 'backlog'],
                ['Board', 'board'],
                ['Sprints', 'sprints'],
            ])
                assert.equal(
                    await link(page, name).getAttribute('href'),
                    `/o/fixture/p/DEMO/teams/team-a/${view}`,
                )
            // The board the rail links to is the page that is open, so it shows as current.
            assert.match(await link(page, 'Board').getAttribute('class'), /bg-sidebar-accent/)
            screenshots.push([
                'sidebar-single-team.png',
                await page.locator('aside[aria-label="Primary"]').screenshot(),
            ])

            // "g then b" opens the same team-scoped board as the rail.
            await link(page, 'Items').click()
            await page.waitForURL('**/o/fixture/p/DEMO/items')
            await page.locator('#main-content').click({ position: { x: 5, y: 5 } })
            await page.keyboard.press('g')
            await page.keyboard.press('b')
            await page.waitForURL('**/o/fixture/p/DEMO/teams/team-a/board')

            assert.deepEqual(state.errors, [])
            assert.deepEqual(
                state.unexpected.filter((path) => !path.includes('/items')),
                [],
            )
            await context.close()
        }

        // Several teams: a labelled team block follows the team picker.
        {
            const { context, page, state } = await open(browser, [defaultTeam, mobileTeam])
            await page.goto('/o/fixture/p/DEMO/teams/team-a/board')
            await page.getByRole('region', { name: 'Kanban board' }).waitFor()
            const teamHeading = rail(page).locator('[data-section="team"]')
            await teamHeading.waitFor()

            assert.equal(await teamHeading.innerText(), 'TEAM · DOG SHOW'.toUpperCase())
            assert.equal(await teamHeading.locator('svg.lucide-users').count(), 1)
            const links = await railLinks(page)
            assert.deepEqual(links.slice(links.indexOf('Overview'), links.indexOf('Project settings') + 1), [
                'Overview',
                'Items',
                'Wiki',
                'Project settings',
            ])

            await rail(page).getByRole('button', { name: 'Mobile', exact: true }).click()
            await assert.doesNotReject(() =>
                page.waitForFunction(
                    () =>
                        document.querySelector('[data-section="team"]')?.textContent?.trim() ===
                        'Team · Mobile',
                ),
            )
            assert.equal(
                await link(page, 'Board').getAttribute('href'),
                '/o/fixture/p/DEMO/teams/team-b/board',
            )
            await link(page, 'Board').click()
            await page.waitForURL('**/o/fixture/p/DEMO/teams/team-b/board')
            await page.getByRole('heading', { name: 'Mobile', exact: true }).waitFor()
            assert.match(await link(page, 'Board').getAttribute('class'), /bg-sidebar-accent/)
            screenshots.push([
                'sidebar-multi-team.png',
                await page.locator('aside[aria-label="Primary"]').screenshot(),
            ])
            screenshots.push(['board-team-scoped.png', await page.screenshot()])

            assert.deepEqual(state.errors, [])
            assert.deepEqual(state.unexpected, [])
            await context.close()
        }

        await mkdir(artifactDirectory, { recursive: true })
        for (const [name, image] of screenshots)
            await writeFile(resolve(artifactDirectory, name), image)
    } finally {
        await browser.close()
    }
})
