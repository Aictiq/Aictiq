/**
 * Fixture-backed browser check that every search result opens what it found: items and comments
 * in the item dialog (scrolled to the comment), pages in the wiki of their own project, from the
 * search page and from quick search, by mouse and keyboard. Start Vite, then run
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/search-results.mjs.
 * Screenshots are written only after all assertions pass.
 */
/* global document, getComputedStyle */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { setTimeout as delay } from 'node:timers/promises'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '.artifacts/AICTIQ-164')
const now = '2026-12-17T12:00:00Z'

const author = { id: 'user-fixture', displayName: 'Fixture Reviewer', avatarKey: null, isAgent: false }
const item = (key, title) => ({
  id: key, key, type: 'story', title, stateId: 'state-fixture', stateCategory: 'proposed', priority: 'medium',
  descriptionMarkdown: Array.from({ length: 12 }, (_, index) => `Step ${index + 1} of the plan.`).join('\n\n'),
  descriptionHtml: '', assigneeId: null, teamId: 'team-1', sprintId: null, parentId: null, points: null,
  estimateHours: null, remainingHours: null, completedHours: null, dueDate: null, version: 1, labels: [],
  updatedAt: now, isWatching: false, watcherCount: 0, claimedBy: null, claimedAt: null, claimHeartbeatAt: null,
  rollup: { totalCount: 0, completedCount: 0, pointsTotal: 0, pointsCompleted: 0, remainingHours: 0 },
})
const items = { 'DEMO-1': item('DEMO-1', 'Move the staging server'), 'DEMO-2': item('DEMO-2', 'Patch day') }
// Newest first, 50 to a page: note 8 is on the second page, note 40 on the first.
const comments = Array.from({ length: 60 }, (_, index) => 60 - index).map((number) => ({
  id: `note-${number}`, author, bodyMarkdown: `Note ${number}: rebooted the staging server.`,
  bodyHtml: `<p>Note ${number}: rebooted the staging server.</p>`, createdAt: now, editedAt: null, deletedAt: null,
  mentions: [], canReact: false, reactions: [], revisions: [], parentCommentId: null,
}))
const children = Array.from({ length: 15 }, (_, index) => item(`DEMO-${index + 10}`, `Subtask ${index + 1}`))
const projects = ['DEMO', 'OPS', 'OLD'].map((key) => ({
  id: `project-${key}`, key, name: { DEMO: 'Demo product', OPS: 'Operations', OLD: 'Old product' }[key],
  description: null, visibility: 'organization', icon: null, color: null, isArchived: key === 'OLD', createdAt: now,
  role: 'admin', version: 1,
}))
const pages = [
  { id: 'page-ops', projectKey: 'OPS', slug: 'servers-and-network', title: 'Servers and network' },
  { id: 'page-old', projectKey: 'OLD', slug: 'retired-hosts', title: 'Retired hosts' },
]
const search = {
  items: [{ id: 'i1', key: 'DEMO-1', title: 'Move the staging server', snippet: 'New rack for the staging <mark>server</mark>', rank: 1 }],
  comments: [8, 40].map((number) => ({
    id: `note-${number}`, itemKey: 'DEMO-2', itemTitle: 'Patch day',
    snippet: `Note ${number}: rebooted the staging <mark>server</mark>`, rank: 1,
  })),
  pages: pages.map((page) => ({
    ...page, projectId: `project-${page.projectKey}`, snippet: `${page.title}: address of every <mark>server</mark>`, rank: 1,
  })),
}

test('Every search result opens its page, item or comment', { timeout: 120000 }, async () => {
  const browser = await chromium.launch({
    executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
    headless: true,
    args: ['--no-sandbox'],
  })
  const screenshots = []
  try {
    const context = await browser.newContext({ baseURL, viewport: { width: 1440, height: 900 } })
    context.setDefaultTimeout(10000)
    const errors = []
    const unexpected = []
    const org = { id: 'org-fixture', slug: 'fixture', name: 'Fixture Studio', role: 'admin', canOperateFactory: false }
    await context.route('**/*', async (route) => {
      const url = new URL(route.request().url())
      if (url.origin !== new URL(baseURL).origin) return route.abort()
      if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
      if (!url.pathname.startsWith('/api/')) return route.continue()
      const path = url.pathname.replace(/\/$/, '')
      const json = (body) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
      const paged = (entries, page = 1) => json({
        items: entries.slice((page - 1) * 50, page * 50), page, pageSize: 50, totalCount: entries.length,
      })
      if (path === '/api/v1/auth/session') return json({
        id: 'user-fixture', email: 'reviewer@example.invalid', firstName: 'Fixture', lastName: 'Reviewer',
        fullName: 'Fixture Reviewer', roles: [], isAgent: false, avatarKey: null, timeZone: 'UTC', unreadCount: 0,
      })
      if (path === '/api/v1/meta') return json({ version: 'fixture', updateCheck: { enabled: false, repository: null } })
      if (path === '/api/v1/me/notifications') return json([])
      if (path === '/api/v1/me/onboarding') return json({
        tourVersion: 1, status: 'completed', lastStepId: null, completedAt: now, updatedAt: now, version: 1,
      })
      if (path === '/api/v1/orgs') return json([org])
      if (path === '/api/v1/orgs/fixture') return json(org)
      if (path === '/api/v1/orgs/fixture/search') return json(search)
      // The list leaves archived projects out, as the API does.
      if (path.endsWith('/projects')) return json(projects.filter((entry) => !entry.isArchived))
      const project = projects.find((entry) => path.endsWith(`/projects/${entry.key}`))
      if (project) return json(project)
      const tree = path.match(/\/projects\/([^/]+)\/wiki\/tree$/)
      if (tree) return json(pages.filter((page) => page.projectKey === tree[1])
        .map((page) => ({ ...page, parentId: null, position: 0, updatedAt: now })))
      const wiki = path.match(/\/wiki\/pages\/([^/]+)(\/revisions)?$/)
      if (wiki?.[2]) return json([])
      if (wiki) {
        const page = pages.find((entry) => entry.id === wiki[1])
        return json({
          ...page, projectId: `project-${page.projectKey}`, parentId: null, position: 0, updatedAt: now,
          contentMarkdown: 'The address of every server.', contentHtml: '', revisionNumber: 1, summary: null, version: 1,
        })
      }
      const single = path.match(/\/items\/(DEMO-\d+)$/)
      if (single) {
        // Slower than its comments, which is the order that once lost the scroll.
        await delay(150)
        return json(items[single[1]])
      }
      if (path.endsWith('/items/DEMO-2/comments')) return paged(comments, Number(url.searchParams.get('page') ?? 1))
      if (path.endsWith('/comments') || path.endsWith('/history')) return paged([])
      if (path.endsWith('/children')) {
        // Rows that push the comments down after they were shown.
        await delay(300)
        return json(children)
      }
      if (path.endsWith('/projects/DEMO/chat') || path.endsWith('/chat')) return json({ messages: [], runnerOnline: false, runnerName: null })
      if (path.endsWith('/factory-settings')) return json({ multiRepoEnabled: false, multiRepoAvailability: 'hidden' })
      if (path.endsWith('/fleet/status')) return json({ availability: 'hidden', active: false, enabled: false, knownTags: [] })
      if (path.endsWith('/billing/subscription')) return json({
        mode: 'self_hosted', enabled: false, plan: 'selfHosted', status: 'none', readOnly: false,
        seats: { human: 1, agent: 1 }, plans: [], evaluation: null,
      })
      if (path.endsWith('/workflows')) return json([
        { id: 'workflow-fixture', states: [{ id: 'state-fixture', name: 'Proposed', category: 'proposed' }] },
      ])
      if (path.endsWith('/teams')) return json([{
        id: 'team-1', name: 'Product', key: 'PRODUCT', isDefault: true, sprintLengthDays: 14, workingDays: [1, 2, 3, 4, 5],
        estimationUnit: 'points', timeZone: null, memberCount: 0, isLead: false, version: 1,
      }])
      if (path.endsWith('/board')) return json({ columns: [], items: [], totalCount: 0 })
      if (path.endsWith('/members')) return json(url.pathname.includes('/projects/') ? [] : { items: [], totalCount: 0 })
      if (['/watch', '/relations', '/links', '/watchers', '/labels', '/sprints', '/attachments', '/wiki-backlinks', '/item-templates', '/agents', '/playbooks', '/repositories', '/github/bindings']
        .some((suffix) => path.endsWith(suffix))) return json([])
      if (path.endsWith('/runs')) return json({ items: [], totalCount: 0 })
      unexpected.push(`${route.request().method()} ${path}`)
      return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' })
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => errors.push(error.message))

    const main = page.locator('#main-content')
    const dialog = page.getByRole('dialog')
    const result = (text) => main.locator('article').filter({ hasText: text })
    const shot = async (name) => screenshots.push([name, await page.screenshot({ animations: 'disabled' })])
    const at = (path) => page.waitForURL((url) => url.pathname + url.search + url.hash === path)
    const closed = () => dialog.waitFor({ state: 'detached' })
    const wikiTitle = (title) => page.getByTestId('wiki-content').getByRole('heading', { name: title, exact: true })
    const assertResults = async () => {
      await at('/search?q=server')
      await result('Servers and network').waitFor()
      assert.equal(await main.locator('article').count(), 5, 'the same results are listed')
      assert.equal(await page.locator('#search-query').inputValue(), 'server')
    }
    /** The comment settles inside the dialog's visible area, whatever loads above it. */
    const assertScrolledTo = async (id) => {
      await dialog.locator(`#comment-${id}`).waitFor()
      await page.waitForTimeout(1500)
      const box = await dialog.locator(`#comment-${id}`).boundingBox()
      const frame = await dialog.boundingBox()
      assert.ok(
        box.y >= frame.y && box.y + box.height <= frame.y + frame.height,
        `comment ${id} is in view: ${JSON.stringify({ box, frame })}`,
      )
      assert.equal(await dialog.getByText('Subtask 15', { exact: true }).count(), 1, 'the late rows are in')
    }

    // ── Search page: items, by title and by snippet ────────────────────────────────────
    await page.goto('/search?q=server')
    await assertResults()
    for (const text of ['Move the staging server', 'New rack for the staging']) {
      await result('DEMO-1').getByText(text).click()
      await at('/search?q=server&item=DEMO-1')
      await dialog.getByText('DEMO-1').first().waitFor()
      await page.goBack()
      await closed()
      await assertResults()
    }

    // The whole row is the target: its empty right end too, with a pointer and a hover state.
    const row = result('DEMO-1').getByRole('button')
    const background = () => row.evaluate((element) => getComputedStyle(element).backgroundColor)
    await page.mouse.move(0, 0)
    const idle = await background()
    const box = await row.boundingBox()
    assert.ok(box.width > (await main.boundingBox()).width * 0.9, 'the target spans the page')
    await page.mouse.move(box.x + box.width - 10, box.y + box.height - 5)
    assert.notEqual(await background(), idle, 'hovering is visible')
    assert.equal(await row.evaluate((element) => getComputedStyle(element).cursor), 'pointer')
    await shot('search-result-hover.png')

    // ── Comments: scrolled to, on the first page of comments and beyond it ─────────────
    for (const number of [40, 8]) {
      await result(`Note ${number}:`).getByText('rebooted the staging').click()
      await at(`/search?q=server&item=DEMO-2#comment-note-${number}`)
      await assertScrolledTo(`note-${number}`)
      await shot(`comment-result-${number === 8 ? 'older' : 'recent'}.png`)
      await page.goBack()
      await closed()
      await assertResults()
    }

    // ── Pages: their own project, archived ones included ───────────────────────────────
    for (const [title, path] of [
      ['Servers and network', '/o/fixture/p/OPS/wiki/page-ops/servers-and-network'],
      ['Retired hosts', '/o/fixture/p/OLD/wiki/page-old/retired-hosts'],
    ]) {
      await result(title).getByText('address of every').click()
      await at(path)
      await wikiTitle(title).waitFor()
      if (title === 'Servers and network') await shot('page-result-opened.png')
      await page.goBack()
      await assertResults()
    }
    for (const options of [{ modifiers: ['ControlOrMeta'] }, { button: 'middle' }]) {
      const [tab] = await Promise.all([context.waitForEvent('page'), result('Servers and network').getByRole('link').click(options)])
      await tab.waitForURL('**/o/fixture/p/OPS/wiki/page-ops/servers-and-network')
      await tab.close()
      await assertResults()
    }

    // ── Keyboard: Tab reaches each result in turn, visibly, and Enter opens it ─────────
    await page.locator('#search-query').focus()
    for (const text of ['Move the staging server', 'Note 8:', 'Note 40:', 'Servers and network']) {
      await page.keyboard.press('Tab')
      const focused = await page.evaluate(() => {
        const element = document.activeElement
        const style = getComputedStyle(element)
        return { text: element.textContent, outline: `${style.outlineStyle} ${style.outlineWidth}` }
      })
      assert.ok(focused.text.includes(text), `Tab reached ${text}, got ${focused.text}`)
      assert.equal(focused.outline, 'solid 2px')
    }
    await shot('search-result-focus.png')
    await page.keyboard.press('Enter')
    await at('/o/fixture/p/OPS/wiki/page-ops/servers-and-network')
    await page.goBack()
    await assertResults()
    await result('DEMO-1').getByRole('button').focus()
    await page.keyboard.press('Enter')
    await at('/search?q=server&item=DEMO-1')
    await dialog.getByText('DEMO-1').first().waitFor()

    // ── Quick search: over the screen one is on ────────────────────────────────────────
    const palette = page.getByRole('dialog', { name: 'Command palette' })
    const quickSearch = async () => {
      await page.goto('/about')
      await page.getByRole('heading', { name: 'About Aictiq' }).waitFor()
      await page.keyboard.press('ControlOrMeta+k')
      await palette.getByRole('combobox').fill('server')
      await palette.getByText('View all results').waitFor()
    }
    await quickSearch()
    await shot('quick-search.png')
    await palette.getByText('Move the staging server').click()
    await at('/about?item=DEMO-1')
    await palette.waitFor({ state: 'detached' })
    await dialog.getByText('DEMO-1').first().waitFor()
    await page.goBack()
    await closed()

    await quickSearch()
    await palette.getByText('Note 8:').click()
    await at('/about?item=DEMO-2#comment-note-8')
    await palette.waitFor({ state: 'detached' })
    await assertScrolledTo('note-8')

    await quickSearch()
    await palette.getByText('Retired hosts', { exact: true }).click()
    await at('/o/fixture/p/OLD/wiki/page-old/retired-hosts')
    await palette.waitFor({ state: 'detached' })
    await wikiTitle('Retired hosts').waitFor()

    await quickSearch()
    await page.keyboard.press('Enter')
    await assertResults()
    await quickSearch()
    await palette.getByText('View all results').click()
    await assertResults()

    // On the item's own page the dialog scrolls, not the same comment on the page behind it.
    await page.goto('/o/fixture/p/DEMO/items/DEMO-2')
    await main.locator('#comment-note-40').waitFor()
    await page.keyboard.press('ControlOrMeta+k')
    await palette.getByRole('combobox').fill('server')
    await palette.getByText('Note 40:').click()
    await assertScrolledTo('note-40')

    assert.deepEqual(errors, [])
    assert.deepEqual(unexpected, [])
    await context.close()
    await mkdir(artifactDirectory, { recursive: true })
    for (const [name, bytes] of screenshots) await writeFile(resolve(artifactDirectory, name), bytes)
  } finally {
    await browser.close()
  }
})
