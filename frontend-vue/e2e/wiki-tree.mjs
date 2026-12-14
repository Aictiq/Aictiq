/**
 * Fixture-backed browser check of the wiki page tree: branches collapse and expand, the choice
 * survives a reload, opening a page inside a collapsed branch expands it, and on desktop the
 * tree and the page scroll independently with "Wiki" and "New" staying put. Start Vite, then run
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/wiki-tree.mjs.
 * Screenshots are written only after all assertions pass.
 */
/* global getComputedStyle, localStorage */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:5173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '.artifacts/AICTIQ-148')
const now = '2026-12-14T12:00:00Z'

// Home / Product documentation > (System documentation > 30 practices, User documentation >
// End user documentation) / Process documentation > 30 meetings: far taller than the window.
const treePages = []
const add = (id, title, parentId) => {
  const position = treePages.filter((entry) => entry.parentId === parentId).length
  treePages.push({ id, slug: id, title, parentId, position, updatedAt: now })
}
add('home', 'Home', null)
add('product', 'Product documentation', null)
add('system', 'System documentation', 'product')
for (let index = 1; index <= 30; index++) add(`practice-${index}`, `Development practice ${index}`, 'system')
add('user-docs', 'User documentation', 'product')
add('end-user', 'End user documentation', 'user-docs')
add('process', 'Process documentation', null)
for (let index = 1; index <= 30; index++) add(`meeting-${index}`, `Sprint meeting ${index}`, 'process')

const fullPage = (entry) => ({
  ...entry,
  projectId: 'project-fixture',
  contentMarkdown: Array.from({ length: 80 }, (_, index) => `Paragraph ${index + 1} of ${entry.title}.`).join('\n\n'),
  contentHtml: '',
  revisionNumber: 1,
  summary: null,
  version: 1,
})

const near = (actual, expected, message) =>
  assert.ok(Math.abs(actual - expected) <= 1.5, `${message}: ${actual} vs ${expected}`)

test('Wiki tree collapses, remembers it, and scrolls apart from the page', { timeout: 120000 }, async () => {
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
    const writes = []
    const org = { id: 'org-fixture', slug: 'fixture', name: 'Fixture Studio', role: 'admin', canOperateFactory: false }
    const project = {
      id: 'project-fixture', key: 'DEMO', name: 'Demo product', description: null,
      visibility: 'private', icon: null, color: null, isArchived: false, createdAt: now,
      role: 'admin', version: 1,
    }
    await context.route('**/*', async (route) => {
      const url = new URL(route.request().url())
      if (url.origin !== new URL(baseURL).origin) return route.abort()
      if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
      if (!url.pathname.startsWith('/api/')) return route.continue()
      const path = url.pathname.replace(/\/$/, '')
      const method = route.request().method()
      if (method !== 'GET') writes.push(`${method} ${path}`)
      const json = (body) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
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
      if (path.endsWith('/projects')) return json([project])
      if (path.endsWith('/projects/DEMO')) return json(project)
      if (path.endsWith('/wiki/tree')) return json(treePages)
      const wikiPage = path.match(/\/wiki\/pages\/([^/]+)(\/revisions)?$/)
      if (wikiPage) {
        const entry = treePages.find((candidate) => candidate.id === wikiPage[1])
        if (entry) return json(wikiPage[2] ? [] : fullPage(entry))
      }
      if (path.endsWith('/projects/DEMO/chat')) return json({ messages: [], runnerOnline: false, runnerName: null })
      if (path.endsWith('/factory-settings')) return json({ multiRepoEnabled: false, multiRepoAvailability: 'hidden' })
      if (path.endsWith('/fleet/status')) return json({ availability: 'hidden', active: false, enabled: false, knownTags: [] })
      if (path.endsWith('/billing/subscription')) return json({
        mode: 'self_hosted', enabled: false, plan: 'selfHosted', status: 'none', readOnly: false,
        seats: { human: 1, agent: 1 }, plans: [], evaluation: null,
      })
      if (['/workflows', '/teams', '/labels', '/members'].some((suffix) => path.endsWith(suffix))) return json([])
      unexpected.push(`${method} ${path}`)
      return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' })
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => errors.push(error.message))

    const tree = page.getByTestId('wiki-tree')
    const content = page.getByTestId('wiki-content')
    const row = (title) => tree.getByRole('button', { name: title, exact: true })
    const toggle = (title) => tree.getByRole('button', { name: new RegExp(`^(Expand|Collapse) ${title}$`) })
    const heading = page.getByRole('heading', { name: 'Wiki', exact: true })
    const newButton = page.getByRole('button', { name: 'New', exact: true })
    const top = async (locator) => (await locator.boundingBox()).y
    const scrollTop = (locator) => locator.evaluate((element) => element.scrollTop)
    const pageTitle = (title) => content.getByRole('heading', { name: title, exact: true })

    // ── Desktop: everything is expanded by default ──────────────────────────────────────
    await page.goto('/o/fixture/p/DEMO/wiki/home/home')
    await pageTitle('Home').waitFor()
    assert.equal(await tree.locator('[data-wiki-page]').count(), treePages.length, 'every page is listed')
    assert.equal(await toggle('Product documentation').getAttribute('aria-expanded'), 'true')
    assert.equal(await toggle('Home').count(), 0, 'a page without subpages has no toggle')
    assert.equal(await toggle('End user documentation').count(), 0)
    // A leaf's title lines up with a sibling that has a toggle.
    near((await row('Home').boundingBox()).x, (await row('Product documentation').boundingBox()).x, 'leaf aligned with sibling')

    // ── Scrolling the tree leaves the page, the heading and "New" where they were ──────
    const before = { heading: await top(heading), button: await top(newButton), title: await top(pageTitle('Home')) }
    await tree.hover()
    await page.mouse.wheel(0, 100000)
    await page.waitForTimeout(200)
    assert.ok(await scrollTop(tree) > 200, 'the tree scrolled on its own')
    assert.ok(await row('Sprint meeting 30').isVisible(), 'the last page is reachable')
    await page.mouse.wheel(0, 100000) // already at the end: must not chain to the page
    await page.waitForTimeout(200)
    assert.equal(await scrollTop(content), 0, 'page content did not move')
    assert.equal(await page.locator('#main-content').evaluate((element) => element.scrollTop), 0)
    near(await top(heading), before.heading, '"Wiki" stayed put')
    near(await top(newButton), before.button, '"New" stayed put')
    near(await top(pageTitle('Home')), before.title, 'page title stayed put')
    assert.ok(await heading.isVisible() && await newButton.isVisible())
    screenshots.push(['desktop-tree-scrolled-page-in-place.png', await page.screenshot({ animations: 'disabled' })])

    // ── Scrolling the page leaves the tree in place and usable ─────────────────────────
    const treeAt = await scrollTop(tree)
    await content.hover()
    await page.mouse.wheel(0, 3000)
    await page.waitForTimeout(200)
    assert.ok(await scrollTop(content) > 1000, 'the page scrolled')
    assert.equal(await scrollTop(tree), treeAt, 'the tree did not move')
    near(await top(heading), before.heading, '"Wiki" stayed put while the page scrolled')
    screenshots.push(['desktop-page-scrolled-tree-in-place.png', await page.screenshot({ animations: 'disabled' })])

    // ── Collapse: the toggle hides descendants and does not open the page ──────────────
    await tree.evaluate((element) => (element.scrollTop = 0))
    await toggle('Product documentation').click()
    assert.equal(await toggle('Product documentation').getAttribute('aria-expanded'), 'false')
    assert.equal(await toggle('Product documentation').getAttribute('aria-label'), 'Expand Product documentation')
    for (const hidden of ['System documentation', 'Development practice 1', 'User documentation', 'End user documentation'])
      assert.equal(await row(hidden).count(), 0, `${hidden} is hidden`)
    assert.ok(await row('Process documentation').isVisible())
    assert.ok(await pageTitle('Home').isVisible(), 'toggling did not open the page')
    assert.match(page.url(), /\/wiki\/home/)
    await toggle('Process documentation').click()
    assert.equal(await tree.locator('[data-wiki-page]').count(), 3)
    screenshots.push(['desktop-branches-collapsed.png', await page.screenshot({ animations: 'disabled' })])

    // Clicking a title opens the page and leaves the collapse state alone.
    await row('Product documentation').click()
    await pageTitle('Product documentation').waitFor()
    assert.equal(await toggle('Product documentation').getAttribute('aria-expanded'), 'false')
    assert.equal(await tree.locator('[data-wiki-page]').count(), 3)

    // Keyboard: the toggle is a focusable button that Enter operates.
    await toggle('Process documentation').focus()
    await page.keyboard.press('Enter')
    assert.equal(await toggle('Process documentation').getAttribute('aria-expanded'), 'true')
    assert.ok(await row('Sprint meeting 1').isVisible())
    await page.keyboard.press('Enter')
    assert.equal(await toggle('Process documentation').getAttribute('aria-expanded'), 'false')

    // The per-page action still works from the tree.
    await row('Home').hover()
    assert.ok(await tree.getByRole('button', { name: 'Add subpage to Home' }).isVisible())

    // ── Collapse state survives a reload, and leaving and coming back ──────────────────
    await page.reload()
    await pageTitle('Home').waitFor()
    assert.equal(await toggle('Product documentation').getAttribute('aria-expanded'), 'false')
    assert.equal(await tree.locator('[data-wiki-page]').count(), 3)
    assert.deepEqual(
      (await page.evaluate(() => JSON.parse(localStorage.getItem('aictiq:wiki-collapsed:fixture:DEMO')))).sort(),
      ['process', 'product'],
    )
    await page.goto('/about')
    await page.goto('/o/fixture/p/DEMO/wiki/home/home')
    await pageTitle('Home').waitFor()
    assert.equal(await tree.locator('[data-wiki-page]').count(), 3)

    // ── A direct URL into a collapsed branch expands just that branch ──────────────────
    await page.goto('/o/fixture/p/DEMO/wiki/practice-30/practice-30')
    await pageTitle('Development practice 30').waitFor()
    assert.equal(await toggle('Product documentation').getAttribute('aria-expanded'), 'true')
    assert.equal(await toggle('System documentation').getAttribute('aria-expanded'), 'true')
    assert.equal(await toggle('Process documentation').getAttribute('aria-expanded'), 'false', 'other branches stay collapsed')
    const selected = tree.locator('[data-wiki-page="practice-30"]')
    assert.match(await selected.getAttribute('class'), /(^| )bg-muted( |$)/, 'the open page is highlighted')
    const treeBox = await tree.boundingBox()
    const selectedBox = await selected.boundingBox()
    assert.ok(
      selectedBox.y >= treeBox.y - 1 && selectedBox.y + selectedBox.height <= treeBox.y + treeBox.height + 1,
      'the open page is scrolled into the tree view',
    )
    screenshots.push(['desktop-direct-link-expands-branch.png', await page.screenshot({ animations: 'disabled' })])

    // ── Phone: the tree keeps its capped height and own scroll, now with toggles ───────
    await page.evaluate(() => localStorage.clear())
    await page.setViewportSize({ width: 390, height: 844 })
    await page.goto('/o/fixture/p/DEMO/wiki/home/home')
    await pageTitle('Home').waitFor()
    const aside = page.getByRole('complementary', { name: 'Wiki pages' })
    near((await aside.boundingBox()).height, 844 * 0.4, 'tree column capped at 40vh')
    assert.ok(await tree.evaluate((element) => element.scrollHeight > element.clientHeight), 'tree scrolls inside the cap')
    assert.ok((await pageTitle('Home').boundingBox()).y > (await aside.boundingBox()).y, 'page sits below the tree')
    assert.equal(await content.evaluate((element) => getComputedStyle(element).overflowY), 'visible', 'the page scrolls with the screen')
    await toggle('Product documentation').click()
    assert.equal(await row('System documentation').count(), 0)
    screenshots.push(['phone-tree-with-toggles.png', await page.screenshot({ animations: 'disabled' })])

    assert.deepEqual(errors, [])
    assert.deepEqual(unexpected, [])
    assert.deepEqual(writes, [])
    await context.close()
    await mkdir(artifactDirectory, { recursive: true })
    for (const [name, bytes] of screenshots) await writeFile(resolve(artifactDirectory, name), bytes)
  } finally {
    await browser.close()
  }
})
