/**
 * Fixture-backed browser regression for archive export and import. Start Vite, then run:
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/archives.mjs
 * Optional: E2E_BASE_URL, CHROMIUM_PATH, E2E_ARTIFACT_DIR.
 * No live account or backend is used; screenshots are saved only after all checks pass.
 */
import assert from 'node:assert/strict'
import { Buffer } from 'node:buffer'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '../.artifacts/AICTIQ-142')
const now = '2026-12-09T12:00:00Z'
const expires = '2026-12-16T12:00:00Z'
const org = (role) => ({
    id: 'org-fixture',
    slug: 'fixture',
    name: 'Fixture Studio',
    role,
    canOperateFactory: role !== 'guest',
    weekStart: 'monday',
    createdAt: now,
    version: 1,
})
const project = (role) => ({
    id: 'project-fixture',
    key: 'SHOP',
    name: 'Web shop',
    description: 'Storefront and checkout',
    visibility: 'organization',
    icon: null,
    color: null,
    isArchived: false,
    createdAt: now,
    role,
    version: 1,
})
const exportJob = (overrides) => ({
    id: 'export-1',
    scope: 'project',
    projectKey: 'SHOP',
    status: 'running',
    totalSteps: 40,
    processedSteps: 14,
    items: 0,
    attachments: 0,
    missingAttachments: 0,
    fileName: null,
    sizeBytes: null,
    error: null,
    createdAt: now,
    startedAt: now,
    completedAt: null,
    expiresAt: null,
    downloadUrl: null,
    ...overrides,
})
const archiveProjects = [
    {
        sourceKey: 'SHOP',
        name: 'Web shop',
        items: 128,
        attachments: 23,
        wikiPages: 6,
        keyTaken: true,
        suggestedKey: 'SHOP2',
        targetKey: null,
        created: false,
    },
    {
        sourceKey: 'OPS',
        name: 'Operations',
        items: 41,
        attachments: 2,
        wikiPages: 3,
        keyTaken: false,
        suggestedKey: 'OPS',
        targetKey: null,
        created: false,
    },
]
const importJob = (overrides) => ({
    id: 'import-1',
    fileName: 'fixture-studio-2026-12-09.zip',
    sizeBytes: 18_400_000,
    scope: 'organization',
    status: 'uploaded',
    sourceOrganization: 'Fixture Studio',
    exportedAt: now,
    projects: archiveProjects,
    totalSteps: 0,
    processedSteps: 0,
    failures: [],
    error: null,
    createdAt: now,
    startedAt: null,
    completedAt: null,
    ...overrides,
})

async function newContext(browser, role, writes, unexpected) {
    const context = await browser.newContext({
        baseURL,
        viewport: { width: 1440, height: 1000 },
        colorScheme: 'dark',
    })
    context.setDefaultTimeout(10000)
    let exportPolls = 0
    let importPolls = 0
    let exports = [
        exportJob({
            id: 'export-0',
            status: 'completed',
            processedSteps: 40,
            items: 128,
            attachments: 23,
            missingAttachments: 1,
            fileName: 'fixture-SHOP-2026-12-08.zip',
            sizeBytes: 9_600_000,
            createdAt: '2026-12-08T09:30:00Z',
            completedAt: '2026-12-08T09:31:00Z',
            expiresAt: '2026-12-15T09:31:00Z',
            downloadUrl: '/orgs/fixture/projects/SHOP/archive-exports/export-0/download',
        }),
    ]
    await context.route('**/*', async (route) => {
        const request = route.request()
        const url = new URL(request.url())
        if (url.origin !== new URL(baseURL).origin) return route.abort()
        if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
        if (!url.pathname.startsWith('/api/')) return route.continue()
        const path = url.pathname
        const method = request.method()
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
        if (path === '/api/v1/orgs') return json([org(role.org)])
        if (path === '/api/v1/orgs/fixture') return json(org(role.org))
        if (path === '/api/v1/orgs/fixture/projects') return json([project(role.project)])
        if (path === '/api/v1/orgs/fixture/projects/SHOP') return json(project(role.project))
        if (path.endsWith('/teams')) return json([])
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

        const projectExports = '/api/v1/orgs/fixture/projects/SHOP/archive-exports'
        if (path === projectExports && method === 'POST') {
            writes.push({ path: 'export' })
            exports = [exportJob({ processedSteps: 0, status: 'pending' }), ...exports]
            return json(exports[0], 202)
        }
        if (path === projectExports && method === 'GET') {
            if (exports[0].id === 'export-1') {
                exportPolls += 1
                exports[0] =
                    exportPolls < 2
                        ? exportJob({})
                        : exportJob({
                              status: 'completed',
                              processedSteps: 40,
                              items: 128,
                              attachments: 23,
                              fileName: 'fixture-SHOP-2026-12-09.zip',
                              sizeBytes: 9_700_000,
                              completedAt: now,
                              expiresAt: expires,
                              downloadUrl: `${projectExports.slice(7)}/export-1/download`,
                          })
            }
            return json(exports)
        }
        if (path === '/api/v1/orgs/fixture/archive-exports' && method === 'GET') return json([])

        const imports = '/api/v1/orgs/fixture/archive-imports'
        if (path === imports && method === 'GET') return json([])
        if (path === imports && method === 'POST') {
            writes.push({ path: 'upload', type: request.headers()['content-type'] })
            return json(importJob({}), 201)
        }
        if (path === `${imports}/import-1/start` && method === 'POST') {
            const body = request.postDataJSON()
            writes.push({ path: 'start', body })
            if (body.keys.OPS === 'SHOP2')
                return json(
                    {
                        title: 'One or more validation errors occurred.',
                        status: 400,
                        errors: { 'keys.OPS': ['SHOP2 is already used by another project.'] },
                    },
                    400,
                )
            return json(
                importJob({
                    status: 'pending',
                    totalSteps: 200,
                    projects: archiveProjects.map((entry) => ({
                        ...entry,
                        targetKey: body.keys[entry.sourceKey],
                    })),
                }),
                202,
            )
        }
        if (path === `${imports}/import-1` && method === 'GET') {
            importPolls += 1
            const projects = archiveProjects.map((entry) => ({
                ...entry,
                targetKey: entry.sourceKey === 'SHOP' ? 'SHOP2' : 'OPS',
                created: importPolls > 1,
            }))
            if (importPolls === 1)
                return json(
                    importJob({
                        status: 'running',
                        totalSteps: 200,
                        processedSteps: 87,
                        startedAt: now,
                        projects,
                    }),
                )
            return json(
                importJob({
                    status: 'completed',
                    totalSteps: 200,
                    processedSteps: 200,
                    startedAt: now,
                    completedAt: now,
                    projects,
                    failures: [
                        {
                            project: 'OPS',
                            kind: 'person',
                            reason: 'Former Contractor (former@example.invalid) is not a member here; their items keep the name in a note.',
                        },
                    ],
                }),
            )
        }
        unexpected.push(`${method} ${path}`)
        return json({}, 404)
    })
    return context
}

async function launch() {
    return chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
}

test(
    'a project member exports the project and sees the download',
    { timeout: 120000 },
    async () => {
        const browser = await launch()
        const screenshots = []
        try {
            const writes = []
            const unexpected = []
            const errors = []
            const context = await newContext(
                browser,
                { org: 'member', project: 'member' },
                writes,
                unexpected,
            )
            const page = await context.newPage()
            page.on('pageerror', (error) => errors.push(error.message))
            await page.goto('/o/fixture/p/SHOP/settings/general')
            await page.getByRole('heading', { name: 'Export project data' }).waitFor()

            // The earlier export is ready and reports its missing attachment.
            await page.getByTestId('archive-missing').getByText('listed in manifest.json').waitFor()
            const download = page.getByRole('link', { name: 'Download' })
            assert.equal(
                await download.getAttribute('href'),
                '/api/v1/orgs/fixture/projects/SHOP/archive-exports/export-0/download',
            )

            await page.getByRole('button', { name: 'Export project data' }).click()
            await page.getByRole('progressbar', { name: 'Export progress' }).waitFor()
            assert.ok(
                await page.getByRole('button', { name: 'Export project data' }).isDisabled(),
                'a second export cannot start while one runs',
            )
            await page.getByText('An export is in progress.').waitFor()
            screenshots.push([
                'project-export-running.png',
                await page.screenshot({ fullPage: true }),
            ])

            await page.getByRole('link', { name: 'Download' }).nth(1).waitFor({ timeout: 15000 })
            assert.equal(await page.getByRole('progressbar').count(), 0)
            assert.equal(
                await page.getByRole('link', { name: 'Download' }).first().getAttribute('href'),
                '/api/v1/orgs/fixture/projects/SHOP/archive-exports/export-1/download',
            )
            await page.getByText('128 items').first().waitFor()
            await page.mouse.move(0, 0)
            screenshots.push([
                'project-export-ready.png',
                await page.screenshot({ fullPage: true }),
            ])
            assert.deepEqual(
                writes.map((write) => write.path),
                ['export'],
            )
            assert.deepEqual(errors, [])
            assert.deepEqual(unexpected, [])
            await context.close()

            // A guest gets no export section.
            const guestUnexpected = []
            const guest = await newContext(
                browser,
                { org: 'guest', project: 'guest' },
                [],
                guestUnexpected,
            )
            const guestPage = await guest.newPage()
            await guestPage.goto('/o/fixture/p/SHOP/settings/general')
            await guestPage.waitForLoadState('networkidle')
            assert.equal(
                await guestPage.getByRole('heading', { name: 'Export project data' }).count(),
                0,
            )
            assert.deepEqual(guestUnexpected, [])
            await guest.close()

            await mkdir(artifactDirectory, { recursive: true })
            for (const [name, bytes] of screenshots)
                await writeFile(resolve(artifactDirectory, name), bytes)
        } finally {
            await browser.close()
        }
    },
)

test(
    'an org admin uploads an archive, picks keys and imports it',
    { timeout: 120000 },
    async () => {
        const browser = await launch()
        const screenshots = []
        try {
            const writes = []
            const unexpected = []
            const errors = []
            const context = await newContext(
                browser,
                { org: 'admin', project: 'admin' },
                writes,
                unexpected,
            )
            const page = await context.newPage()
            page.on('pageerror', (error) => errors.push(error.message))

            // Org General offers the org export and a way to the import.
            await page.goto('/o/fixture/settings/general')
            await page.getByRole('heading', { name: 'Export organization data' }).waitFor()
            await page.getByRole('button', { name: 'Export organization data' }).waitFor()
            await page
                .getByRole('heading', { name: 'Import from Aictiq archive' })
                .scrollIntoViewIfNeeded()
            screenshots.push(['org-general.png', await page.screenshot({ fullPage: true })])

            await page.getByRole('link', { name: 'Import from Aictiq archive' }).last().click()
            await page.waitForURL('**/o/fixture/settings/import')
            await page.locator('#archive-file').setInputFiles({
                name: 'fixture-studio-2026-12-09.zip',
                mimeType: 'application/zip',
                buffer: Buffer.from('PK fixture'),
            })
            await page.getByRole('button', { name: 'Upload' }).click()
            await page.getByTestId('archive-preview').waitFor()
            assert.match(
                writes.find((write) => write.path === 'upload').type,
                /multipart\/form-data/,
            )

            // A taken key is pre-filled with a free suggestion; both projects can be renamed.
            assert.equal(await page.getByLabel('New key for SHOP').inputValue(), 'SHOP2')
            assert.equal(await page.getByLabel('New key for OPS').inputValue(), 'OPS')
            await page.getByText('SHOP is already used here.').waitFor()

            // Putting the taken key back blocks the start.
            await page.getByLabel('New key for SHOP').fill('SHOP')
            await page.getByText('Pick a different key.').waitFor()
            assert.ok(await page.getByRole('button', { name: 'Start import' }).isDisabled())

            // The same key twice is refused in the browser.
            await page.getByLabel('New key for SHOP').fill('OPS')
            await page
                .getByText('Another project in this archive uses the same key.')
                .first()
                .waitFor()
            assert.ok(await page.getByRole('button', { name: 'Start import' }).isDisabled())

            // A key the server refuses is shown on its row.
            await page.getByLabel('New key for SHOP').fill('SHOP3')
            await page.getByLabel('New key for OPS').fill('SHOP2')
            await page.getByRole('button', { name: 'Start import' }).click()
            await page.getByText('SHOP2 is already used by another project.').waitFor()
            screenshots.push(['import-keys.png', await page.screenshot({ fullPage: true })])

            await page.getByLabel('New key for SHOP').fill('shop2')
            await page.getByLabel('New key for OPS').fill('OPS')
            await page.getByRole('button', { name: 'Start import' }).click()
            await page.getByTestId('archive-job').waitFor()
            await page.getByRole('progressbar', { name: 'Import progress' }).waitFor()
            const start = writes.filter((write) => write.path === 'start').at(-1).body
            assert.deepEqual(start.keys, { SHOP: 'SHOP2', OPS: 'OPS' })

            await page.getByTestId('archive-created').waitFor({ timeout: 15000 })
            await page.getByText('2 projects created').waitFor()
            assert.equal(
                await page.getByRole('link', { name: 'SHOP2' }).getAttribute('href'),
                '/o/fixture/p/SHOP2/dashboard',
            )
            await page.getByTestId('archive-failures').getByText('is not a member here').waitFor()
            assert.equal(
                await page
                    .getByRole('progressbar', { name: 'Import progress' })
                    .getAttribute('aria-valuenow'),
                '100',
            )
            await page.mouse.move(0, 0)
            screenshots.push(['import-result.png', await page.screenshot({ fullPage: true })])
            assert.deepEqual(errors, [])
            assert.deepEqual(unexpected, [])
            await context.close()

            // An org member sees neither the org export nor the import.
            const memberUnexpected = []
            const member = await newContext(
                browser,
                { org: 'member', project: 'member' },
                [],
                memberUnexpected,
            )
            const memberPage = await member.newPage()
            await memberPage.goto('/o/fixture/settings/import')
            await memberPage.getByTestId('archive-import-disabled').waitFor()
            assert.equal(await memberPage.locator('#archive-file').count(), 0)
            assert.deepEqual(memberUnexpected, [])
            await member.close()

            await mkdir(artifactDirectory, { recursive: true })
            for (const [name, bytes] of screenshots)
                await writeFile(resolve(artifactDirectory, name), bytes)
        } finally {
            await browser.close()
        }
    },
)
