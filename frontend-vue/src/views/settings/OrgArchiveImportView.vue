<script setup lang="ts">
import { Loader2 } from '@lucide/vue'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { RouterLink } from 'vue-router'

import {
  deleteArchiveImport,
  formatBytes,
  getArchiveImport,
  isArchiveImportActive,
  listArchiveImports,
  startArchiveImport,
  stepPercent,
  uploadArchive,
  type ArchiveImportStatus,
  type ArchiveImportView,
} from '@/api/archives'
import { hasOrgRole } from '@/api/organizations'
import SettingsSection from '@/components/settings/SettingsSection.vue'
import UiPageState from '@/components/UiPageState.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { useOrgScope } from '@/composables/useSettingsScope'
import { useToast } from '@/composables/useToast'
import { projectDashboardPath } from '@/router/paths'
import { ApiError, ConflictError } from '@/utils/api'

/**
 * Turns an Aictiq archive (a project or organization export) into new projects here:
 * upload the ZIP, choose a key for each project in it, then watch the background job.
 *
 * Nothing is merged into existing projects. A failed import removes the projects it had
 * created, so the result is all or nothing.
 */
const org = useOrgScope()
const toast = useToast()

const slug = computed(() => org.slug.value)
const mayImport = computed(() => hasOrgRole(org.record.value?.role, 'admin'))

type Step = 'upload' | 'preview' | 'job'
const step = ref<Step>('upload')

/** The upload being previewed, or the job being watched. */
const current = ref<ArchiveImportView | null>(null)
const fieldErrors = ref<Record<string, string[]>>({})
const busy = ref(false)

// ── Upload ──────────────────────────────────────────────────────────────────────────
const file = ref<File | null>(null)
const fileInput = ref<HTMLInputElement | null>(null)

function onFileChange(event: Event) {
  const input = event.target as HTMLInputElement
  file.value = input.files?.[0] ?? null
  fieldErrors.value = {}
}

async function upload() {
  if (!file.value) return
  busy.value = true
  fieldErrors.value = {}
  try {
    showPreview(await uploadArchive(slug.value, file.value))
    file.value = null
  } catch (error) {
    report(error)
  } finally {
    busy.value = false
  }
}

/** Field errors inline; anything else as a toast. */
function report(error: unknown) {
  if (error instanceof ApiError && Object.keys(error.fieldErrors).length > 0) {
    fieldErrors.value = error.fieldErrors
  } else {
    toast.error(error)
  }
}

// ── Preview ─────────────────────────────────────────────────────────────────────────
const keys = ref<Record<string, string>>({})

function showPreview(uploaded: ArchiveImportView) {
  stopPolling()
  current.value = uploaded
  keys.value = Object.fromEntries(
    uploaded.projects.map((project) => [project.sourceKey, project.suggestedKey]),
  )
  fieldErrors.value = {}
  step.value = 'preview'
  remember(uploaded)
}

function keyErrors(sourceKey: string): string[] {
  return fieldErrors.value[`keys.${sourceKey}`] ?? []
}

/** A key the archive says is taken and that the user has not changed away from. */
function stillTaken(sourceKey: string) {
  const project = current.value?.projects.find((entry) => entry.sourceKey === sourceKey)
  return Boolean(project?.keyTaken && keys.value[sourceKey]?.trim().toUpperCase() === sourceKey)
}

const duplicateKeys = computed(() => {
  const seen = new Map<string, number>()
  for (const key of Object.values(keys.value)) {
    const normalised = key.trim().toUpperCase()
    seen.set(normalised, (seen.get(normalised) ?? 0) + 1)
  }
  return new Set([...seen].filter(([, count]) => count > 1).map(([key]) => key))
})

const canStart = computed(() => {
  const preview = current.value
  if (!preview || !preview.projects.length) return false
  return preview.projects.every((project) => {
    const key = keys.value[project.sourceKey]?.trim() ?? ''
    return (
      key !== '' && !stillTaken(project.sourceKey) && !duplicateKeys.value.has(key.toUpperCase())
    )
  })
})

/** Errors the API returned that are not about one project's key. */
const generalErrors = computed(() =>
  Object.entries(fieldErrors.value)
    .filter(([field]) => !field.startsWith('keys.'))
    .flatMap(([, messages]) => messages),
)

async function start() {
  const preview = current.value
  if (!preview) return
  busy.value = true
  fieldErrors.value = {}
  try {
    const body = Object.fromEntries(
      Object.entries(keys.value).map(([source, target]) => [source, target.trim().toUpperCase()]),
    )
    showJob(await startArchiveImport(slug.value, preview.id, body))
  } catch (error) {
    if (error instanceof ConflictError) {
      toast.error(error)
      await loadHistory()
    } else {
      report(error)
    }
  } finally {
    busy.value = false
  }
}

async function cancel() {
  const preview = current.value
  if (!preview) return
  busy.value = true
  try {
    await deleteArchiveImport(slug.value, preview.id)
    history.value = history.value.filter((entry) => entry.id !== preview.id)
    startOver()
  } catch (error) {
    toast.error(error)
  } finally {
    busy.value = false
  }
}

function startOver() {
  stopPolling()
  current.value = null
  file.value = null
  keys.value = {}
  fieldErrors.value = {}
  if (fileInput.value) fileInput.value.value = ''
  step.value = 'upload'
}

// ── Progress and result ─────────────────────────────────────────────────────────────
const history = ref<ArchiveImportView[]>([])
const loadingHistory = ref(true)
let timer: ReturnType<typeof setTimeout> | null = null

function stopPolling() {
  if (timer) clearTimeout(timer)
  timer = null
}

function remember(entry: ArchiveImportView) {
  history.value = [entry, ...history.value.filter((other) => other.id !== entry.id)]
}

function showJob(next: ArchiveImportView) {
  current.value = next
  step.value = 'job'
  remember(next)
  stopPolling()
  if (isArchiveImportActive(next)) timer = setTimeout(poll, 2000)
}

async function poll() {
  const watched = current.value
  if (!watched) return
  try {
    showJob(await getArchiveImport(slug.value, watched.id))
  } catch (error) {
    // One missed poll is not a failed import; try again on the next tick.
    if (error instanceof ApiError && error.status === 404) stopPolling()
    else timer = setTimeout(poll, 4000)
  }
}

function view(entry: ArchiveImportView) {
  if (entry.status === 'uploaded') showPreview(entry)
  else showJob(entry)
}

async function loadHistory() {
  if (!mayImport.value) {
    history.value = []
    loadingHistory.value = false
    return
  }
  loadingHistory.value = true
  try {
    history.value = await listArchiveImports(slug.value)
    const running = history.value.find(isArchiveImportActive)
    if (running) showJob(running)
  } catch (error) {
    history.value = []
    toast.error(error)
  } finally {
    loadingHistory.value = false
  }
}

const createdProjects = computed(
  () => current.value?.projects.filter((project) => project.created && project.targetKey) ?? [],
)

const statusLabels: Record<ArchiveImportStatus, string> = {
  uploaded: 'Uploaded, not started',
  pending: 'Queued',
  running: 'Importing',
  completed: 'Finished',
  failed: 'Failed',
}

function statusLabel(status: ArchiveImportStatus) {
  return statusLabels[status]
}

function formatDate(value: string | null) {
  return value ? new Date(value).toLocaleString() : ''
}

function scopeLabel(entry: ArchiveImportView) {
  return entry.scope === 'organization' ? 'Organization archive' : 'Project archive'
}

watch(slug, loadHistory, { immediate: true })
onBeforeUnmount(stopPolling)
</script>

<template>
  <div class="grid gap-8">
    <SettingsSection
      wide
      title="Import from Aictiq archive"
      description="Create new projects from a ZIP archive exported by Aictiq, with their items, comments, attachments and wiki pages. Existing projects are never changed."
    >
      <p
        v-if="!mayImport"
        class="border-border text-muted-foreground rounded-lg border border-dashed p-4 text-sm"
        data-testid="archive-import-disabled"
      >
        Only organization owners and admins can import archives.
      </p>

      <template v-else>
        <ol class="text-muted-foreground mb-5 flex flex-wrap gap-4 text-xs" aria-label="Steps">
          <li
            v-for="(label, key) in {
              upload: '1. Upload',
              preview: '2. Choose keys',
              job: '3. Import',
            }"
            :key="key"
            :class="step === key && 'text-foreground font-medium'"
            :aria-current="step === key ? 'step' : undefined"
          >
            {{ label }}
          </li>
        </ol>

        <!-- 1. Upload -->
        <form v-if="step === 'upload'" class="grid max-w-md gap-4" @submit.prevent="upload">
          <div class="grid gap-1.5">
            <label for="archive-file" class="text-sm font-medium">Archive file (.zip)</label>
            <input
              id="archive-file"
              ref="fileInput"
              type="file"
              accept=".zip,application/zip,application/x-zip-compressed"
              class="text-sm"
              :aria-invalid="!!fieldErrors.file"
              @change="onFileChange"
            />
            <p
              v-for="message in fieldErrors.file"
              :key="message"
              class="text-destructive text-xs"
              role="alert"
            >
              {{ message }}
            </p>
          </div>
          <div class="flex items-center gap-3">
            <Button type="submit" :disabled="busy || !file">
              <Loader2 v-if="busy" class="size-4 animate-spin" aria-hidden="true" />
              Upload
            </Button>
            <span v-if="busy" class="text-muted-foreground text-xs">
              Uploading and checking the archive...
            </span>
          </div>
        </form>

        <!-- 2. Preview and keys -->
        <div
          v-else-if="step === 'preview' && current"
          class="grid gap-5"
          data-testid="archive-preview"
        >
          <dl class="grid grid-cols-2 gap-3 text-sm sm:grid-cols-4">
            <div>
              <dt class="text-muted-foreground text-xs">Archive</dt>
              <dd>{{ scopeLabel(current) }}</dd>
            </div>
            <div>
              <dt class="text-muted-foreground text-xs">Exported</dt>
              <dd>{{ formatDate(current.exportedAt) || 'Unknown' }}</dd>
            </div>
            <div>
              <dt class="text-muted-foreground text-xs">From organization</dt>
              <dd>{{ current.sourceOrganization ?? 'Unknown' }}</dd>
            </div>
            <div>
              <dt class="text-muted-foreground text-xs">File</dt>
              <dd class="truncate">
                {{ current.fileName }}
                <span class="text-muted-foreground text-xs">
                  ({{ formatBytes(current.sizeBytes) }})
                </span>
              </dd>
            </div>
          </dl>

          <p class="text-muted-foreground text-xs">
            Each project is created as a new project here. Pick the key it will use; keys must be
            unique in this organization.
          </p>

          <table class="w-full text-sm">
            <thead class="text-muted-foreground text-left text-xs">
              <tr>
                <th class="py-1 pr-3 font-normal">Key in archive</th>
                <th class="py-1 pr-3 font-normal">Name</th>
                <th class="py-1 pr-3 text-right font-normal">Items</th>
                <th class="py-1 pr-3 text-right font-normal">Attachments</th>
                <th class="py-1 pr-3 text-right font-normal">Wiki pages</th>
                <th class="py-1 font-normal">New key</th>
              </tr>
            </thead>
            <tbody>
              <tr
                v-for="project in current.projects"
                :key="project.sourceKey"
                class="align-top"
                :data-testid="`archive-project-${project.sourceKey}`"
              >
                <td class="py-1.5 pr-3 font-mono text-xs">{{ project.sourceKey }}</td>
                <td class="py-1.5 pr-3">{{ project.name }}</td>
                <td class="py-1.5 pr-3 text-right font-mono text-xs">{{ project.items }}</td>
                <td class="py-1.5 pr-3 text-right font-mono text-xs">
                  {{ project.attachments }}
                </td>
                <td class="py-1.5 pr-3 text-right font-mono text-xs">{{ project.wikiPages }}</td>
                <td class="py-1.5">
                  <Input
                    v-model="keys[project.sourceKey]"
                    class="h-8 w-32 font-mono uppercase"
                    :aria-label="`New key for ${project.sourceKey}`"
                    :aria-invalid="
                      keyErrors(project.sourceKey).length > 0 || stillTaken(project.sourceKey)
                    "
                  />
                  <p
                    v-if="project.keyTaken"
                    class="mt-1 text-xs"
                    :class="
                      stillTaken(project.sourceKey) ? 'text-destructive' : 'text-muted-foreground'
                    "
                  >
                    {{ project.sourceKey }} is already used here.
                    <template v-if="stillTaken(project.sourceKey)">Pick a different key.</template>
                  </p>
                  <p
                    v-if="duplicateKeys.has((keys[project.sourceKey] ?? '').trim().toUpperCase())"
                    class="text-destructive mt-1 text-xs"
                  >
                    Another project in this archive uses the same key.
                  </p>
                  <p
                    v-for="message in keyErrors(project.sourceKey)"
                    :key="message"
                    class="text-destructive mt-1 text-xs"
                    role="alert"
                  >
                    {{ message }}
                  </p>
                </td>
              </tr>
            </tbody>
          </table>

          <p
            v-for="message in generalErrors"
            :key="message"
            class="text-destructive text-xs"
            role="alert"
          >
            {{ message }}
          </p>

          <div class="flex gap-2">
            <Button :disabled="busy || !canStart" @click="start">
              <Loader2 v-if="busy" class="size-4 animate-spin" aria-hidden="true" />
              Start import
            </Button>
            <Button variant="ghost" :disabled="busy" @click="cancel">Cancel</Button>
          </div>
        </div>

        <!-- 3. Progress and result -->
        <div
          v-else-if="step === 'job' && current"
          class="grid max-w-2xl gap-4"
          data-testid="archive-job"
        >
          <div>
            <div class="flex items-baseline justify-between text-sm">
              <span>
                <span class="font-medium">{{ statusLabel(current.status) }}</span>
                {{ current.fileName }}
              </span>
              <span class="text-muted-foreground font-mono text-xs">
                {{ current.processedSteps }} / {{ current.totalSteps }}
              </span>
            </div>
            <div
              class="bg-muted mt-2 h-2 overflow-hidden rounded-full"
              role="progressbar"
              :aria-valuenow="stepPercent(current)"
              aria-valuemin="0"
              aria-valuemax="100"
              aria-label="Import progress"
            >
              <div
                class="h-full rounded-full transition-[width]"
                :class="current.status === 'failed' ? 'bg-destructive' : 'bg-primary'"
                :style="{ width: `${stepPercent(current)}%` }"
              />
            </div>
          </div>

          <div
            v-if="current.status === 'failed'"
            class="border-destructive/30 rounded-lg border p-3 text-sm"
            role="alert"
            data-testid="archive-import-failed"
          >
            <p class="text-destructive font-medium">The import failed.</p>
            <p v-if="current.error" class="mt-1">{{ current.error }}</p>
            <p class="text-muted-foreground mt-1 text-xs">
              Nothing was kept: the projects it had started to create were removed.
            </p>
          </div>

          <section v-if="current.status === 'completed'" data-testid="archive-created">
            <h3 class="text-sm font-medium">
              {{ createdProjects.length }}
              {{ createdProjects.length === 1 ? 'project' : 'projects' }} created
            </h3>
            <ul
              v-if="createdProjects.length"
              class="border-border divide-border mt-2 divide-y rounded-lg border text-sm"
            >
              <li
                v-for="project in createdProjects"
                :key="project.sourceKey"
                class="flex items-center gap-3 px-3 py-2"
              >
                <RouterLink
                  :to="projectDashboardPath(slug, project.targetKey!)"
                  class="text-primary font-mono text-xs hover:underline"
                >
                  {{ project.targetKey }}
                </RouterLink>
                <span class="min-w-0 flex-1 truncate">{{ project.name }}</span>
                <span class="text-muted-foreground text-xs">
                  {{ project.items }} items · from {{ project.sourceKey }}
                </span>
              </li>
            </ul>
          </section>

          <section v-if="current.failures.length" data-testid="archive-failures">
            <h3 class="text-sm font-medium">
              {{ current.failures.length }}
              {{ current.failures.length === 1 ? 'problem' : 'problems' }}
            </h3>
            <ul class="border-border divide-border mt-2 divide-y rounded-lg border text-sm">
              <li
                v-for="(failure, index) in current.failures"
                :key="index"
                class="flex gap-3 px-3 py-2"
              >
                <span class="w-20 shrink-0 font-mono text-xs">{{ failure.project ?? '-' }}</span>
                <span class="text-muted-foreground w-24 shrink-0 text-xs">{{ failure.kind }}</span>
                <span class="min-w-0">{{ failure.reason }}</span>
              </li>
            </ul>
          </section>
          <p v-else-if="current.status === 'completed'" class="text-muted-foreground text-sm">
            Nothing failed.
          </p>

          <div v-if="!isArchiveImportActive(current)">
            <Button variant="secondary" size="sm" @click="startOver">Import another archive</Button>
          </div>
        </div>
      </template>
    </SettingsSection>

    <SettingsSection v-if="mayImport" title="Recent imports">
      <UiPageState v-if="loadingHistory" state="loading" />
      <ul
        v-else-if="history.length"
        class="border-border divide-border divide-y rounded-lg border text-sm"
      >
        <li v-for="entry in history" :key="entry.id" class="flex items-center gap-3 px-3 py-2">
          <span class="min-w-0 flex-1 truncate">
            {{ entry.fileName }}
            <span class="text-muted-foreground text-xs">· {{ formatDate(entry.createdAt) }}</span>
          </span>
          <span class="text-muted-foreground text-xs">
            {{ statusLabel(entry.status) }} · {{ entry.projects.length }}
            {{ entry.projects.length === 1 ? 'project' : 'projects' }}
          </span>
          <Button size="xs" variant="ghost" @click="view(entry)">View</Button>
        </li>
      </ul>
      <p v-else class="text-muted-foreground text-sm">No archives imported yet.</p>
    </SettingsSection>
  </div>
</template>
