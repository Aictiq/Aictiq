import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'

import type { WorkItem } from '@/api/items'
import { bulkUpdateItems, type BulkItemSet } from '@/api/templates'
import { useToast } from '@/composables/useToast'
import { pruneSelection, toggleSelection } from '@/lib/bulk-selection'
import { touchesWorkData } from '@/lib/workQueries'
import { replaceListedItem } from '@/lib/inline-edits'

/**
 * Checkbox selection over the rows on screen and one bulk edit for all of them.
 *
 * `items` is the rows in the order they are shown, which is what a shift click ranges over.
 * The server answers per item: a refusal (a stale version, a finished item of a completed
 * sprint, a transition the workflow does not allow) is kept in `failures` for its row to
 * show, and the rest go through. Escape clears the selection unless `blocked` says another
 * layer, such as a dialog, owns the key.
 */
export function useBulkEdit(options: {
  slug: () => string
  projectKey: () => string
  items: () => WorkItem[]
  blocked?: () => boolean
}) {
  const client = useQueryClient()
  const toast = useToast()
  const state = shallowRef({ selected: new Set<string>(), anchor: null as string | null })
  const failures = ref(new Map<string, string>())
  const keys = computed(() => options.items().map((item) => item.key))
  const selected = computed(() => state.value.selected)
  const selectedItems = computed(() =>
    options.items().filter((item) => selected.value.has(item.key)),
  )
  const allSelected = computed(
    () => keys.value.length > 0 && keys.value.every((key) => selected.value.has(key)),
  )

  watch(keys, (listed) => {
    state.value = pruneSelection(state.value, listed)
    const kept = [...failures.value].filter(([key]) => listed.includes(key))
    if (kept.length !== failures.value.size) failures.value = new Map(kept)
  })

  function toggle(key: string, shift = false) {
    state.value = toggleSelection(state.value, keys.value, key, shift)
  }
  /** Replaces the selection outright, as a plain row click or the keyboard does. */
  function select(next: Set<string>, anchor: string | null = state.value.anchor) {
    state.value = { selected: next, anchor }
  }
  function toggleAll() {
    state.value = { selected: allSelected.value ? new Set() : new Set(keys.value), anchor: null }
  }
  function clear() {
    state.value = { selected: new Set(), anchor: null }
    failures.value = new Map()
  }

  function onKeydown(event: KeyboardEvent) {
    if (event.key !== 'Escape' || event.defaultPrevented || !selected.value.size) return
    const target = event.target
    const typing =
      target instanceof HTMLElement &&
      (target.isContentEditable ||
        target instanceof HTMLTextAreaElement ||
        target instanceof HTMLSelectElement ||
        (target instanceof HTMLInputElement && target.type !== 'checkbox'))
    // An open dialog, menu, popover or sheet closes on this Escape itself; reka-ui marks every
    // such layer, including ones this view does not know about (the shell's menus and sheets).
    if (typing || options.blocked?.() || document.querySelector('[data-dismissable-layer]')) return
    clear()
  }
  window.addEventListener('keydown', onKeydown)
  onBeforeUnmount(() => window.removeEventListener('keydown', onKeydown))

  async function apply(set: BulkItemSet) {
    const targets = selectedItems.value
    if (!targets.length) return
    try {
      const { results } = await bulkUpdateItems<WorkItem>(
        options.slug(),
        options.projectKey(),
        targets.map((item) => item.key),
        set,
        Object.fromEntries(targets.map((item) => [item.key, item.version])),
      )
      const failed = results.filter((result) => result.status !== 200)
      failures.value = new Map(
        failed.map((result) => [result.key, result.detail ?? 'This item was not changed.']),
      )
      // Fresh versions straight away, so a second edit does not wait on the refetch.
      for (const result of results) {
        const item = result.item
        if (item)
          client.setQueriesData(
            { predicate: (query) => query.queryKey.includes(options.slug()) },
            (data: unknown) => replaceListedItem(data, item.id, () => item),
          )
      }
      const updated = results.length - failed.length
      if (!failed.length) toast.saved(`${updated} item${updated === 1 ? '' : 's'} updated.`)
      else
        toast.warning(
          updated
            ? `${updated} of ${results.length} items updated.`
            : `None of the ${results.length} items could be updated.`,
          failed
            .slice(0, 3)
            .map((result) => `${result.key}: ${result.detail ?? 'not changed'}`)
            .join(' ') + (failed.length > 3 ? ` And ${failed.length - 3} more.` : ''),
        )
      const touches = touchesWorkData(
        options.slug(),
        targets.map((item) => item.key),
      )
      await client.invalidateQueries({ predicate: (query) => touches(query.queryKey) })
    } catch (error) {
      toast.error(error, 'The selected items could not be updated.')
      throw error
    }
  }

  return { selected, selectedItems, allSelected, failures, toggle, select, toggleAll, clear, apply }
}
