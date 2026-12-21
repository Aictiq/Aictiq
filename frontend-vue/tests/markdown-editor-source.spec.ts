import { EditorContent, type Editor } from '@tiptap/vue-3'
import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'

import MarkdownEditor from '@/components/common/MarkdownEditor.vue'

vi.mock('@/composables/useToast', () => ({ useToast: () => ({ error: vi.fn() }) }))

// Written the way an agent or the API writes a table: padded for display width, so the ✅
// column is one space short of what the editor's serializer produces, and the table closes
// the document, which makes TrailingNode add a paragraph on the first transaction.
const agentTable = [
  '',
  '| Issue                  | Status | Verified |',
  '| ---------------------- | ------ | -------- |',
  '| Address endpoint fails | ✅      |          |',
  '| Status is not returned | ✅     |          |',
].join('\n')

const wrappers: VueWrapper[] = []
afterEach(() => {
  wrappers.splice(0).forEach((wrapper) => wrapper.unmount())
  document.body.innerHTML = ''
})

/** Mounted the way ItemDetail uses it: every emitted value comes back as the new prop. */
async function bound(markdown: string) {
  let current = markdown
  const wrapper: VueWrapper = mount(MarkdownEditor, {
    attachTo: document.body,
    props: {
      modelValue: markdown,
      'onUpdate:modelValue': (value: string) => {
        current = value
        void wrapper.setProps({ modelValue: value })
      },
    },
  })
  wrappers.push(wrapper)
  await new Promise((resolve) => setTimeout(resolve))
  const editor = wrapper.findComponent(EditorContent).props('editor') as Editor
  return { wrapper, editor, value: () => current }
}

describe('MarkdownEditor keeps the text it was given until someone edits it', () => {
  it('a transaction that edits nothing leaves a table-closed description unchanged', async () => {
    const { editor, value } = await bound(agentTable)
    expect(editor.getMarkdown()).not.toBe(agentTable)

    // What a hover over a column edge or a click into a cell does: a transaction with no
    // steps of its own, after which TrailingNode appends a paragraph.
    editor.view.dispatch(editor.state.tr.setMeta('probe', true))
    editor.commands.setTextSelection(3)
    await nextTick()

    expect(editor.state.doc.lastChild?.type.name).toBe('paragraph')
    expect(value()).toBe(agentTable)
  })

  it('a real edit emits the edited text, and undoing it restores the given text in place', async () => {
    const { editor, value } = await bound(agentTable)
    editor.commands.setTextSelection(3)
    editor.commands.insertContent('X')
    await nextTick()
    expect(value()).not.toBe(agentTable)
    expect(value()).toContain('X')

    editor.commands.undo()
    await nextTick()
    expect(value()).toBe(agentTable)
    // The echo of the given text must not reload the document under the cursor.
    expect(editor.state.doc.lastChild?.type.name).toBe('paragraph')
  })

  it('new text from outside becomes the text that unchanged documents report', async () => {
    const { wrapper, editor, value } = await bound('Plain text')
    await wrapper.setProps({ modelValue: agentTable })
    expect(editor.getText()).toContain('Address endpoint fails')

    editor.commands.setTextSelection(3)
    const at = editor.state.selection.from
    editor.commands.insertContent('X')
    editor.commands.deleteRange({ from: at, to: at + 1 })
    await nextTick()
    expect(value()).toBe(agentTable)
  })
})
