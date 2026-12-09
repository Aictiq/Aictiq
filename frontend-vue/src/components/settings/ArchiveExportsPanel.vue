<script setup lang="ts">
import { Download, Loader2 } from '@lucide/vue'
import { computed, onBeforeUnmount, ref, watch } from 'vue'

import {
  archiveDownloadHref,
  formatBytes,
  isArchiveExportActive,
  listArchiveExports,
  startArchiveExport,
  stepPercent,
  type ArchiveExportStatus,
  type ArchiveExportView,
} from '@/api/archives'
import UiPageState from '@/components/UiPageState.vue'
import { Button } from '@/components/ui/button'
import { useToast } from '@/composables/useToast'
import { ConflictError } from '@/utils/api'

/**
 * Starts an archive export and lists the caller's recent ones, for one project when
 * `projectKey` is given and for the whole organization otherwise. While any export is
 * queued or running the list is refreshed every 2 seconds.
 */
const props = defineProps<{
  slug: string
  projectKey?: string | null
  /** The button text, e.g. "Export project data". */
  label: string
}>()

const toast = useToast()

const exports = ref<ArchiveExportView[]>([])
const loading = ref(true)
const starting = ref(false)
let timer: ReturnType<typeof setTimeout> | null = null

const active = computed(() => exports.value.some(isArchiveExportActive))

function stopPolling() {
  if (timer) clearTimeout(timer)
  timer = null
}

function schedule(delay = 2000) {
  stopPolling()
  if (active.value) timer = setTimeout(refresh, delay)
}

async function refresh() {
  try {
    exports.value = await listArchiveExports(props.slug, props.projectKey)
    schedule()
  } catch {
    // One missed poll is not a failed export; try again a little later.
    if (active.value) schedule(4000)
  }
}

async function load() {
  stopPolling()
  loading.value = true
  try {
    exports.value = await listArchiveExports(props.slug, props.projectKey)
    schedule()
  } catch (error) {
    exports.value = []
    toast.error(error)
  } finally {
    loading.value = false
  }
}

async function start() {
  starting.value = true
  try {
    const queued = await startArchiveExport(props.slug, props.projectKey)
    exports.value = [queued, ...exports.value.filter((entry) => entry.id !== queued.id)]
    schedule()
  } catch (error) {
    toast.error(error)
    // Already one in progress: show it.
    if (error instanceof ConflictError) await refresh()
  } finally {
    starting.value = false
  }
}

const statusLabels: Record<ArchiveExportStatus, string> = {
  pending: 'Queued',
  running: 'Exporting',
  completed: 'Ready',
  failed: 'Failed',
  expired: 'Expired',
}

function statusLabel(status: ArchiveExportStatus) {
  return statusLabels[status]
}

function formatDate(value: string | null) {
  return value ? new Date(value).toLocaleString() : ''
}

function plural(count: number, one: string, many: string) {
  return `${count} ${count === 1 ? one : many}`
}

watch(() => [props.slug, props.projectKey], load, { immediate: true })
onBeforeUnmount(stopPolling)
</script>

<template>
  <div class="grid gap-4" data-testid="archive-exports">
    <div>
      <Button :disabled="starting || active" @click="start">
        <Loader2 v-if="starting" class="size-4 animate-spin" aria-hidden="true" />
        {{ label }}
      </Button>
      <p v-if="active" class="text-muted-foreground mt-1.5 text-xs">
        An export is in progress. You can leave this page; it keeps running.
      </p>
    </div>

    <UiPageState v-if="loading" state="loading" />
    <ul
      v-else-if="exports.length"
      class="border-border divide-border divide-y rounded-lg border text-sm"
    >
      <li
        v-for="entry in exports"
        :key="entry.id"
        class="grid gap-1.5 px-3 py-2.5"
        data-testid="archive-export"
      >
        <div class="flex flex-wrap items-baseline justify-between gap-2">
          <span>
            <span class="font-medium">{{ statusLabel(entry.status) }}</span>
            <span class="text-muted-foreground text-xs"> · {{ formatDate(entry.createdAt) }}</span>
          </span>
          <a
            v-if="entry.status === 'completed' && entry.downloadUrl"
            :href="archiveDownloadHref(entry.downloadUrl)"
            class="text-primary inline-flex items-center gap-1 text-sm font-medium hover:underline"
            :download="entry.fileName ?? true"
          >
            <Download class="size-4" aria-hidden="true" />
            Download
          </a>
        </div>

        <template v-if="isArchiveExportActive(entry)">
          <div class="flex items-center gap-3">
            <div
              class="bg-muted h-2 flex-1 overflow-hidden rounded-full"
              role="progressbar"
              :aria-valuenow="stepPercent(entry)"
              aria-valuemin="0"
              aria-valuemax="100"
              aria-label="Export progress"
            >
              <div
                class="bg-primary h-full rounded-full transition-[width]"
                :style="{ width: `${stepPercent(entry)}%` }"
              />
            </div>
            <span class="text-muted-foreground font-mono text-xs">
              {{ entry.processedSteps }} / {{ entry.totalSteps }}
            </span>
          </div>
        </template>

        <template v-else-if="entry.status === 'completed' || entry.status === 'expired'">
          <p class="text-muted-foreground text-xs">
            <template v-if="entry.sizeBytes !== null"
              >{{ formatBytes(entry.sizeBytes) }} ·
            </template>
            {{ plural(entry.items, 'item', 'items') }} ·
            {{ plural(entry.attachments, 'attachment', 'attachments') }}
          </p>
          <p
            v-if="entry.missingAttachments > 0"
            class="text-xs text-amber-700 dark:text-amber-400"
            data-testid="archive-missing"
          >
            {{ plural(entry.missingAttachments, 'attachment was', 'attachments were') }} no longer
            stored and {{ entry.missingAttachments === 1 ? 'is' : 'are' }} listed in manifest.json.
          </p>
          <p class="text-muted-foreground text-xs">
            <template v-if="entry.status === 'expired'">Expired</template>
            <template v-else-if="entry.expiresAt">
              Link expires {{ formatDate(entry.expiresAt) }}
            </template>
          </p>
        </template>

        <p v-else-if="entry.status === 'failed'" class="text-destructive text-xs" role="alert">
          {{ entry.error ?? 'The export failed.' }}
        </p>
      </li>
    </ul>
    <p v-else class="text-muted-foreground text-sm">You have not exported anything here yet.</p>
  </div>
</template>
