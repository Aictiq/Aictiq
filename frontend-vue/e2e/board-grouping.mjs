/**
 * Fixture-backed browser check of the board's Group dropdown in the real Vue app: each option
 * puts the cards under the right headings in the same order in every column, the choice lives in
 * the URL and beats the team default, and filters, collapsed columns, counts, WIP limits, drag and
 * drop, keyboard moves and loading more cards work while grouped. Start Vite, then run
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/board-grouping.mjs.
 * No live backend or account is used. Optional: E2E_BASE_URL, CHROMIUM_PATH, E2E_ARTIFACT_DIR.
 * Only local requests are permitted, and screenshots are written only after all checks pass.
 */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '../.artifacts/AICTIQ-165')
const now = '2026-12-14T09:00:00Z'
const people = { ana: '0193a000-0000-7000-8000-0000000000a1', left: '0193a000-0000-7000-8000-0000000000a2' }
const viewer = 'user-fixture'
// Named against their dates, so ordering by name would show.
const sprints = [
    { id: '0193a000-0000-7000-8000-000000000002', name: 'Autumn polish', startsOn: '2026-12-21', endsOn: '2027-01-04', state: 'planned' },
    { id: '0193a000-0000-7000-8000-000000000001', name: 'Winter launch', startsOn: '2026-12-07', endsOn: '2026-12-21', state: 'active' },
]
const [nextSprint, activeSprint] = sprints.map((sprint) => sprint.id)
const search = { key: 'DEMO-101', title: 'Search' }
const checkout = { key: 'DEMO-102', title: 'Checkout' }
const payments = { key: 'DEMO-103', title: 'Payments' }
const ui = { id: 'label-ui', name: 'ui', color: '#2563eb', group: null }
const api = { id: 'label-api', name: 'api', color: '#16a34a', group: null }

const card = (number, title, columnId, fields = {}) => ({
    id: `item-${number}`,
    key: `DEMO-${number}`,
    type: number % 3 === 0 ? 'bug' : 'story',
    title,
    stateId: `state-${columnId}`,
    boardColumnId: `column-${columnId}`,
    stateCategory: columnId === 'todo' ? 'proposed' : 'active',
    priority: 'none',
    descriptionMarkdown: '',
    descriptionHtml: '',
    assigneeId: null,
    assigneeName: null,
    epic: null,
    feature: null,
    teamId: 'team-fixture',
    sprintId: null,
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
    ...fields,
})
const left = { assigneeId: people.left, assigneeName: 'Lena Leaver' }
const ana = { assigneeId: people.ana, assigneeName: 'Ana Horvat' }
const me = { assigneeId: viewer, assigneeName: 'Fixture Reviewer' }
/** In rank order. */
const startingCards = () => [
    card(1, 'Wishlist sharing', 'todo', { priority: 'low' }),
    card(2, 'Saved payment methods', 'todo', { ...me, epic: checkout, feature: payments, priority: 'urgent', labels: [api, ui], sprintId: nextSprint }),
    card(3, 'Slow product search', 'todo', { ...left, epic: search, priority: 'medium', labels: [ui], sprintId: activeSprint }),
    card(4, 'Invoice PDF layout', 'todo', { ...ana, epic: checkout, priority: 'urgent', sprintId: activeSprint }),
    card(5, 'Login redirect loop', 'doing', { epic: search, priority: 'high', labels: [ui], sprintId: nextSprint }),
    card(6, 'Coupon rounding error', 'doing', { ...ana, epic: checkout, feature: payments, labels: [api], sprintId: activeSprint }),
]
const DOING_WIP_LIMIT = 3

async function fixture(browser, { cards = startingCards(), teamDefault = 'none', role = 'member' } = {}) {
    const context = await browser.newContext({
        baseURL,
        timezoneId: 'UTC',
        locale: 'en-US',
        viewport: { width: 1440, height: 800 },
    })
    context.setDefaultTimeout(10000)
    const state = { cards, teamDefault, requests: [], moves: [], saves: [], errors: [], unexpected: [] }
    const org = {
        id: 'org-fixture',
        slug: 'fixture',
        name: 'Fixture Studio',
        role,
        canOperateFactory: role !== 'guest',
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
        role,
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
            if (route.request().method() === 'PUT') {
                const body = route.request().postDataJSON()
                state.saves.push(body)
                state.teamDefault = body.swimlane
            }
            state.requests.push(url.search)
            const term = (url.searchParams.get('filter') ?? '').match(/^type:(\w+)$/)?.[1]
            const text = (url.searchParams.get('q') ?? '').toLowerCase()
            const assignees = url.searchParams.get('assigneeIds')?.split(',')
            const take = Number(url.searchParams.get('take') ?? 50)
            const expand = new Map((url.searchParams.get('expand') ?? '').split(',').filter(Boolean).map((part) => part.split(':')))
            const matching = state.cards.filter(
                (item) =>
                    (!term || item.type === term) &&
                    item.title.toLowerCase().includes(text) &&
                    (!assignees || assignees.includes(item.assigneeId)),
            )
            const column = (id, name, generalState, wipLimit) => {
                const own = matching.filter((item) => item.boardColumnId === `column-${id}`)
                return {
                    id: `column-${id}`,
                    name,
                    stateIds: [`state-${id}`],
                    generalState,
                    wipLimit,
                    count: own.length,
                    wipExceeded: wipLimit !== null && own.length > wipLimit,
                    cards: own.slice(0, Number(expand.get(`column-${id}`) ?? take)),
                }
            }
            return json({
                id: 'board-fixture',
                teamId: team.id,
                kind: 'kanban',
                swimlane: state.teamDefault,
                cardFields: [],
                types: ['story', 'bug'],
                version: 1,
                columns: [column('todo', 'To do', 'new', null), column('doing', 'Doing', 'doing', DOING_WIP_LIMIT)],
            })
        }
        if (path.endsWith('/board-move')) {
            // As the server does: the column, the state and the rank change, nothing else.
            const key = path.split('/').at(-2)
            const body = route.request().postDataJSON()
            state.moves.push({ key, ...body })
            const from = state.cards.findIndex((item) => item.key === key)
            const [item] = state.cards.splice(from, 1)
            const moved = { ...item, stateId: body.toStateId, boardColumnId: body.toColumnId, version: item.version + 1 }
            const after = state.cards.findIndex((entry) => entry.key === body.afterKey)
            state.cards.splice(after + 1, 0, moved)
            return json(moved)
        }
        if (path.endsWith('/teams/team-fixture/sprints')) return json(sprints)
        if (path.endsWith('/projects/DEMO/members'))
            return json([
                { userId: people.ana, displayName: 'Ana Horvat', email: null, avatarKey: null, isAgent: false },
                { userId: viewer, displayName: 'Fixture Reviewer', email: null, avatarKey: null, isAgent: false },
            ])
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
            ['/labels', '/github/bindings'].some((suffix) =>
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

const trigger = (page) => page.getByTestId('board-group')
const column = (page, name) => page.getByRole('region', { name: 'Kanban board' }).locator(`section[aria-label="${name}"]`)
const cardIn = (page, name, number) => column(page, name).locator('[data-board-card]').filter({ hasText: new RegExp(`DEMO-${number}(?!\\d)`) })
const urlGroup = (page) => new URL(page.url()).searchParams.get('group')
const keys = (numbers) => numbers.map((number) => `DEMO-${number}`)

async function choose(page, option) {
    await trigger(page).click()
    await page.getByRole('menuitemradio', { name: option, exact: true }).click()
    await page.getByRole('menu').waitFor({ state: 'detached' })
}
/** A column as it reads: each heading with the card keys under it, null when ungrouped. */
const groupsIn = (page, name) =>
    column(page, name).evaluate((section) =>
        [...section.querySelectorAll('section')]
            .map((group) => [
                group.querySelector('[data-testid="board-group-heading"]')?.textContent.trim() ?? null,
                [...group.querySelectorAll('[data-board-card]')].map((node) => node.textContent.match(/DEMO-\d+/)[0]),
            ])
            .filter(([, cards]) => cards.length),
    )
async function expectGroups(page, name, expected, message) {
    const wanted = JSON.stringify(expected.map(([label, numbers]) => [label, keys(numbers)]))
    const deadline = Date.now() + 8000
    let seen
    do {
        seen = JSON.stringify(await groupsIn(page, name))
        if (seen === wanted) return
        await page.waitForTimeout(100)
    } while (Date.now() < deadline)
    assert.equal(seen, wanted, `${message}: ${name}`)
}
const countIn = async (page, name) => (await column(page, name).locator('header span.text-xs').first().textContent()).trim()
async function focusedCard(page) {
    return page.evaluate(() => globalThis.document.activeElement?.textContent.match(/DEMO-\d+/)?.[0] ?? null)
}

const ungrouped = { 'To do': [[null, [1, 2, 3, 4]]], Doing: [[null, [5, 6]]] }
const expected = {
    Assignee: {
        'To do': [['Ana Horvat', [4]], ['Fixture Reviewer', [2]], ['Lena Leaver', [3]], ['Unassigned', [1]]],
        Doing: [['Ana Horvat', [6]], ['Unassigned', [5]]],
    },
    Epic: {
        'To do': [['DEMO-102 Checkout', [2, 4]], ['DEMO-101 Search', [3]], ['No epic', [1]]],
        Doing: [['DEMO-102 Checkout', [6]], ['DEMO-101 Search', [5]]],
    },
    Feature: {
        'To do': [['DEMO-103 Payments', [2]], ['No feature', [1, 3, 4]]],
        Doing: [['DEMO-103 Payments', [6]], ['No feature', [5]]],
    },
    Label: {
        'To do': [['api', [2]], ['ui', [2, 3]], ['No label', [1, 4]]],
        Doing: [['api', [6]], ['ui', [5]]],
    },
    Priority: {
        'To do': [['Urgent', [2, 4]], ['Medium', [3]], ['Low', [1]]],
        Doing: [['High', [5]], ['No priority', [6]]],
    },
    Sprint: {
        'To do': [['Winter launch', [3, 4]], ['Autumn polish', [2]], ['No sprint', [1]]],
        Doing: [['Winter launch', [6]], ['Autumn polish', [5]]],
    },
}
async function expectBoard(page, groups, message) {
    for (const name of ['To do', 'Doing']) await expectGroups(page, name, groups[name], message)
}

async function withBrowser(run) {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    try {
        await run(browser)
    } finally {
        await browser.close()
    }
}
const boardPath = '/o/fixture/p/DEMO/board'
function assertClean(state) {
    assert.deepEqual(state.unexpected, [])
    assert.deepEqual(state.errors, [])
}

test('a guest groups the board by every option, and the choice lives in the URL', { timeout: 120000 }, () =>
    withBrowser(async (browser) => {
        const { context, page, state } = await fixture(browser, { role: 'guest' })
        const screenshots = []
        const shoot = async (name) =>
            screenshots.push([name, await page.screenshot({ animations: 'disabled', clip: { x: 0, y: 0, width: 1440, height: 800 } })])
        await page.goto(boardPath)
        await trigger(page).waitFor()
        await expectBoard(page, ungrouped, 'no grouping')
        assert.equal((await trigger(page).textContent()).trim(), 'Group')

        await trigger(page).click()
        assert.deepEqual(await page.getByRole('menuitemradio').allInnerTexts().then((all) => all.map((text) => text.trim())), ['None', ...Object.keys(expected)])
        await page.keyboard.press('Escape')

        for (const [option, groups] of Object.entries(expected)) {
            await choose(page, option)
            await expectBoard(page, groups, option)
            assert.equal((await trigger(page).textContent()).trim(), `Group: ${option}`)
            assert.equal(urlGroup(page), option.toLowerCase())
            // A card under two labels still counts once.
            assert.equal(await countIn(page, 'To do'), '4')
            assert.equal(await countIn(page, 'Doing'), `2/${DOING_WIP_LIMIT}`)
            await shoot(`group-${option.toLowerCase()}.png`)
        }
        await choose(page, 'Assignee')
        await trigger(page).click()
        await page.getByRole('menu').waitFor()
        await shoot('group-menu.png')
        await page.keyboard.press('Escape')

        // Reload and a shared link keep it; another viewer of the plain link sees no grouping.
        await page.reload()
        await expectBoard(page, expected.Assignee, 'after reload')
        await page.goto(`${boardPath}?group=epic`)
        await expectBoard(page, expected.Epic, 'shared link')
        await choose(page, 'None')
        await expectBoard(page, ungrouped, 'back to none')
        assert.equal((await trigger(page).textContent()).trim(), 'Group')
        await page.goto(boardPath)
        await expectBoard(page, ungrouped, 'plain link')
        assert.deepEqual(state.saves, [])
        assertClean(state)

        await mkdir(artifactDirectory, { recursive: true })
        for (const [name, bytes] of screenshots) await writeFile(resolve(artifactDirectory, name), bytes)
        await context.close()
    }),
)

test('the team default applies without a choice, and none overrides it', { timeout: 60000 }, () =>
    withBrowser(async (browser) => {
        const { context, page, state } = await fixture(browser, { teamDefault: 'priority', role: 'admin' })
        await page.goto(boardPath)
        await trigger(page).waitFor()
        await expectBoard(page, expected.Priority, 'team default')
        assert.equal((await trigger(page).textContent()).trim(), 'Group: Priority')
        assert.equal(urlGroup(page), null)

        await choose(page, 'None')
        await expectBoard(page, ungrouped, 'none over the default')
        await page.reload()
        await expectBoard(page, ungrouped, 'none after reload')

        // The renamed setting offers the same options, opens on the stored one and saves a new one.
        await page.goto(boardPath)
        await expectBoard(page, expected.Priority, 'default again')
        await page.getByRole('button', { name: 'Board settings' }).click()
        const setting = page.getByRole('combobox', { name: 'Default grouping' })
        assert.equal(await setting.inputValue(), 'priority')
        assert.deepEqual(await setting.locator('option').allTextContents().then((all) => all.map((text) => text.trim())), ['None', ...Object.keys(expected)])
        const dialog = await page.screenshot({ animations: 'disabled' })
        await setting.selectOption('sprint')
        await page.getByRole('dialog').getByRole('button', { name: /save/i }).click()
        await expectBoard(page, expected.Sprint, 'new default')
        assert.equal(state.saves[0].swimlane, 'sprint')
        assertClean(state)
        await mkdir(artifactDirectory, { recursive: true })
        await writeFile(resolve(artifactDirectory, 'default-grouping.png'), dialog)
        await context.close()
    }),
)

test('filters, collapsed columns, drag and drop and keyboard moves work while grouped', { timeout: 120000 }, () =>
    withBrowser(async (browser) => {
        const { context, page, state } = await fixture(browser)
        await page.goto(`${boardPath}?group=label`)
        await expectBoard(page, expected.Label, 'start')

        // Search, a filter term and "Only mine" narrow the groups, not the grouping.
        await page.getByRole('searchbox', { name: 'Search items' }).fill('login')
        await expectBoard(page, { 'To do': [], Doing: [['ui', [5]]] }, 'search')
        assert.equal(urlGroup(page), 'label')
        await page.getByRole('searchbox', { name: 'Search items' }).fill('')
        await expectBoard(page, expected.Label, 'search cleared')
        await page.getByRole('textbox', { name: 'Advanced filter' }).fill('type:bug')
        await page.getByRole('textbox', { name: 'Advanced filter' }).press('Enter')
        await expectBoard(page, { 'To do': [['ui', [3]]], Doing: [['api', [6]]] }, 'filter')
        await page.getByRole('textbox', { name: 'Advanced filter' }).fill('')
        await page.getByRole('textbox', { name: 'Advanced filter' }).press('Enter')
        await page.getByRole('button', { name: 'Only mine' }).click()
        await expectBoard(page, { 'To do': [['api', [2]], ['ui', [2]]], Doing: [] }, 'only mine')
        await page.getByRole('button', { name: 'Only mine' }).click()
        await expectBoard(page, expected.Label, 'filters cleared')

        // Arrow keys follow the screen, through both copies of a card and past a collapsed column.
        assert.equal(await page.locator('[data-board-card][tabindex="0"]').count(), 1)
        await page.locator('[data-board-card][tabindex="0"]').focus()
        const walked = [await focusedCard(page)]
        for (let step = 0; step < 6; step++) {
            await page.keyboard.press('ArrowDown')
            walked.push(await focusedCard(page))
        }
        assert.deepEqual(walked, keys([2, 2, 3, 1, 4, 6, 5]))
        await page.keyboard.press('Home')
        assert.equal(await focusedCard(page), 'DEMO-2')
        await page.getByRole('button', { name: 'Toggle To do' }).click()
        await expectGroups(page, 'To do', [], 'collapsed')
        await expectGroups(page, 'Doing', expected.Label.Doing, 'beside a collapsed column')
        assert.equal(await page.locator('[data-board-card][tabindex="0"]').count(), 1)
        await page.getByRole('button', { name: 'Toggle To do' }).click()

        // Grouped by assignee: a card dropped on somebody else's changes column and rank only.
        await choose(page, 'Assignee')
        await expectBoard(page, expected.Assignee, 'assignee')
        await cardIn(page, 'To do', 3).dragTo(cardIn(page, 'Doing', 6), { sourcePosition: { x: 100, y: 5 }, targetPosition: { x: 100, y: 5 } })
        await expectGroups(page, 'Doing', [['Ana Horvat', [6]], ['Lena Leaver', [3]], ['Unassigned', [5]]], 'after the drop')
        assert.equal(await countIn(page, 'To do'), '3')
        assert.equal(await countIn(page, 'Doing'), `3/${DOING_WIP_LIMIT}`)
        const { version, force, ...moved } = state.moves[0]
        assert.deepEqual(moved, { key: 'DEMO-3', toStateId: 'state-doing', toColumnId: 'column-doing', afterKey: 'DEMO-5' })
        assert.deepEqual([version, force], [1, false])
        assert.deepEqual(state.cards.map((item) => item.key), keys([1, 2, 4, 5, 3, 6]))

        // The keyboard moves a card to the next column, to the end of its rank.
        await cardIn(page, 'To do', 4).focus()
        await page.keyboard.press('ArrowRight')
        await expectGroups(page, 'Doing', [['Ana Horvat', [6, 4]], ['Lena Leaver', [3]], ['Unassigned', [5]]], 'keyboard move')
        assert.equal(state.moves[1].afterKey, 'DEMO-6')
        await column(page, 'Doing').getByLabel('WIP limit exceeded').waitFor()
        assert.equal(await countIn(page, 'Doing'), `4/${DOING_WIP_LIMIT}`)
        assertClean(state)
        await context.close()
    }),
)

test('groups fill up as a long column is scrolled', { timeout: 60000 }, () =>
    withBrowser(async (browser) => {
        const many = Array.from({ length: 70 }, (_, index) =>
            card(index + 1, `Card ${index + 1}`, 'todo', index % 2 ? { priority: 'high' } : {}),
        )
        const { context, page, state } = await fixture(browser, { cards: many })
        await page.goto(`${boardPath}?group=priority`)
        const todo = column(page, 'To do')
        await todo.getByTestId('board-group-heading').first().waitFor()
        assert.equal(await countIn(page, 'To do'), '70')
        // The heading names the group and does not pass a partial count off as the total.
        assert.deepEqual(await todo.getByTestId('board-group-heading').allInnerTexts(), ['High', 'No priority'])
        const deadline = Date.now() + 15000
        while ((await todo.locator('[data-board-card]').count()) < 70 && Date.now() < deadline) {
            await todo.locator('[data-board-card]').last().scrollIntoViewIfNeeded()
            await page.mouse.move(400, 500)
            await page.mouse.wheel(0, 4000)
            await page.waitForTimeout(150)
        }
        const numbers = many.map((item) => Number(item.key.slice(5)))
        await expectGroups(page, 'To do', [['High', numbers.filter((n) => n % 2 === 0)], ['No priority', numbers.filter((n) => n % 2)]], 'all loaded')
        assert.ok(state.requests.some((query) => query.includes('expand=')))
        assertClean(state)
        await context.close()
    }),
)
