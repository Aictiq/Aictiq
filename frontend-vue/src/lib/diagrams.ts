/**
 * Turns `mermaid` code blocks in already sanitised Markdown into diagrams.
 *
 * This runs after the HTML is mounted, not inside `renderMarkdown`: drawing is asynchronous
 * and its output is SVG, which the sanitiser's allowlist deliberately leaves out. The
 * Markdown stays the source of truth - the code block is hidden, not replaced, so a failed
 * or repeated draw always starts from the text the author wrote.
 *
 * **The diagram source is untrusted**, like the rest of the page. The drawn SVG never
 * becomes markup in this document: it is shown through an `<img>` with a `data:` URL, where
 * a browser runs no script, follows no link and loads nothing external. Whatever a crafted
 * diagram gets past the drawing library, it stays inside a picture.
 */

/** Draws one diagram and resolves to SVG markup. Rejects when the source is not valid. */
export type DiagramRenderer = (source: string, dark: boolean) => Promise<string>

const blockSelector = 'pre > code.language-mermaid'
const runs = new WeakMap<Element, number>()

/**
 * Draws every diagram under `root`. `load` is called only when there is one, so a page
 * without diagrams never downloads the drawing library. Safe to call again for a theme
 * change or new content: the latest call wins and earlier ones leave nothing behind.
 */
export async function renderDiagrams(
  root: HTMLElement,
  load: () => Promise<DiagramRenderer>,
  dark: boolean,
): Promise<void> {
  const run = (runs.get(root) ?? 0) + 1
  runs.set(root, run)
  const current = () => runs.get(root) === run && root.isConnected

  const blocks = [...root.querySelectorAll<HTMLElement>(blockSelector)]
  if (!blocks.length) return

  let render: DiagramRenderer
  try {
    render = await load()
  } catch {
    if (current()) for (const code of blocks) show(code, failure('The diagram library could not be loaded.'))
    return
  }

  for (const code of blocks) {
    const source = code.textContent ?? ''
    let result: HTMLElement
    try {
      result = figure(await render(source, dark))
    } catch (error) {
      result = failure(shortError(error))
    }
    if (!current()) return
    show(code, result)
  }
}

/** Puts `result` after the block, replacing an earlier result. A failure keeps the source visible. */
function show(code: HTMLElement, result: HTMLElement) {
  const pre = code.parentElement!
  const next = pre.nextElementSibling
  if (next?.hasAttribute('data-diagram')) next.remove()
  pre.hidden = result.dataset.diagram === 'drawn'
  pre.after(result)
}

function figure(svg: string): HTMLElement {
  const image = document.createElement('img')
  const { src, width, height } = svgImage(svg)
  image.src = src
  image.alt = 'Diagram'
  if (width && height) {
    image.width = width
    image.height = height
  }
  const wrapper = document.createElement('div')
  wrapper.className = 'aictiq-diagram'
  wrapper.dataset.diagram = 'drawn'
  wrapper.append(image)
  return wrapper
}

function failure(message: string): HTMLElement {
  const note = document.createElement('p')
  note.className = 'aictiq-diagram-error'
  note.dataset.diagram = 'failed'
  note.setAttribute('role', 'note')
  // textContent: the message can quote the diagram source.
  note.textContent = `Diagram not drawn: ${message}`
  return note
}

/**
 * An image needs its own size, and drawing libraries tend to emit `width="100%"` with the
 * real size only in the view box. Read it from there and pin it on the root element.
 */
function svgImage(svg: string): { src: string; width?: number; height?: number } {
  const element = parseSvg(svg)

  const box = (element.getAttribute('viewBox') ?? '').split(/[\s,]+/).map(Number)
  const width = Math.ceil(box[2] ?? NaN)
  const height = Math.ceil(box[3] ?? NaN)
  const sized = box.length === 4 && width > 0 && height > 0
  if (sized) {
    element.setAttribute('width', String(width))
    element.setAttribute('height', String(height))
    element.removeAttribute('style')
  }
  const markup = new XMLSerializer().serializeToString(element)
  return {
    src: `data:image/svg+xml;charset=utf-8,${encodeURIComponent(markup)}`,
    ...(sized ? { width, height } : {}),
  }
}

/**
 * Drawing libraries build their output in an HTML document and hand back its `innerHTML`, so
 * a diagram with HTML labels can carry `<br>` or `&nbsp;`, which XML refuses. Read such output
 * the way it was written, with the HTML parser, and let the serialiser make XML of it. Parsing
 * is inert either way: a parsed document runs no script and loads nothing.
 */
function parseSvg(svg: string): Element {
  const parser = new DOMParser()
  const xml = parser.parseFromString(svg, 'image/svg+xml')
  if (xml.documentElement.localName === 'svg' && !xml.querySelector('parsererror')) return xml.documentElement
  const { body } = parser.parseFromString(svg, 'text/html')
  const element = body.firstElementChild
  if (body.childElementCount !== 1 || element?.localName !== 'svg') throw new Error('The diagram could not be drawn.')
  return element
}

/** The first line of the library's message: enough to find the mistake, not a stack of text. */
function shortError(error: unknown): string {
  const message = error instanceof Error ? error.message : String(error)
  const line = message.split('\n').find((part) => part.trim())?.trim() ?? ''
  if (!line) return 'the source is not a valid diagram.'
  return line.length > 160 ? `${line.slice(0, 159)}…` : line
}
