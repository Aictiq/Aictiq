/**
 * Fixture-backed browser check that the item dialog uses most of a desktop screen (about 10% margin
 * left and right) and still fits a phone. Start Vite, then run
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/item-dialog-width.mjs.
 * Screenshots are written only after all assertions pass.
 */
/* global window, document, getComputedStyle */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '.artifacts/AICTIQ-144')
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
    descriptionMarkdown: 'Plan the next release with the Product and Platform teams.',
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

// From the lg breakpoint (1024px) the dialog is 80% of the screen wide, about 10% margin each side.
// Below it, it keeps the old max-w-6xl (72rem) cap with a 1rem gutter on each side. The app's rem
// follows the density setting (13.5px by default), so the expected width is computed in the page.
const viewports = [
    { name: 'desktop-1920', width: 1920, height: 1080 },
    { name: 'laptop-1440', width: 1440, height: 900 },
    { name: 'lg-1024', width: 1024, height: 768 },
    { name: 'tablet-800', width: 800, height: 1000 },
    { name: 'phone-390', width: 390, height: 844 },
]
const expectedWidth = (width, rem) =>
    width >= 1024 ? width * 0.8 : Math.min(width - 2 * rem, 72 * rem)

test('Item dialog is wide on desktop and fits small screens', { timeout: 120000 }, async () => {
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
        const context = await browser.newContext({ baseURL, viewport: viewports[0] })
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
            if (
                path.endsWith('/comments') ||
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
        for (const viewport of viewports) {
            await page.setViewportSize({ width: viewport.width, height: viewport.height })
            await page.goto('/about?item=DEMO-1')
            const dialog = page.getByRole('dialog', { name: 'DEMO-1', exact: true })
            await dialog.getByLabel('Team', { exact: true }).waitFor()
            await page.waitForTimeout(200)
            const box = await dialog.evaluate((element) => {
                const rect = element.getBoundingClientRect()
                return {
                    x: rect.left,
                    width: element.offsetWidth,
                    innerWidth: window.innerWidth,
                    rem: parseFloat(getComputedStyle(document.documentElement).fontSize),
                }
            })
            const expected = expectedWidth(viewport.width, box.rem)
            assert.ok(
                Math.abs(box.width - expected) <= 1,
                `${viewport.name}: dialog is ${box.width}px wide, expected ${expected}px`,
            )
            const left = box.x
            const right = viewport.width - box.x - box.width
            assert.ok(Math.abs(left - right) <= 1, `${viewport.name}: dialog is off centre`)
            assert.ok(left >= box.rem - 1, `${viewport.name}: dialog touches the screen edge`)
            const overflow = await page.evaluate(
                () => document.documentElement.scrollWidth - window.innerWidth,
            )
            assert.ok(overflow <= 0, `${viewport.name}: page overflows by ${overflow}px`)
            screenshots.push([
                `item-dialog-${viewport.name}.png`,
                await page.screenshot({ animations: 'disabled' }),
            ])
        }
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
