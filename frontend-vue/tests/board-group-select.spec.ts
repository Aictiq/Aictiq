import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import { nextTick } from 'vue'

import BoardGroupSelect from '@/components/items/BoardGroupSelect.vue'
import type { BoardGrouping } from '@/lib/board'

describe('BoardGroupSelect', () => {
  afterEach(() => (document.body.innerHTML = ''))
  const render = (modelValue: BoardGrouping) =>
    mount(BoardGroupSelect, { props: { modelValue }, attachTo: document.body })
  const open = async (wrapper: ReturnType<typeof render>) => {
    await wrapper.get('button').trigger('keydown', { key: 'Enter' })
    await nextTick()
    return [...document.querySelectorAll<HTMLElement>('[role="menuitemradio"]')]
  }

  it('says what the board is grouped by, and nothing more when it is not', () => {
    expect(render('none').get('button').text()).toBe('Group')
    expect(render('assignee').get('button').text()).toBe('Group: Assignee')
  })

  it('offers every grouping and marks the current one', async () => {
    const options = await open(render('epic'))
    expect(options.map((option) => option.textContent?.trim())).toEqual([
      'None', 'Assignee', 'Epic', 'Feature', 'Label', 'Priority', 'Sprint',
    ])
    expect(options.filter((option) => option.ariaChecked === 'true' || option.getAttribute('aria-checked') === 'true').map((option) => option.textContent?.trim())).toEqual(['Epic'])
  })

  it('reports a choice, none included', async () => {
    const wrapper = render('epic')
    ;(await open(wrapper)).find((option) => option.textContent?.trim() === 'None')!.click()
    await nextTick()
    expect(wrapper.emitted('update:modelValue')).toEqual([['none']])
  })
})
