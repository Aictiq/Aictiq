<script setup lang="ts">
import { computed, ref } from 'vue'
import { useMutation, useQuery } from '@tanstack/vue-query'
import { BookOpen, RefreshCw } from '@lucide/vue'

import { retroWikiPageKey, updateRetroSummary } from '@/api/retros'
import { getRetroWikiPage } from '@/api/wiki'
import { useToast } from '@/composables/useToast'
import { wikiPath } from '@/router/paths'

/**
 * A done retro's summary in the project wiki: a link to its page and, for the facilitator,
 * "Update summary", which rewrites the page from the retro as it is now (no chat message).
 * The workers write the page a moment after the retro closes or the button is pressed, so the
 * link is looked up again every few seconds for a short while until it is there.
 */
const props = defineProps<{
  slug: string
  projectKey: string
  retroId: string
  canUpdate: boolean
}>()

/** How often, and for how long after the page was due, the link is looked up again. */
const POLL_MS = 3000
const POLL_WINDOW_MS = 30_000

const toast = useToast()
const dueSince = ref(Date.now())
const updating = ref(false)
const polling = () => Date.now() - dueSince.value < POLL_WINDOW_MS

const page = useQuery({
  queryKey: computed(() => retroWikiPageKey(props.slug, props.retroId)),
  queryFn: () => getRetroWikiPage(props.slug, props.projectKey, props.retroId),
  // Until it is there, and briefly after an update so a changed page shows its new state.
  refetchInterval: (query) =>
    (query.state.data === null || updating.value) && polling() ? POLL_MS : false,
})

const update = useMutation({
  mutationFn: () => updateRetroSummary(props.slug, props.retroId),
  onSuccess: () => {
    dueSince.value = Date.now()
    updating.value = true
    setTimeout(() => (updating.value = false), POLL_WINDOW_MS)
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
      v-else
      class="text-muted-foreground text-sm"
      role="status"
      data-testid="retro-summary-pending"
    >
      {{ page.isFetched.value ? 'The wiki summary is being written.' : '' }}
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
