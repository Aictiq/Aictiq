<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useMutation, useQuery } from '@tanstack/vue-query'
import { BookOpen, RefreshCw } from '@lucide/vue'

import { retroWikiPageKey, updateRetroSummary } from '@/api/retros'
import { getRetroWikiPage } from '@/api/wiki'
import { useToast } from '@/composables/useToast'
import { wikiPath } from '@/router/paths'

/**
 * A done retro's summary in the project wiki: a link to its page and, for the facilitator,
 * "Update summary", which rewrites the page from the retro as it is now (no chat message).
 * The workers write the page a moment after the retro closes or the button is pressed, so only
 * then is the link looked up again every few seconds, for a short while. A retro closed long
 * ago without a page (one closed before summaries existed, or whose page was deleted) shows
 * nothing, except to the facilitator, who is told how to write it.
 */
const props = defineProps<{
  slug: string
  projectKey: string
  retroId: string
  canUpdate: boolean
  /** When the retro was done, and the server's time when the board was read, from the board. */
  completedAt: string | null | undefined
  serverNow: string
}>()

/** How often the link is looked up while it is due. */
const POLL_MS = 3000
/** How long after a close the page is waited for. */
const CLOSE_WINDOW_MS = 120_000
/** How long after "Update summary" the page is watched for its new revision. */
const UPDATE_WINDOW_MS = 30_000

const toast = useToast()
/** Whether the page is due now: the retro just closed, or the summary was just updated. */
const waiting = ref(false)
/** Whether the wait follows "Update summary", so an existing page is looked up again too. */
const updating = ref(false)
let timer: ReturnType<typeof setTimeout> | undefined

/** Waits for the page for `ms` from now, or longer if already waiting longer. */
function waitFor(ms: number, afterUpdate = false) {
  if (ms <= 0) return
  clearTimeout(timer)
  waiting.value = true
  updating.value = afterUpdate
  timer = setTimeout(() => {
    waiting.value = false
    updating.value = false
  }, ms)
}
onBeforeUnmount(() => clearTimeout(timer))

// Measured on the server's clock, so a client whose clock is off still waits the right time.
watch(
  () => [props.completedAt, props.serverNow] as const,
  ([completedAt, serverNow]) => {
    if (!completedAt || updating.value) return
    const age = Date.parse(serverNow) - Date.parse(completedAt)
    if (Number.isFinite(age) && !waiting.value) waitFor(CLOSE_WINDOW_MS - Math.max(0, age))
  },
  { immediate: true },
)

const page = useQuery({
  queryKey: computed(() => retroWikiPageKey(props.slug, props.retroId)),
  queryFn: () => getRetroWikiPage(props.slug, props.projectKey, props.retroId),
  refetchInterval: (query) =>
    waiting.value && (query.state.data === null || updating.value) ? POLL_MS : false,
})

const update = useMutation({
  mutationFn: () => updateRetroSummary(props.slug, props.retroId),
  onSuccess: () => {
    waitFor(UPDATE_WINDOW_MS, true)
    toast.success('The summary is being updated. The wiki page follows in a moment.')
    void page.refetch()
  },
  onError: (error) => toast.error(error, 'The summary could not be updated.'),
})

const href = computed(() =>
  page.data.value
    ? wikiPath(props.slug, props.projectKey, page.data.value.id, page.data.value.slug)
    : null,
)
/** What to say while there is no page: only something the viewer can wait for or act on. */
const missing = computed(() => {
  if (href.value || !page.isFetched.value) return null
  if (waiting.value) return 'The wiki summary is being written.'
  return props.canUpdate ? 'No wiki summary yet. Choose Update summary to write it.' : null
})
</script>

<template>
  <span class="inline-flex items-center gap-2" data-testid="retro-summary">
    <RouterLink
      v-if="href"
      :to="href"
      class="border-input inline-flex items-center gap-1 rounded border px-2 py-1 hover:underline"
      data-testid="retro-summary-link"
    >
      <BookOpen class="size-4" aria-hidden="true" /> Wiki summary
    </RouterLink>
    <span
      v-else-if="missing"
      class="text-muted-foreground text-sm"
      role="status"
      data-testid="retro-summary-pending"
    >
      {{ missing }}
    </span>
    <button
      v-if="canUpdate"
      type="button"
      class="border-input inline-flex items-center gap-1 rounded border px-2 py-1 disabled:opacity-50"
      :disabled="update.isPending.value"
      data-testid="retro-summary-update"
      @click="update.mutate()"
    >
      <RefreshCw class="size-4" aria-hidden="true" /> Update summary
    </button>
  </span>
</template>
