/**
 * Fixture-backed browser check of the board's sprint dropdown in the real Vue app: each option
 * filters the cards, counts and WIP numbers, and the dropdown, the filter bar and the URL stay in
 * step in both directions. The fixture applies the `sprint:` term as the server does. Start Vite,
 * then run PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/board-sprint-filter.mjs.
 * No live backend or account is used. Optional: E2E_BASE_URL, CHROMIUM_PATH, E2E_ARTIFACT_DIR.
 * Only local requests are permitted, and screenshots are written only after all checks pass.
 */
/* global location */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '../.artifacts/AICTIQ-149')
const now = '2026-12-14T09:00:00Z'
const activeSprint = '0193a000-0000-7000-8000-000000000001'
const nextSprint = '0193a000-0000-7000-8000-000000000002'
const laterSprint = '0193a000-0000-7000-8000-000000000003'
const card = (number, title, sprintId, doing = false) => ({
    id: `item-${number}`,
    key: `DEMO-${number}`,
    type: number % 3 === 0 ? 'bug' : 'story',
    title,
    stateId: doing ? 'state-doing' : 'state-todo',
    boardColumnId: doing ? 'column-doing' : 'column-todo',
    stateCategory: doing ? 'active' : 'proposed',
    priority: 'medium',
    descriptionMarkdown: '',
    descriptionHtml: '',
    assigneeId: null,
    teamId: 'team-fixture',
    sprintId,
    parentId: null,
    points: null,
    estimateHours: null,
    remainingHours: null,
    completedHours: null,
    dueDate: null,
    version: 1,
    labels: [],
    createdAt: now,
    updatedAt: now,
    isWatching: false,
    watcherCount: 0,
    blocked: false,
    claimedBy: null,
    claimedAt: null,
    claimHeartbeatAt: null,
    scheduledRunAt: null,
    rollup: { totalCount: 0, completedCount: 0, pointsTotal: 0, pointsCompleted: 0, remainingHours: 0 },
})
const cards = [
    card(1, 'Checkout address form', activeSprint, true),
    card(2, 'Invoice PDF layout', activeSprint, true),
    card(3, 'Login redirect loop', activeSprint, true),
    card(4, 'Order history page', activeSprint),
    card(5, 'Saved payment methods', nextSprint),
    card(6, 'Coupon rounding error', nextSprint, true),
    card(7, 'Gift cards', null),
    card(8, 'Wishlist sharing', null),
    card(9, 'Slow product search', null),
    card(10, 'Loyalty points', laterSprint),
]
const DOING_WIP_LIMIT = 3

/** The `sprint:` term as ItemQueries.cs reads it: last term wins, value without regard to case. */
function bySprint(filter) {
    const term = filter.split(/\s+/).filter((token) => token.startsWith('sprint:')).at(-1)
    if (!term) return () => true
    const value = term.slice('sprint:'.length).toLowerCase()
    if (value === 'backlog') return (item) => item.sprintId === null
    if (value === 'current') return (item) => item.sprintId === activeSprint
    if (value === 'next') return (item) => item.sprintId === nextSprint
    return (item) => item.sprintId === value
}

async function fixture(browser) {
    const context = await browser.newContext({
        baseURL,
        timezoneId: 'UTC',
        locale: 'en-US',
        viewport: { width: 1440, height: 800 },
    })
    context.setDefaultTimeout(10000)
    const state = { filters: [], errors: [], unexpected: [], sockets: new Set() }
    const org = {
        id: 'org-fixture',
        slug: 'fixture',
        name: 'Fixture Studio',
        role: 'member',
        canOperateFactory: true,
    }
    const project = {
        id: 'project-fixture',
        key: 'DEMO',
        name: 'Demo product',
        description: null,
        visibility: 'private',
        icon: null,
        color: null,
        isArchived: false,
        createdAt: now,
        role: 'member',
        version: 1,
    }
    const team = {
        id: 'team-fixture',
        name: 'Demo team',
        key: 'DT',
        sprintLengthDays: 14,
        workingDays: [1, 2, 3, 4, 5],
        estimationUnit: 'points',
        timeZone: null,
        isDefault: true,
        memberCount: 1,
        isLead: false,
        version: 1,
    }
    await context.routeWebSocket(/.*/, (socket) => {
        const url = new URL(socket.url())
        if (url.host !== new URL(baseURL).host) return socket.close()
        if (!url.pathname.startsWith('/hubs/')) return socket.connectToServer()
        state.sockets.add(socket)
        socket.onClose(() => state.sockets.delete(socket))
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
        const json = (body, statusCode = 200) =>
            route.fulfill({
                status: statusCode,
                contentType: 'application/json',
                body: JSON.stringify(body),
            })
        if (url.pathname.startsWith('/hubs/'))
            return json({
                negotiateVersion: 1,
                connectionId: 'fixture',
                connectionToken: 'fixture',
                availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
            })
        if (!url.pathname.startsWith('/api/')) return route.continue()
        const path = url.pathname.replace(/\/$/, '')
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
        if (path.endsWith('/projects/DEMO/teams')) return json([team])
        if (path.endsWith('/teams/team-fixture/board')) {
            const filter = url.searchParams.get('filter') ?? ''
            state.filters.push(filter)
            const shown = cards.filter(bySprint(filter))
            const column = (id, name, stateId, generalState, wipLimit) => {
                const own = shown.filter((item) => item.boardColumnId === id)
                return {
                    id,
                    name,
                    stateIds: [stateId],
                    generalState,
                    wipLimit,
                    count: own.length,
                    wipExceeded: wipLimit !== null && own.length > wipLimit,
                    cards: own,
                }
            }
            return json({
                id: 'board-fixture',
                teamId: team.id,
                kind: 'kanban',
                swimlane: 'none',
                cardFields: [],
                types: ['story', 'bug'],
                version: 1,
                columns: [
                    column('column-todo', 'To do', 'state-todo', 'new', null),
                    column('column-doing', 'Doing', 'state-doing', 'doing', DOING_WIP_LIMIT),
                ],
            })
        }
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
        if (path === '/api/v1/orgs/fixture/members')
            return json({ items: [], page: 1, pageSize: 50, totalCount: 0 })
        if (
            ['/projects/DEMO/members', '/labels', '/sprints', '/github/bindings'].some((suffix) =>
                path.endsWith(suffix),
            )
        )
            return json([])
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
                seats: { human: 1, agent: 1 },
                plans: [],
                evaluation: null,
            })
        state.unexpected.push(path)
        return json({}, 404)
    })
    context.on('page', (page) => page.on('pageerror', (error) => state.errors.push(error.message)))
    const page = await context.newPage()
    return { context, page, state }
}

const dropdown = (page) => page.getByRole('combobox', { name: 'Filter by sprint' })
const filterBar = (page) => page.getByRole('textbox', { name: 'Advanced filter' })
const column = (page, name) => page.getByRole('region', { name: 'Kanban board' }).locator(`section[aria-label="${name}"]`)
const urlFilter = (page) => new URL(page.url()).searchParams.get('f')

/** What the board shows: card keys per column, the header count and the WIP warning. */
async function shown(page) {
    const result = {}
    for (const name of ['To do', 'Doing']) {
        const section = column(page, name)
        const keys = await section.locator('[draggable="true"]').evaluateAll((nodes) =>
            nodes.map((node) => node.textContent.match(/DEMO-\d+/)?.[0]),
        )
        const count = (await section.locator('header span.text-xs').first().textContent()).trim()
        const warned = (await section.getByLabel('WIP limit exceeded').count()) > 0
        result[name] = { keys, count, warned }
    }
    return result
}
/** Waits for the board to show exactly these cards, then checks counts and WIP against them. */
async function expectBoard(page, todo, doing, message) {
    const keys = (numbers) => numbers.map((number) => `DEMO-${number}`)
    const deadline = Date.now() + 8000
    let seen
    do {
        seen = await shown(page)
        if (
            JSON.stringify(seen['To do'].keys) === JSON.stringify(keys(todo)) &&
            JSON.stringify(seen.Doing.keys) === JSON.stringify(keys(doing))
        )
            break
        await page.waitForTimeout(100)
    } while (Date.now() < deadline)
    assert.deepEqual(seen['To do'].keys, keys(todo), `${message}: To do cards`)
    assert.deepEqual(seen.Doing.keys, keys(doing), `${message}: Doing cards`)
    assert.equal(seen['To do'].count, String(todo.length), `${message}: To do count`)
    assert.equal(seen.Doing.count, `${doing.length}/${DOING_WIP_LIMIT}`, `${message}: Doing count`)
    assert.equal(seen.Doing.warned, doing.length > DOING_WIP_LIMIT, `${message}: WIP warning`)
}
/** Dropdown, filter bar and URL all show the same state. */
async function expectState(page, { option, filter }, message) {
    await page.waitForFunction(
        (expected) => (new URL(location.href).searchParams.get('f') ?? '') === expected,
        filter,
    )
    assert.equal(await dropdown(page).inputValue(), option, `${message}: dropdown`)
    assert.equal(await filterBar(page).inputValue(), filter, `${message}: filter bar`)
    assert.equal(urlFilter(page) ?? '', filter, `${message}: URL`)
}
async function typeFilter(page, value) {
    await filterBar(page).fill(value)
    await filterBar(page).press('Enter')
}

test('the board sprint dropdown filters cards and stays in step with the filter bar and URL', { timeout: 120000 }, async () => {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    try {
        const { context, page, state } = await fixture(browser)
        const screenshots = []
        const shoot = async (name) =>
            screenshots.push([name, await page.screenshot({ animations: 'disabled', clip: { x: 0, y: 0, width: 1440, height: 620 } })])
        await page.goto('/o/fixture/p/DEMO/board')
        await dropdown(page).waitFor()

        // Default: no sprint filter, every card of the team, as before.
        assert.deepEqual(await dropdown(page).locator('option').allTextContents().then((all) => all.map((text) => text.trim())), [
            'All sprints',
            'Current sprint',
            'Next sprint',
            'Backlog',
        ])
        await expectBoard(page, [4, 5, 7, 8, 9, 10], [1, 2, 3, 6], 'all sprints')
        await expectState(page, { option: 'all', filter: '' }, 'all sprints')
        await shoot('1-all-sprints.png')

        // Each option writes its term and the board follows: cards, counts and the WIP number.
        await dropdown(page).selectOption({ label: 'Current sprint' })
        await expectState(page, { option: 'current', filter: 'sprint:current' }, 'current')
        await expectBoard(page, [4], [1, 2, 3], 'current')
        await shoot('2-current-sprint.png')

        // Choosing again replaces the term instead of adding a second one.
        await dropdown(page).selectOption({ label: 'Next sprint' })
        await expectState(page, { option: 'next', filter: 'sprint:next' }, 'next')
        await expectBoard(page, [5], [6], 'next')
        await shoot('3-next-sprint.png')

        await dropdown(page).selectOption({ label: 'Backlog' })
        await expectState(page, { option: 'backlog', filter: 'sprint:backlog' }, 'backlog')
        await expectBoard(page, [7, 8, 9], [], 'backlog')
        await shoot('4-backlog.png')

        // The selection lives in the URL: it survives a reload and a shared link.
        await page.reload()
        await dropdown(page).waitFor()
        await expectState(page, { option: 'backlog', filter: 'sprint:backlog' }, 'after reload')
        await expectBoard(page, [7, 8, 9], [], 'after reload')
        await page.goto('/o/fixture/p/DEMO/board?f=sprint%3Acurrent')
        await dropdown(page).waitFor()
        await expectState(page, { option: 'current', filter: 'sprint:current' }, 'shared link')
        await expectBoard(page, [4], [1, 2, 3], 'shared link')

        // Typed by hand, with other terms and a search: the dropdown shows it.
        await page.getByRole('searchbox', { name: 'Search items' }).fill('o')
        await page.waitForFunction(() => new URL(location.href).searchParams.get('q') === 'o')
        await typeFilter(page, 'type:story sprint:next priority:low')
        await expectState(page, { option: 'next', filter: 'type:story sprint:next priority:low' }, 'typed next')

        // The dropdown then replaces only the sprint term; the other terms and the search stay.
        await dropdown(page).selectOption({ label: 'Backlog' })
        await expectState(page, { option: 'backlog', filter: 'type:story sprint:backlog priority:low' }, 'replace among terms')
        assert.equal(new URL(page.url()).searchParams.get('q'), 'o')
        assert.equal(await page.getByRole('searchbox', { name: 'Search items' }).inputValue(), 'o')
        await shoot('5-replaces-sprint-term-keeps-others.png')

        // All sprints removes the term and nothing else.
        await dropdown(page).selectOption({ label: 'All sprints' })
        await expectState(page, { option: 'all', filter: 'type:story priority:low' }, 'cleared among terms')
        assert.equal(new URL(page.url()).searchParams.get('q'), 'o')

        // A sprint id typed by hand: a neutral custom state, the term left alone.
        await page.goto('/o/fixture/p/DEMO/board')
        await dropdown(page).waitFor()
        await typeFilter(page, `sprint:${laterSprint}`)
        await expectState(page, { option: 'custom', filter: `sprint:${laterSprint}` }, 'custom')
        await expectBoard(page, [10], [], 'custom')
        const custom = dropdown(page).locator('option:checked')
        assert.equal((await custom.textContent()).trim(), 'Custom sprint')
        assert.equal(await custom.isDisabled(), true)
        await shoot('6-custom-sprint-id.png')

        // Leaving the custom state through the dropdown drops the id term and the option.
        await dropdown(page).selectOption({ label: 'All sprints' })
        await expectState(page, { option: 'all', filter: '' }, 'cleared')
        await expectBoard(page, [4, 5, 7, 8, 9, 10], [1, 2, 3, 6], 'cleared')
        assert.equal(await dropdown(page).locator('option').count(), 4)

        // The server was asked for each choice, and never for two sprint terms at once.
        assert.ok(state.filters.includes('sprint:current') && state.filters.includes('sprint:next'))
        assert.ok(state.filters.every((filter) => filter.split(' ').filter((term) => term.startsWith('sprint:')).length <= 1))
        assert.deepEqual(state.unexpected, [])
        assert.deepEqual(state.errors, [])

        await mkdir(artifactDirectory, { recursive: true })
        for (const [name, bytes] of screenshots) await writeFile(resolve(artifactDirectory, name), bytes)
        await context.close()
    } finally {
        await browser.close()
    }
})
