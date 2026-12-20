<script setup lang="ts">
import { computed, ref } from 'vue'
import { Plus, Trash2 } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'

import {
  createRetroTemplate,
  deleteRetroTemplate,
  listTeamRetroTemplates,
  retroTemplatesKey,
  updateRetroTemplate,
  type RetroTemplate,
} from '@/api/retroTemplates'
import DeleteConfirmDialog from '@/components/common/DeleteConfirmDialog.vue'
import { Button } from '@/components/ui/button'
import { useToast } from '@/composables/useToast'
import {
  RETRO_COLUMN_NAME_MAX,
  RETRO_MAX_COLUMNS,
  RETRO_MIN_COLUMNS,
  retroTemplateProblem,
} from '@/lib/retro'
import { ApiError, ConflictError } from '@/utils/api'

/**
 * The team's and the project's own retro templates, beside the built-in ones: a project admin
 * or the team's lead saves, renames, changes and deletes the team's, a project admin the
 * project's. Which of them the viewer may touch is the API's answer (`canManage`), never this
 * page's guess. A retro copies a template when it starts, so a change here reaches no retro.
 */
const props = defineProps<{ slug: string; projectKey: string; teamId: string }>()
const client = useQueryClient()
const toast = useToast()

const query = useQuery({
  queryKey: computed(() => retroTemplatesKey(props.slug, props.teamId)),
  queryFn: () => listTeamRetroTemplates(props.slug, props.teamId),
})
const saved = computed(() => (query.data.value?.templates ?? []).filter((t) => t.id !== null))
const teamTemplates = computed(() => saved.value.filter((t) => t.scope === 'team'))
const projectTemplates = computed(() => saved.value.filter((t) => t.scope === 'project'))
const canCreate = computed(
  () =>
    query.data.value?.canCreateTeamTemplate === true ||
    query.data.value?.canCreateProjectTemplate === true,
)

interface Form {
  name: string
  columns: { key: number; name: string }[]
  votesPerPerson: number
  maxVotesPerTarget: number
  wholeProject: boolean
}
let nextKey = 0
const editing = ref<RetroTemplate | null>(null)
const form = ref<Form | null>(null)
const busy = ref(false)
const fieldErrors = ref<Record<string, string[]>>({})
// The form's own complaint waits for the first edit, so a fresh form does not open on an error.
const touched = ref(false)

const problem = computed(() =>
  form.value
    ? retroTemplateProblem({
        name: form.value.name,
        columns: form.value.columns.map((c) => c.name),
        votesPerPerson: form.value.votesPerPerson,
        maxVotesPerTarget: form.value.maxVotesPerTarget,
      })
    : null,
)

function open(template: RetroTemplate | null) {
  editing.value = template
  fieldErrors.value = {}
  touched.value = false
  const columns = template?.columns ?? ['', '']
  form.value = {
    name: template?.name ?? '',
    columns: columns.map((name) => ({ key: nextKey++, name })),
    votesPerPerson: template?.votesPerPerson ?? 5,
    maxVotesPerTarget: template?.maxVotesPerTarget ?? 3,
    // The team's by default; a project admin ticks the box to share it with every team.
    wholeProject: query.data.value?.canCreateTeamTemplate !== true,
  }
}
const close = () => {
  editing.value = null
  form.value = null
}

const refresh = () => client.invalidateQueries({ queryKey: retroTemplatesKey(props.slug) })

async function save() {
  if (!form.value || problem.value || busy.value) return
  busy.value = true
  fieldErrors.value = {}
  const fields = {
    name: form.value.name.trim(),
    columns: form.value.columns.map((c) => c.name.trim()),
    votesPerPerson: form.value.votesPerPerson,
    maxVotesPerTarget: form.value.maxVotesPerTarget,
  }
  try {
    const result = editing.value
      ? await updateRetroTemplate(props.slug, editing.value.id!, fields, editing.value.version!)
      : await createRetroTemplate(
          props.slug,
          props.projectKey,
          form.value.wholeProject ? null : props.teamId,
          fields,
        )
    toast.saved(`${result.name} saved.`)
    close()
  } catch (error) {
    if (error instanceof ApiError && Object.keys(error.fieldErrors).length > 0)
      fieldErrors.value = error.fieldErrors
    else if (
      error instanceof ConflictError &&
      error.problem?.type?.endsWith('/conflict') &&
      editing.value
    ) {
      // Someone else changed it first: show theirs rather than writing over it.
      toast.warning('Someone else changed this template first.', 'Its saved version is shown now.')
      close()
    } else toast.saveFailed(error, 'The template could not be saved.')
  } finally {
    busy.value = false
    await refresh()
  }
}

/** The template whose deletion is being confirmed; null while nothing is. */
const deleting = ref<RetroTemplate | null>(null)

async function remove() {
  const template = deleting.value
  if (!template || busy.value) return
  busy.value = true
  try {
    await deleteRetroTemplate(props.slug, template.id!, template.version!)
    toast.saved(`${template.name} deleted.`)
    if (editing.value?.id === template.id) close()
  } catch (error) {
    toast.error(error, 'The template could not be deleted.')
  } finally {
    deleting.value = null
    busy.value = false
    await refresh()
  }
}

function addColumn() {
  if (form.value && form.value.columns.length < RETRO_MAX_COLUMNS)
    form.value.columns.push({ key: nextKey++, name: '' })
}
function removeColumn(index: number) {
  if (form.value && form.value.columns.length > RETRO_MIN_COLUMNS)
    form.value.columns.splice(index, 1)
}
const errorsFor = (field: string) => fieldErrors.value[field] ?? []
</script>

<template>
  <section class="space-y-5 py-6" data-testid="retro-templates-panel">
    <div>
      <h2 class="text-sm font-medium">Retro templates</h2>
      <p class="text-muted-foreground mt-1 text-xs">
        Columns and vote limits this team starts its retros from, listed next to the built-in ones.
        A retro keeps its own copy, so changing a template changes no retro.
      </p>
    </div>

    <p v-if="query.isPending.value" class="text-muted-foreground text-sm">Loading templates…</p>
    <p v-else-if="query.isError.value" class="text-destructive text-sm">
      The templates could not be loaded.
    </p>
    <template v-else>
      <div
        v-for="group in [
          { title: 'This team', templates: teamTemplates },
          { title: 'This project', templates: projectTemplates },
        ]"
        :key="group.title"
        class="space-y-2"
      >
        <h3 class="text-muted-foreground text-xs font-medium">{{ group.title }}</h3>
        <p v-if="group.templates.length === 0" class="text-muted-foreground text-xs">
          None saved yet.
        </p>
        <article
          v-for="template in group.templates"
          :key="template.id!"
          class="border-border flex items-start justify-between gap-3 rounded-lg border p-3"
          data-testid="retro-template"
        >
          <div class="min-w-0">
            <p class="truncate text-sm font-medium">{{ template.name }}</p>
            <p class="text-muted-foreground mt-0.5 text-xs">
              {{ template.columns.join(' · ') }} · {{ template.votesPerPerson }} votes, at most
              {{ template.maxVotesPerTarget }} on one card
            </p>
          </div>
          <div v-if="template.canManage" class="flex shrink-0 gap-1">
            <Button size="sm" variant="ghost" :disabled="busy" @click="open(template)">Edit</Button
            ><Button
              size="sm"
              variant="ghost"
              :disabled="busy"
              :aria-label="`Delete ${template.name}`"
              @click="deleting = template"
              >Delete</Button
            >
          </div>
        </article>
      </div>

      <form
        v-if="form"
        class="border-border grid max-w-xl gap-3 rounded-lg border p-3"
        aria-labelledby="retro-template-form-title"
        @submit.prevent="save"
        @input="touched = true"
      >
        <h3 id="retro-template-form-title" class="text-sm font-medium">
          {{ editing ? `Edit ${editing.name}` : 'New retro template' }}
        </h3>
        <div class="grid gap-1">
          <label for="retro-template-name" class="text-xs font-medium">Name</label>
          <input
            id="retro-template-name"
            v-model="form.name"
            class="border-input bg-background h-8 rounded border px-2 text-sm"
            maxlength="80"
          />
          <p v-for="m in errorsFor('name')" :key="m" class="text-destructive text-xs">{{ m }}</p>
        </div>
        <fieldset class="grid gap-2">
          <legend class="mb-1 text-xs font-medium">Columns</legend>
          <div v-for="(column, index) in form.columns" :key="column.key" class="flex gap-2">
            <input
              v-model="column.name"
              class="border-input bg-background h-8 min-w-0 flex-1 rounded border px-2 text-sm"
              :aria-label="`Column ${index + 1} name`"
              :maxlength="RETRO_COLUMN_NAME_MAX"
              placeholder="Column name"
            />
            <button
              type="button"
              class="text-muted-foreground hover:text-foreground rounded p-1.5 disabled:opacity-40"
              :aria-label="`Remove column ${index + 1}`"
              :disabled="form.columns.length <= RETRO_MIN_COLUMNS"
              @click="removeColumn(index)"
            >
              <Trash2 class="size-4" />
            </button>
          </div>
          <button
            type="button"
            class="text-muted-foreground hover:text-foreground inline-flex w-fit items-center gap-1 text-sm disabled:opacity-40"
            :disabled="form.columns.length >= RETRO_MAX_COLUMNS"
            @click="addColumn"
          >
            <Plus class="size-4" /> Add column
          </button>
          <p v-for="m in errorsFor('columns')" :key="m" class="text-destructive text-xs">{{ m }}</p>
        </fieldset>
        <div class="flex flex-wrap gap-4">
          <label class="grid gap-1 text-xs font-medium">
            Votes per person
            <input
              v-model.number="form.votesPerPerson"
              type="number"
              min="1"
              max="20"
              class="border-input bg-background h-8 w-24 rounded border px-2 text-sm font-normal"
            />
          </label>
          <label class="grid gap-1 text-xs font-medium">
            Most on one card or group
            <input
              v-model.number="form.maxVotesPerTarget"
              type="number"
              min="1"
              :max="form.votesPerPerson"
              class="border-input bg-background h-8 w-24 rounded border px-2 text-sm font-normal"
            />
          </label>
        </div>
        <label
          v-if="
            !editing &&
            query.data.value?.canCreateProjectTemplate &&
            query.data.value?.canCreateTeamTemplate
          "
          class="flex items-center gap-2 text-xs"
        >
          <input v-model="form.wholeProject" type="checkbox" />
          For every team of the project
        </label>
        <p v-if="problem && touched" class="text-destructive text-xs" role="alert">{{ problem }}</p>
        <div class="flex gap-2">
          <Button type="submit" size="sm" :disabled="busy || problem !== null">{{
            busy ? 'Saving…' : 'Save template'
          }}</Button><Button type="button" size="sm" variant="ghost" @click="close">Cancel</Button>
        </div>
      </form>
      <Button v-else-if="canCreate" variant="outline" size="sm" @click="open(null)">
        New retro template
      </Button>
      <p v-else class="text-muted-foreground text-xs">
        Only a project admin or this team's lead can save retro templates.
      </p>
    </template>
    <DeleteConfirmDialog
      v-if="deleting"
      :open="true"
      :name="deleting.name"
      summary="Deleting removes this template. Retros started from it keep their columns."
      :consequences="[`Nobody can start a retro from ${deleting.name} any more.`]"
      confirm-label="Delete template"
      :pending="busy"
      @update:open="(value) => !value && !busy && (deleting = null)"
      @confirm="remove"
    />
  </section>
</template>
