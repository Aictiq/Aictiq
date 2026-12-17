import type { DiagramRenderer } from '@/lib/diagrams'

/**
 * The Mermaid side of `renderDiagrams`. Nothing imports `mermaid` statically, so the library
 * is its own chunk and is fetched the first time a page with a diagram is shown.
 *
 * `securityLevel: 'strict'` makes Mermaid encode tags in labels and drop click handlers, and
 * a diagram cannot lift it: Mermaid ignores `securityLevel` in a diagram's own `init`
 * directive. The output still only ever reaches the page as a picture (see `diagrams.ts`).
 */
let ready: Promise<DiagramRenderer> | undefined
let count = 0

export function loadMermaid(): Promise<DiagramRenderer> {
  ready ??= import('mermaid').then(({ default: mermaid }): DiagramRenderer => {
    // Mermaid keeps one configuration and one work area in the document, so diagrams are
    // drawn one at a time even when two readers on a page ask at once.
    let queue: Promise<unknown> = Promise.resolve()
    return (source, dark) => {
      const drawn = queue.then(async () => {
        const id = `aictiq-diagram-${++count}`
        mermaid.initialize({
          startOnLoad: false,
          securityLevel: 'strict',
          theme: dark ? 'dark' : 'default',
          // Labels as SVG text: HTML labels need <foreignObject>, which not every browser
          // paints inside an image.
          htmlLabels: false,
          // A picture cannot use the page's web fonts, so measure with what it will have.
          fontFamily: 'ui-sans-serif, system-ui, sans-serif',
          // An invalid diagram rejects; our own one-line note is shown, not Mermaid's drawing.
          suppressErrorRendering: true,
        })
        try {
          return (await mermaid.render(id, source)).svg
        } finally {
          // Mermaid's scratch elements, which a failed draw can leave behind.
          document.getElementById(id)?.remove()
          document.getElementById(`d${id}`)?.remove()
        }
      })
      queue = drawn.catch(() => undefined)
      return drawn
    }
  })
  // A failed download (offline, a deploy that replaced the chunk) is retried next time.
  ready.catch(() => (ready = undefined))
  return ready
}
