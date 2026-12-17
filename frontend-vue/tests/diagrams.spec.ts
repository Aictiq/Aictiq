// @vitest-environment jsdom
//
// jsdom for the same reason as markdown.spec.ts: the input goes through DOMPurify first.

import { EditorContent, type Editor } from '@tiptap/vue-3'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'

import MarkdownEditor from '@/components/common/MarkdownEditor.vue'
import { renderDiagrams, type DiagramRenderer } from '@/lib/diagrams'
import { renderMarkdown } from '@/lib/markdown'

vi.mock('@/composables/useToast', () => ({ useToast: () => ({ error: vi.fn() }) }))

const svg = '<svg xmlns="http://www.w3.org/2000/svg" width="100%" style="max-width: 300px" viewBox="0 0 300.4 120"><text>A</text></svg>'
const page = '# Title\n\n```mermaid\ngraph TD\n  A --> B\n```\n\n```ts\nconst a = 1\n```\n\nAfter.'

function mounted(markdown: string): HTMLElement {
  const root = document.createElement('div')
  root.innerHTML = renderMarkdown(markdown)
  document.body.append(root)
  return root
}

afterEach(() => (document.body.innerHTML = ''))

describe('renderDiagrams', () => {
  it('draws a mermaid block as an image and leaves other code alone', async () => {
    const root = mounted(page)
    const other = root.querySelector('code.language-ts')!.parentElement!.outerHTML
    const render = vi.fn<DiagramRenderer>(async () => svg)

    await renderDiagrams(root, async () => render, true)

    expect(render).toHaveBeenCalledWith('graph TD\n  A --> B\n', true)
    const image = root.querySelector<HTMLImageElement>('[data-diagram="drawn"] img')!
    expect(image.src.startsWith('data:image/svg+xml;charset=utf-8,')).toBe(true)
    expect([image.width, image.height]).toEqual([301, 120])
    // The picture carries its own size: an image has no page to be 100% of.
    expect(decodeURIComponent(image.src)).toContain('width="301"')
    expect(decodeURIComponent(image.src)).not.toContain('max-width')
    expect(root.querySelector<HTMLElement>('pre:has(code.language-mermaid)')!.hidden).toBe(true)
    expect(root.querySelector('code.language-ts')!.parentElement!.outerHTML).toBe(other)
    // Nothing the drawing produced is markup in the page.
    expect(root.querySelector('svg')).toBeNull()
  })

  it('does not load the library for a page without diagrams', async () => {
    const load = vi.fn()
    await renderDiagrams(mounted('```ts\nconst a = 1\n```'), load, false)
    expect(load).not.toHaveBeenCalled()
  })

  it('keeps the source and shows a short error for an invalid diagram, and draws the rest', async () => {
    const root = mounted('```mermaid\nnot a diagram\n```\n\nBetween.\n\n```mermaid\ngraph TD\n```')
    const render: DiagramRenderer = async (source) => {
      if (source.startsWith('not')) throw new Error('Parse error on line 1:\nnot a diagram\n^\n<img src=x onerror=alert(1)>')
      return svg
    }

    await renderDiagrams(root, async () => render, false)

    const [bad, good] = root.querySelectorAll<HTMLElement>('pre')
    expect(bad!.hidden).toBe(false)
    expect(bad!.textContent).toContain('not a diagram')
    expect(bad!.nextElementSibling!.textContent).toBe('Diagram not drawn: Parse error on line 1:')
    expect(good!.nextElementSibling!.querySelector('img')).not.toBeNull()
    expect(root.textContent).toContain('Between.')
  })

  it('refuses output that is not an SVG document', async () => {
    const root = mounted('```mermaid\ngraph TD\n```')
    await renderDiagrams(root, async () => async () => '<div><script>alert(1)</script></div>', false)
    expect(root.querySelector('img')).toBeNull()
    expect(root.querySelector('script')).toBeNull()
    expect(root.querySelector('[data-diagram="failed"]')).not.toBeNull()
  })

  it('accepts SVG written as HTML, and turns it into a well-formed picture', async () => {
    const root = mounted('```mermaid\ngraph TD\n```')
    const html = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 50"><foreignObject><div>one<br>two&nbsp;three</div></foreignObject></svg>'
    await renderDiagrams(root, async () => async () => html, false)

    const image = root.querySelector<HTMLImageElement>('[data-diagram="drawn"] img')!
    const markup = decodeURIComponent(image.src.slice(image.src.indexOf(',') + 1))
    // XML has no void elements and no `&nbsp;`: both must have been rewritten.
    expect(markup).toMatch(/one<br[^>]*\/>two/)
    expect(markup).not.toContain('&nbsp;')
    expect(markup).toContain('xmlns="http://www.w3.org/1999/xhtml"')
    expect(root.querySelector('svg')).toBeNull()
  })

  it('redraws in place, and a newer call wins over a slower earlier one', async () => {
    const root = mounted('```mermaid\ngraph TD\n```')
    let release!: (value: string) => void
    const slow: DiagramRenderer = () => new Promise((resolve) => (release = resolve))
    const first = renderDiagrams(root, async () => slow, false)
    await nextTick()
    await renderDiagrams(root, async () => async () => svg.replace('>A<', '>dark<'), true)
    release(svg)
    await first

    const images = root.querySelectorAll<HTMLImageElement>('img')
    expect(images).toHaveLength(1)
    expect(decodeURIComponent(images[0]!.src)).toContain('>dark<')
  })

  it('says so when the library cannot be loaded', async () => {
    const root = mounted('```mermaid\ngraph TD\n```')
    await renderDiagrams(root, () => Promise.reject(new Error('chunk failed')), false)
    expect(root.querySelector('pre')!.hidden).toBe(false)
    expect(root.querySelector('[data-diagram="failed"]')!.textContent).toContain('could not be loaded')
  })
})

describe('mermaid blocks in the editor', () => {
  it('keeps the block and its language when a page is opened and saved', async () => {
    const wrapper = mount(MarkdownEditor, { attachTo: document.body, props: { modelValue: page } })
    await nextTick()
    const editor = wrapper.findComponent(EditorContent).props('editor') as Editor

    expect(editor.getMarkdown()).toContain('```mermaid\ngraph TD\n  A --> B\n```')
    // An edit elsewhere re-serialises the whole document.
    editor.chain().focus('end').insertContent(' More.').run()
    const saved = (wrapper.emitted('update:modelValue')!.at(-1) as string[])[0]!
    expect(saved).toContain('```mermaid\ngraph TD\n  A --> B\n```')
    expect(saved).toContain('```ts\nconst a = 1\n```')
    wrapper.unmount()
  })

  it('flips between editing and a preview of the page without losing the text', async () => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }] })
    const wrapper = mount(MarkdownEditor, {
      attachTo: document.body,
      props: { modelValue: page, preview: true },
      global: { plugins: [[VueQueryPlugin, { queryClient: new QueryClient() }], router] },
    })
    await nextTick()
    const toggle = wrapper.get('[data-testid="editor-preview-toggle"]')
    expect(toggle.text()).toBe('Preview')
    expect(wrapper.find('[data-testid="editor-preview"]').exists()).toBe(false)

    await toggle.trigger('click')

    expect(toggle.text()).toBe('Edit')
    expect(toggle.attributes('aria-pressed')).toBe('true')
    expect(wrapper.get('[data-testid="editor-preview"]').html()).toContain('<h1>Title</h1>')
    expect(wrapper.get('.ProseMirror').isVisible()).toBe(false)
    expect(wrapper.get('[aria-label="Bold"]').attributes('disabled')).toBeDefined()

    await toggle.trigger('click')

    expect(wrapper.get('.ProseMirror').isVisible()).toBe(true)
    const editor = wrapper.findComponent(EditorContent).props('editor') as Editor
    expect(editor.getMarkdown()).toContain('```mermaid\ngraph TD\n  A --> B\n```')
    wrapper.unmount()
  })

  it('offers no preview unless asked', async () => {
    const wrapper = mount(MarkdownEditor, { props: { modelValue: page } })
    expect(wrapper.find('[data-testid="editor-preview-toggle"]').exists()).toBe(false)
    wrapper.unmount()
  })
})
