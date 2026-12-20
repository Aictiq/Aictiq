<script setup lang="ts">
import { Download } from '@lucide/vue'

import { retroExportHref } from '@/api/retros'

/**
 * Downloads of the retro as Markdown or CSV. The server builds each file from the viewer's
 * own board, so it holds what this page shows and nothing more.
 */
defineProps<{ slug: string; retroId: string }>()
</script>

<template>
  <span class="inline-flex items-center gap-2" data-testid="retro-export">
    <span class="text-muted-foreground inline-flex items-center gap-1">
      <Download class="size-4" aria-hidden="true" /> Export
    </span>
    <a
      class="border-input rounded border px-2 py-1 hover:underline"
      :href="retroExportHref(slug, retroId, 'md')"
      download
      data-testid="retro-export-md"
      >Markdown</a
    >
    <a
      class="border-input rounded border px-2 py-1 hover:underline"
      :href="retroExportHref(slug, retroId, 'csv')"
      download
      data-testid="retro-export-csv"
      >CSV</a
    >
  </span>
</template>
