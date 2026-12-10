/**
 * Fixture-backed browser check that the item header (key, title, Save / Save & close) and the
 * description's formatting toolbar stay visible while a long ticket scrolls, in the item dialog,
 * the full-page item view and on a phone. Start Vite, then run
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/sticky-item-header.mjs.
 * Screenshots are written only after all assertions pass.
 */
/* global document, getComputedStyle */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '.artifacts/AICTIQ-146')
const tableRows = Array.from({ length: 40 }, (_, index) => `| Component ${index + 1} | ${index + 1} kg | ${index * 2} kg |`)
const longDescription = [
    'A long ticket with a large table, so the editor is taller than the screen.',
    '',
    '| Article | Theoretical | Consumed |',
    '| --- | --- | --- |',
    ...tableRows,
    '',
    ...Array.from({ length: 12 }, (_, index) => `Paragraph ${index + 1} after the table.`),
].join('\n')
const now = '2026-11-16T12:00:00Z'
const paged = (items = []) => ({ items, page: 1, pageSize: 50, totalCount: items.length })
const teams = ['Product', 'Platform'].map((name, index) => ({
    id: `team-${index + 1}`,
    name,
    key: name.toUpperCase(),
    isDefault: index === 0,
    sprintLengthDays: 14,
    workingDays: [1, 2, 3, 4, 5],
    estimationUnit: 'points',
    timeZone: null,
    memberCount: 0,
    isLead: false,
    version: 1,
}))
const initialItem = {
    id: 'item-fixture',
    key: 'DEMO-1',
    type: 'epic',
    title: 'Improve the planning experience',
    stateId: 'state-fixture',
    stateCategory: 'proposed',
    priority: 'medium',
    descriptionMarkdown: longDescription,
    descriptionHtml: '',
    assigneeId: null,
    teamId: 'team-1',
    sprintId: 'sprint-fixture',
    parentId: null,
    points: null,
    estimateHours: null,
    remainingHours: null,
    completedHours: null,
    dueDate: null,
    version: 1,
    labels: [],
    updatedAt: now,
    isWatching: false,
    watcherCount: 0,
    claimedBy: null,
    claimedAt: null,
    claimHeartbeatAt: null,
    rollup: {
        totalCount: 0,
        completedCount: 0,
        pointsTotal: 0,
        pointsCompleted: 0,
        remainingHours: 0,
    },
}

const comments = Array.from({ length: 12 }, (_, index) => ({
    id: `comment-${index + 1}`,
    author: { id: 'user-fixture', displayName: 'Fixture Reviewer', avatarKey: null, isAgent: false },
    bodyMarkdown: `Review note ${index + 1}.`,
    bodyHtml: `<p>Review note ${index + 1}.</p>`,
    createdAt: now,
    editedAt: null,
    deletedAt: null,
    mentions: [],
    canReact: false,
    reactions: [],
    revisions: [],
    parentCommentId: null,
}))

/** Rectangles of the sticky parts, the description editor and the scroll area, in px. */
async function layout(page, scroller) {
    return page.evaluate((scrollerSelector) => {
        const rect = (element) => {
            const box = element.getBoundingClientRect()
            return { top: box.top, bottom: box.bottom, visible: box.height > 0 }
        }
        const toolbar = document.querySelector('[role="toolbar"][aria-label="Formatting"]')
        const scrollArea = document.querySelector(scrollerSelector)
        const mobileBar = document.querySelector('[data-testid="item-save-close"]').parentElement
        return {
            header: rect(document.querySelector('[data-testid="item-header"]')),
            mobileBar: rect(mobileBar),
            toolbar: rect(toolbar),
            editor: rect(toolbar.parentElement),
            scroller: { top: scrollArea.getBoundingClientRect().top + scrollArea.clientTop },
            rows: toolbar.parentElement.querySelectorAll('table tr').length,
        }
    }, scroller)
}

/** The description's toolbar; comment boxes further down have their own. */
const toolbar = (page) => page.getByRole('toolbar', { name: 'Formatting' }).first()

const near = (actual, expected, message) =>
    assert.ok(Math.abs(actual - expected) <= 1.5, `${message}: ${actual} vs ${expected}`)

/** Put the cursor in the table's last row, check the sticky parts, delete that row, scroll past. */
async function checkScrolling(page, { name, scroller, stickyBar }) {
    const lastCell = page.locator('.ProseMirror table tr:last-child td').first()
    await lastCell.click()
    await page.getByRole('group', { name: 'Table' }).waitFor()
    await page.waitForTimeout(150)
    const before = await layout(page, scroller)
    const bar = before[stickyBar]
    assert.ok(before.editor.top < bar.bottom - 50, `${name}: editor top should have scrolled under the header`)
    near(bar.top, before.scroller.top, `${name}: header sits at the top of the scroll area`)
    near(before.toolbar.top, bar.bottom, `${name}: toolbar sits right below the header`)
    for (const label of ['Bold', 'Bullet list', 'Insert table', 'Delete row'])
        assert.ok(await toolbar(page).getByRole('button', { name: label, exact: true }).isVisible(), `${name}: ${label} visible`)
    if (stickyBar === 'header')
        assert.ok(await page.getByTestId('item-save-close').filter({ visible: true }).isVisible())
    const shot = await page.screenshot({ animations: 'disabled' })
    await toolbar(page).getByRole('button', { name: 'Delete row', exact: true }).click()
    await page.waitForTimeout(100)
    const afterDelete = await layout(page, scroller)
    assert.equal(afterDelete.rows, before.rows - 1, `${name}: Delete row removed a row`)
    assert.ok(await page.getByTestId('item-save-close').filter({ visible: true }).isEnabled(), `${name}: the item is dirty`)
    // Once the editor has scrolled past, its toolbar leaves with it instead of floating on.
    await page.evaluate((selector) => {
        const area = document.querySelector(selector)
        const editor = document.querySelector('[role="toolbar"][aria-label="Formatting"]').parentElement
        area.scrollTop += editor.getBoundingClientRect().bottom - area.getBoundingClientRect().top
    }, scroller)
    await page.waitForTimeout(100)
    const past = await layout(page, scroller)
    assert.ok(past.editor.bottom <= past[stickyBar].bottom + 1, `${name}: editor scrolled past ${JSON.stringify(past)}`)
    assert.ok(past.toolbar.bottom <= past.editor.bottom + 1, `${name}: toolbar left with its editor`)
    near(past[stickyBar].top, past.scroller.top, `${name}: header still at the top`)
    return shot
}

test('Item header and editor toolbar stay visible while a long ticket scrolls', { timeout: 120000 }, async () => {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    const screenshots = []
    try {
        const role = 'member'
        const isArchived = false
        const item = { ...initialItem }
        const unexpected = []
        const context = await browser.newContext({ baseURL, viewport: { width: 1440, height: 900 } })
        context.setDefaultTimeout(10000)
        const errors = []
        const org = {
            id: 'org-fixture',
            slug: 'fixture',
            name: 'Fixture Studio',
            role,
            canOperateFactory: false,
        }
        const project = {
            id: 'project-fixture',
            key: 'DEMO',
            name: 'Demo product',
            description: null,
            visibility: 'private',
            icon: null,
            color: null,
            isArchived,
            createdAt: now,
            role,
            version: 1,
        }
        await context.route('**/*', async (route) => {
            const url = new URL(route.request().url())
            if (url.origin !== new URL(baseURL).origin) return route.abort()
            if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
            if (!url.pathname.startsWith('/api/')) return route.continue()
            const path = url.pathname.replace(/\/$/, '')
            const json = (body) =>
                route.fulfill({
                    status: 200,
                    contentType: 'application/json',
                    body: JSON.stringify(body),
                })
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
                return json({
                    version: 'fixture',
                    updateCheck: { enabled: false, repository: null },
                })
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
            if (path.endsWith('/items/DEMO-1')) return json(item)
            if (path.endsWith('/teams')) return json(teams)
            if (path.endsWith('/board')) return json({ columns: [], items: [], totalCount: 0 })
            if (path.endsWith('/workflows'))
                return json([
                    {
                        id: 'workflow-fixture',
                        states: [{ id: 'state-fixture', name: 'Proposed', category: 'proposed' }],
                    },
                ])
            // Enough discussion below the description that it can scroll fully out of view.
            if (path.endsWith('/comments')) return json(paged(comments))
            if (
                path.endsWith('/history') ||
                path === '/api/v1/orgs/fixture/members'
            )
                return json(paged())
            if (
                [
                    '/watch',
                    '/relations',
                    '/links',
                    '/watchers',
                    '/children',
                    '/labels',
                    '/github/bindings',
                    '/projects/DEMO/members',
                ].some((suffix) => path.endsWith(suffix))
            )
                return json([])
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
            unexpected.push(path)
            return route.fulfill({
                status: 404,
                contentType: 'application/json',
                body: '{}',
            })
        })
        const page = await context.newPage()
        page.on('pageerror', (error) => errors.push(error.message))

        // Item dialog on a laptop: the dialog itself scrolls.
        await page.goto('/about?item=DEMO-1')
        const dialog = page.getByRole('dialog', { name: 'DEMO-1', exact: true })
        await dialog.getByLabel('Team', { exact: true }).waitFor()
        const header = page.getByTestId('item-header')
        assert.match(await header.innerText(), /DEMO-1/)
        assert.equal(await header.locator('#item-title').inputValue(), initialItem.title)
        screenshots.push([
            'dialog-table-actions-sticky.png',
            await checkScrolling(page, { name: 'dialog', scroller: '[role="dialog"]', stickyBar: 'header' }),
        ])
        screenshots.push(['dialog-scrolled-past-editor.png', await page.screenshot({ animations: 'disabled' })])

        // Full-page item view: the shell's main area scrolls.
        await page.goto('/o/fixture/p/DEMO/items/DEMO-1')
        await page.getByLabel('Team', { exact: true }).waitFor()
        screenshots.push([
            'full-page-table-actions-sticky.png',
            await checkScrolling(page, { name: 'full page', scroller: '#main-content', stickyBar: 'header' }),
        ])

        // Phone: the existing action bar stays the sticky header; the title scrolls away as before.
        await page.setViewportSize({ width: 390, height: 844 })
        await page.goto('/about?item=DEMO-1')
        await dialog.getByLabel('Team', { exact: true }).waitFor()
        const phone = await layout(page, '[role="dialog"]')
        assert.equal(await header.evaluate((element) => getComputedStyle(element).position), 'static')
        assert.ok(phone.mobileBar.visible, 'phone action bar is shown')
        screenshots.push([
            'phone-table-actions-sticky.png',
            await checkScrolling(page, { name: 'phone', scroller: '[role="dialog"]', stickyBar: 'mobileBar' }),
        ])

        assert.deepEqual(errors, [])
        assert.deepEqual(unexpected, [])
        await context.close()
        await mkdir(artifactDirectory, { recursive: true })
        for (const [name, bytes] of screenshots)
            await writeFile(resolve(artifactDirectory, name), bytes)
    } finally {
        await browser.close()
    }
})
