/**
 * Fixture-backed browser check that files pasted into the project chat box attach like picked
 * ones. No live API or account data. Start Vite, then run
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/project-chat-paste.mjs.
 * Screenshots are written only after all checks pass.
 */
/* global document, navigator, ClipboardItem, ClipboardEvent, DataTransfer, File */
import assert from 'node:assert/strict'
import { Buffer } from 'node:buffer'
import console from 'node:console'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(
    process.env.E2E_ARTIFACT_DIR ?? 'node_modules/.artifacts/AICTIQ-145',
)
const now = '2026-12-10T12:00:00Z'
/** A 1x1 blue PNG standing in for the pasted screenshot once it is sent. */
const bluePng = Buffer.from(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==',
    'base64',
)

test('pasted screenshots and files attach to a chat question', { timeout: 90000 }, async () => {
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
        headless: true,
        args: ['--no-sandbox'],
    })
    const context = await browser.newContext({ baseURL, viewport: { width: 1440, height: 1000 } })
    await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: baseURL })
    context.setDefaultTimeout(10000)
    const errors = []
    const unexpected = []
    const uploads = []
    const deletes = []
    let asked = null
    const screenshots = []
    const org = {
        id: 'org-fixture',
        slug: 'fixture',
        name: 'Fixture Studio',
        role: 'admin',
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
        role: 'admin',
        version: 1,
    }
    const wiki = {
        id: 'wiki-fixture',
        slug: 'release-checklist',
        title: 'Release checklist',
        parentId: null,
        position: 0,
        updatedAt: now,
        projectId: project.id,
        contentMarkdown: 'Check the dashboard before each release.',
        contentHtml: '',
        revisionNumber: 1,
        summary: null,
        version: 1,
    }
    const uploaded = new Map()
    await context.route('**/*', async (route) => {
        const request = route.request()
        const url = new URL(request.url())
        if (url.origin !== new URL(baseURL).origin) return route.abort()
        if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
        if (!url.pathname.startsWith('/api/')) return route.continue()
        const path = url.pathname.replace(/\/$/, '')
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
        if (path.endsWith('/projects/DEMO/attachments') && method === 'POST') {
            const body = request.postDataBuffer()?.toString('latin1') ?? ''
            const fileName = /filename="([^"]+)"/.exec(body)?.[1] ?? 'unknown'
            uploads.push(fileName)
            uploaded.set(`att-${uploads.length}`, fileName)
            if (fileName.endsWith('.exe'))
                return json(
                    {
                        title: 'One or more validation errors occurred.',
                        status: 400,
                        errors: { file: [`${fileName} is not a file the project chat can read.`] },
                    },
                    400,
                )
            return json({
                id: `att-${uploads.length}`,
                projectId: project.id,
                itemId: null,
                commentId: null,
                pageId: null,
                fileName,
                contentType: 'application/octet-stream',
                sizeBytes: 1,
                uploadedBy: 'user-fixture',
                createdAt: now,
            })
        }
        if (path === '/api/v1/orgs/fixture/attachments/att-1/download')
            return route.fulfill({ status: 200, contentType: 'image/png', body: bluePng })
        if (path.startsWith('/api/v1/orgs/fixture/attachments/') && method === 'DELETE') {
            deletes.push(path.split('/').pop())
            return route.fulfill({ status: 204 })
        }
        if (path.endsWith('/projects/DEMO/chat') && method === 'POST') {
            asked = request.postDataJSON()
            return json({
                messages: [
                    {
                        id: 'm1',
                        question: asked.question,
                        answer: null,
                        status: 'pending',
                        runStatus: 'queued',
                        error: null,
                        runId: 'r1',
                        askedAt: now,
                        answeredAt: null,
                        attachments: asked.attachmentIds.map((id) => ({
                            id,
                            fileName: uploaded.get(id),
                            contentType: uploaded.get(id).endsWith('.png')
                                ? 'image/png'
                                : 'text/plain',
                            sizeBytes: 1,
                        })),
                    },
                ],
                runnerOnline: true,
                runnerName: 'Fixture runner',
            })
        }
        if (path.endsWith('/projects/DEMO/chat'))
            return json({ messages: [], runnerOnline: true, runnerName: 'Fixture runner' })
        if (path.endsWith('/factory-settings'))
            return json({ multiRepoEnabled: false, multiRepoAvailability: 'hidden' })
        if (path.endsWith('/fleet/status'))
            return json({ availability: 'hidden', active: false, enabled: false, knownTags: [] })
        if (path.endsWith('/wiki/tree')) return json([wiki])
        if (path.endsWith('/wiki/pages/wiki-fixture/revisions')) return json([])
        if (path.endsWith('/wiki/pages/wiki-fixture')) return json(wiki)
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
        if (['/workflows', '/teams', '/labels', '/sprints'].some((suffix) => path.endsWith(suffix)))
            return json([])
        if (path.endsWith('/projects/DEMO/members')) return json([])
        if (path === '/api/v1/orgs/fixture/members')
            return json({ items: [], page: 1, pageSize: 50, totalCount: 0 })
        if (method === 'GET') {
            unexpected.push(`${method} ${path}`)
            return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' })
        }
        unexpected.push(`${method} ${path}`)
        return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' })
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => errors.push(error.message))
    const shot = async (name) =>
        screenshots.push([name, await page.screenshot({ fullPage: false, animations: 'disabled' })])
    try {
        await page.goto('/o/fixture/p/DEMO/wiki/wiki-fixture/release-checklist')
        await page.getByRole('heading', { name: 'Release checklist', exact: true }).waitFor()
        await page.getByTestId('project-chat-button').click()
        const panel = page.getByRole('dialog', { name: 'Project chat', exact: true })
        const input = panel.getByTestId('project-chat-input')
        const selected = panel.getByTestId('project-chat-selected-file')
        const names = () => selected.locator('.font-medium').allInnerTexts()
        await input.waitFor()

        // 1. A real screenshot on the OS clipboard, pasted with Ctrl+V.
        await page.evaluate(async () => {
            const canvas = document.createElement('canvas')
            canvas.width = 40
            canvas.height = 30
            const draw = canvas.getContext('2d')
            draw.fillStyle = '#3b82f6'
            draw.fillRect(0, 0, 40, 30)
            const png = await new Promise((done) => canvas.toBlob(done, 'image/png'))
            await navigator.clipboard.write([new ClipboardItem({ 'image/png': png })])
        })
        await input.click()
        await page.keyboard.press('Control+V')
        await panel
            .locator('[data-testid="project-chat-selected-file"][data-status="ready"]')
            .waitFor()
        assert.deepEqual(await names(), ['pasted-image-1.png'])
        assert.equal(await input.inputValue(), '', 'a pasted image inserts no text')
        console.log('PASS screenshot pasted with Ctrl+V attaches as pasted-image-1.png')

        // 2. Plain text still pastes as text and attaches nothing.
        await page.evaluate(() => navigator.clipboard.writeText('What does this screen show?'))
        await page.keyboard.press('Control+V')
        assert.equal(await input.inputValue(), 'What does this screen show?')
        assert.equal(await selected.count(), 1)
        console.log('PASS plain text pastes as text')

        // 3. Several files copied from a file manager arrive in one paste.
        const pasteFiles = (files) =>
            input.evaluate((element, list) => {
                const data = new DataTransfer()
                for (const [name, type, text] of list)
                    data.items.add(new File([text], name, { type }))
                element.dispatchEvent(
                    new ClipboardEvent('paste', {
                        clipboardData: data,
                        bubbles: true,
                        cancelable: true,
                    }),
                )
            }, files)
        await pasteFiles([
            ['notes.md', 'text/markdown', '# Notes'],
            ['metrics.csv', 'text/csv', 'a,b\n1,2'],
        ])
        await panel
            .locator('[data-testid="project-chat-selected-file"][data-status="uploading"]')
            .first()
            .waitFor({ state: 'detached' })
        assert.deepEqual(await names(), ['pasted-image-1.png', 'notes.md', 'metrics.csv'])
        assert.equal(await input.inputValue(), 'What does this screen show?')
        await shot('project-chat-paste-attached.png')
        console.log('PASS several files pasted at once all attach')

        // 4. A file the chat cannot read is refused with the server's reason; the limit holds at 5.
        await pasteFiles([
            ['setup.exe', 'application/octet-stream', 'MZ'],
            ['extra-1.txt', 'text/plain', 'one'],
            ['extra-2.txt', 'text/plain', 'two'],
        ])
        await panel.getByTestId('project-chat-file-error').waitFor()
        assert.deepEqual(await names(), [
            'pasted-image-1.png',
            'notes.md',
            'metrics.csv',
            'setup.exe',
            'extra-1.txt',
        ])
        assert.equal(
            await panel.getByTestId('project-chat-error').innerText(),
            'Attach at most 5 files to one question.',
        )
        assert.equal(
            await panel.getByTestId('project-chat-file-error').innerText(),
            'setup.exe: setup.exe is not a file the project chat can read.',
        )
        assert.equal(await panel.getByTestId('project-chat-send').isDisabled(), true)
        assert.equal(await panel.getByTestId('project-chat-attach').isDisabled(), true)
        await shot('project-chat-paste-limits.png')
        console.log('PASS refused type and 6th file show the attach-button errors')

        // 5. Remove the refused and the extra file, then send: pasted files go with the question.
        await selected.nth(4).getByTestId('project-chat-remove-file').click()
        await selected.nth(3).getByTestId('project-chat-remove-file').click()
        assert.deepEqual(await names(), ['pasted-image-1.png', 'notes.md', 'metrics.csv'])
        await panel.getByTestId('project-chat-send').click()
        await panel.getByTestId('project-chat-message').waitFor()
        assert.deepEqual(asked, {
            question: 'What does this screen show?',
            attachmentIds: ['att-1', 'att-2', 'att-3'],
        })
        assert.equal(await selected.count(), 0)
        await shot('project-chat-paste-sent.png')
        console.log('PASS pasted files send with the question')

        assert.deepEqual(uploads, [
            'pasted-image-1.png',
            'notes.md',
            'metrics.csv',
            'setup.exe',
            'extra-1.txt',
        ])
        assert.deepEqual(deletes, ['att-5'], 'removing an uploaded file deletes it')
        assert.deepEqual(unexpected, [], 'all backend responses use known fixtures')
        assert.deepEqual(errors, [], 'no browser errors')
        await mkdir(artifactDirectory, { recursive: true })
        for (const [name, image] of screenshots)
            await writeFile(resolve(artifactDirectory, name), image)
        console.log(`Screenshots written to ${artifactDirectory}`)
    } finally {
        await browser.close()
    }
})
