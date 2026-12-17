/**
 * Fixture-backed browser check of Mermaid diagrams in the wiki, run against the production
 * build under the production Content-Security-Policy: valid diagrams are drawn, an invalid one
 * keeps its source with a short error, other code blocks are untouched, a wide diagram scrolls
 * in its own box, the library is fetched only for a page with a diagram, a hostile diagram
 * runs nothing, diagrams follow the theme, and the editor's preview draws them and saves the
 * block unchanged. Run `pnpm build` and `pnpm preview --port 4173`, then
 * PLAYWRIGHT_MODULE=/path/to/playwright/index.mjs node --test e2e/wiki-diagrams.mjs.
 * Screenshots are written only after all assertions pass.
 */
/* global document, window */
import assert from 'node:assert/strict'
import { mkdir, writeFile } from 'node:fs/promises'
import { resolve } from 'node:path'
import process from 'node:process'
import test from 'node:test'
import { URL } from 'node:url'

const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright')
const baseURL = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:4173'
const artifactDirectory = resolve(process.env.E2E_ARTIFACT_DIR ?? '.artifacts/AICTIQ-150')
const now = '2026-12-17T12:00:00Z'

// ProductionDirectives in backend/src/Api/Infrastructure/SecurityHeadersMiddleware.cs.
const productionPolicy = [
  "default-src 'self'", "base-uri 'self'", "object-src 'none'", "frame-ancestors 'none'", "form-action 'self'",
  "style-src 'self' 'unsafe-inline'", "img-src 'self' data: blob:", "font-src 'self' data:",
  "script-src 'self'", "connect-src 'self'",
].join('; ')

const fence = (language, body) => `\`\`\`${language}\n${body}\n\`\`\``
const flowchart = 'flowchart TD\n  Idea[New idea] --> Refine{Refined?}\n  Refine -- yes --> Build[Agent builds it]\n  Refine -- no --> Idea\n  Build --> Review[Human review] --> Done([Merged])'
const sequence = 'sequenceDiagram\n  participant Board\n  participant Runner\n  Board->>Runner: start run\n  Runner-->>Board: pull request'
const wide = `flowchart LR\n  ${Array.from({ length: 24 }, (_, index) => `S${index}[Pipeline stage ${index + 1}]`).join(' --> ')}`
const hostile = [
  '%%{init: {"securityLevel": "loose", "htmlLabels": true}}%%',
  'flowchart TD',
  `  A["<img src=x onerror='window.__diagramRan=1'><script>window.__diagramRan=1</script>"] --> B`,
  '  click A href "javascript:window.__diagramRan=1"',
].join('\n')

const pages = [
  { id: 'home', title: 'Home', contentMarkdown: 'No diagrams here.\n\n' + fence('ts', 'const answer = 42') },
  {
    id: 'flow', title: 'How work flows',
    contentMarkdown: [
      'Every item takes this path.', fence('mermaid', flowchart), 'And a run looks like this:', fence('mermaid', sequence),
      'Plain code stays code:', fence('ts', 'const answer = 42'), 'Text after the diagrams.',
    ].join('\n\n'),
  },
  {
    id: 'edge', title: 'Edge cases',
    contentMarkdown: [
      'A broken diagram:', fence('mermaid', 'flowchart TD\n  A -->'), 'A wide diagram:', fence('mermaid', wide),
      'A hostile diagram:', fence('mermaid', hostile), 'The page continues.',
    ].join('\n\n'),
  },
].map((entry, position) => ({
  ...entry, slug: entry.id, parentId: null, position, updatedAt: now, projectId: 'project-fixture',
  contentHtml: '', revisionNumber: 1, summary: null, version: 1,
}))

test('Wiki pages draw Mermaid diagrams under the production policy', { timeout: 180000 }, async () => {
  const browser = await chromium.launch({
    executablePath: process.env.CHROMIUM_PATH ?? '/usr/bin/chromium',
    headless: true,
    args: ['--no-sandbox'],
  })
  const screenshots = []
  try {
    const context = await browser.newContext({ baseURL, viewport: { width: 1440, height: 900 }, colorScheme: 'light' })
    context.setDefaultTimeout(15000)
    const errors = []
    const unexpected = []
    const writes = []
    const libraryRequests = []
    const org = { id: 'org-fixture', slug: 'fixture', name: 'Fixture Studio', role: 'admin', canOperateFactory: false }
    const project = {
      id: 'project-fixture', key: 'DEMO', name: 'Demo product', description: null,
      visibility: 'private', icon: null, color: null, isArchived: false, createdAt: now,
      role: 'admin', version: 1,
    }
    await context.route('**/*', async (route) => {
      const request = route.request()
      const url = new URL(request.url())
      if (url.protocol === 'data:' || url.protocol === 'blob:') return route.continue()
      if (url.origin !== new URL(baseURL).origin) return route.abort()
      if (url.pathname.startsWith('/hubs/')) return route.fulfill({ status: 404 })
      if (!url.pathname.startsWith('/api/')) {
        if (/mermaid/i.test(url.pathname)) libraryRequests.push(url.pathname)
        const response = await route.fetch()
        return route.fulfill({ response, headers: { ...response.headers(), 'content-security-policy': productionPolicy } })
      }
      const path = url.pathname.replace(/\/$/, '')
      const method = request.method()
      const json = (body) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
      const wikiPage = path.match(/\/wiki\/pages\/([^/]+)(\/revisions)?$/)
      if (method === 'PATCH' && wikiPage && !wikiPage[2]) {
        const body = request.postDataJSON()
        writes.push(body)
        const entry = pages.find((candidate) => candidate.id === wikiPage[1])
        Object.assign(entry, { title: body.title, contentMarkdown: body.contentMd, version: entry.version + 1 })
        return json(entry)
      }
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
      if (path.endsWith('/wiki/tree'))
        return json(pages.map(({ id, slug, title, parentId, position, updatedAt }) => ({ id, slug, title, parentId, position, updatedAt })))
      if (wikiPage) {
        const entry = pages.find((candidate) => candidate.id === wikiPage[1])
        if (entry) return json(wikiPage[2] ? [] : entry)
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
    await context.addInitScript(() => {
      window.__violations = []
      document.addEventListener('securitypolicyviolation', (event) =>
        window.__violations.push(`${event.violatedDirective} ${event.blockedURI}`))
    })
    const page = await context.newPage()
    page.on('pageerror', (error) => errors.push(error.message))

    const content = page.getByTestId('wiki-content')
    const pageTitle = (title) => content.getByRole('heading', { name: title, exact: true })
    const drawn = content.locator('[data-diagram="drawn"] img')
    const failed = content.locator('[data-diagram="failed"]')
    const sources = content.locator('pre:has(> code.language-mermaid)')
    /** Every drawn image decoded to a real picture, not a broken-image box. */
    const painted = (locator = drawn) =>
      locator.evaluateAll((images) => images.every((image) => image.complete && image.naturalWidth > 0))
    const settled = async (count) => {
      await assert.doesNotReject(page.waitForFunction(
        (expected) => {
          const images = [...document.querySelectorAll('[data-diagram="drawn"] img')]
          return images.length === expected && images.every((image) => image.complete && image.naturalWidth > 0)
        },
        count,
      ), `${count} diagrams drawn`)
    }
    const violations = () => page.evaluate(() => window.__violations)

    // ── The policy under test really is in force ────────────────────────────────────────
    const response = await page.goto('/o/fixture/p/DEMO/wiki/home/home')
    assert.equal(response.headers()['content-security-policy'], productionPolicy)
    await pageTitle('Home').waitFor()
    // An inline script is the probe: the browser must refuse it and report the refusal.
    await page.evaluate(() => {
      const probe = document.createElement('script')
      probe.textContent = 'window.__inlineRan = 1'
      document.head.append(probe)
      probe.remove()
    })
    assert.equal(await page.evaluate(() => window.__inlineRan), undefined, 'the policy blocks inline script, as in production')
    assert.equal((await violations()).length, 1)
    assert.match((await violations())[0], /^script-src/)
    await page.evaluate(() => (window.__violations.length = 0))

    // ── A page without diagrams: code as before, and the library is not fetched ─────────
    await content.locator('pre > code.language-ts').waitFor()
    await page.waitForTimeout(500)
    assert.deepEqual(libraryRequests, [], 'no Mermaid chunk for a page without diagrams')
    assert.equal(await content.locator('[data-diagram]').count(), 0)
    const plainCode = await content.locator('pre:has(> code.language-ts)').evaluate((element) => element.outerHTML)

    // ── Valid diagrams are drawn; the Markdown source is hidden, not shown twice ────────
    await page.goto('/o/fixture/p/DEMO/wiki/flow/flow')
    await pageTitle('How work flows').waitFor()
    await settled(2)
    assert.ok(libraryRequests.length > 0, 'the library was fetched for a page with a diagram')
    assert.equal(await sources.count(), 2)
    for (const source of await sources.all()) assert.ok(await source.isHidden(), 'drawn source is hidden')
    assert.equal(await failed.count(), 0)
    for (const image of await drawn.all()) {
      const box = await image.boundingBox()
      assert.ok(box.width > 150 && box.height > 100, `diagram has a real size: ${box.width}x${box.height}`)
    }
    // Other languages look the same as on a page without diagrams.
    assert.equal(await content.locator('pre:has(> code.language-ts)').evaluate((element) => element.outerHTML), plainCode)
    assert.ok(await content.getByText('Text after the diagrams.').isVisible())
    // The drawing is a picture: none of it is markup in the page.
    assert.equal(await content.locator('.aictiq-markdown svg, .aictiq-markdown foreignObject').count(), 0)
    assert.equal(await page.locator('[id^="aictiq-diagram-"], [id^="daictiq-diagram-"]').count(), 0, 'no scratch elements left')
    screenshots.push(['wiki-diagrams-light.png', await page.screenshot({ animations: 'disabled' })])

    // ── Theme change redraws in place ───────────────────────────────────────────────────
    const lightSources = await drawn.evaluateAll((images) => images.map((image) => image.src))
    await page.emulateMedia({ colorScheme: 'dark' })
    await page.waitForFunction(
      (before) => {
        const images = [...document.querySelectorAll('[data-diagram="drawn"] img')]
        return images.length === before.length && images.every((image, index) => image.src !== before[index] && image.complete && image.naturalWidth > 0)
      },
      lightSources,
    )
    assert.ok(await page.evaluate(() => document.documentElement.classList.contains('dark')))
    assert.equal(await drawn.count(), 2, 'redrawn, not added twice')
    screenshots.push(['wiki-diagrams-dark.png', await page.screenshot({ animations: 'disabled' })])
    const darkSources = await drawn.evaluateAll((images) => images.map((image) => image.src))
    await page.emulateMedia({ colorScheme: 'light' })
    await page.waitForFunction(
      (dark) => [...document.querySelectorAll('[data-diagram="drawn"] img')].every((image, index) => image.src !== dark[index]),
      darkSources,
    )

    // ── Editor: Preview draws the diagrams, and saving keeps the block as written ──────
    await content.getByRole('button', { name: 'Edit', exact: true }).click()
    const toggle = page.getByTestId('editor-preview-toggle')
    await toggle.waitFor()
    assert.equal(await content.locator('[data-diagram]').count(), 0, 'no live preview while editing')
    assert.equal(await content.locator('.ProseMirror pre').count(), 3)
    screenshots.push(['wiki-editor-editing.png', await page.screenshot({ animations: 'disabled' })])
    await toggle.click()
    await settled(2)
    assert.equal((await toggle.textContent()).trim(), 'Edit')
    assert.ok(await page.getByTestId('editor-preview').getByText('Text after the diagrams.').isVisible())
    screenshots.push(['wiki-editor-preview.png', await page.screenshot({ animations: 'disabled' })])
    await toggle.click()
    assert.equal(await content.locator('[data-diagram]').count(), 0)
    await content.locator('.ProseMirror').click()
    await page.keyboard.press('Control+End')
    await page.keyboard.type(' Edited.')
    await content.getByRole('button', { name: 'Save', exact: true }).click()
    await content.getByText('Text after the diagrams. Edited.').waitFor()
    assert.equal(writes.length, 1)
    assert.ok(writes[0].contentMd.includes(fence('mermaid', flowchart)), 'flowchart block saved unchanged')
    assert.ok(writes[0].contentMd.includes(fence('mermaid', sequence)), 'sequence block saved unchanged')
    assert.ok(writes[0].contentMd.includes(fence('ts', 'const answer = 42')))
    await settled(2)

    // ── Invalid, wide and hostile diagrams ──────────────────────────────────────────────
    await page.goto('/o/fixture/p/DEMO/wiki/edge/edge')
    await pageTitle('Edge cases').waitFor()
    await settled(2)
    assert.equal(await failed.count(), 1)
    const broken = sources.first()
    assert.ok(await broken.isVisible(), 'an invalid diagram keeps its source')
    assert.match(await broken.textContent(), /A -->/)
    const note = await failed.textContent()
    assert.match(note, /^Diagram not drawn: \S/)
    assert.ok(note.length < 200 && !note.includes('\n'), `short error: ${note}`)
    assert.ok(await content.getByText('The page continues.').isVisible(), 'the rest of the page still renders')

    const wideBox = content.locator('[data-diagram="drawn"]').first()
    const sizes = await wideBox.evaluate((element) => ({ scroll: element.scrollWidth, client: element.clientWidth }))
    assert.ok(sizes.scroll > sizes.client + 200, `the wide diagram scrolls in its own box: ${sizes.scroll} > ${sizes.client}`)
    assert.ok(await content.evaluate((element) => element.scrollWidth <= element.clientWidth), 'the page is not widened')
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'no page-level sideways scroll')

    // The hostile diagram was drawn as a picture and ran nothing.
    assert.ok(await painted())
    await page.waitForTimeout(500)
    assert.equal(await page.evaluate(() => window.__diagramRan), undefined)
    assert.equal(await content.locator('.aictiq-markdown').locator('svg, script, foreignObject, img[src="x"], a[href^="javascript"]').count(), 0)
    await content.getByText('A broken diagram:').scrollIntoViewIfNeeded()
    screenshots.push(['wiki-diagram-invalid-and-wide.png', await page.screenshot({ animations: 'disabled' })])

    // ── Phone: a diagram wider than the screen scrolls, the page does not ───────────────
    await page.setViewportSize({ width: 390, height: 844 })
    await page.goto('/o/fixture/p/DEMO/wiki/flow/flow')
    await pageTitle('How work flows').waitFor()
    await settled(2)
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'no sideways scroll on a phone')
    await drawn.first().scrollIntoViewIfNeeded()
    screenshots.push(['wiki-diagrams-phone.png', await page.screenshot({ animations: 'disabled' })])

    assert.deepEqual(await violations(), [], 'nothing was blocked by the production policy')
    assert.deepEqual(errors, [])
    assert.deepEqual(unexpected, [])
    await context.close()
    await mkdir(artifactDirectory, { recursive: true })
    for (const [name, bytes] of screenshots) await writeFile(resolve(artifactDirectory, name), bytes)
  } finally {
    await browser.close()
  }
})
