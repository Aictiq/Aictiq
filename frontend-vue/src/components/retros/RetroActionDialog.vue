<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/vue-query'

import { listProjectItems } from '@/api/items'
import { listProjectMembers } from '@/api/projects'
import { addRetroAction, retroActionsKey, retrosKey, type RetroBoard } from '@/api/retros'
import ItemTypeIcon from '@/components/common/ItemTypeIcon.vue'
import UserSelect, { type UserOption } from '@/components/common/UserSelect.vue'
import { useToast } from '@/composables/useToast'
import { ValidationError } from '@/utils/api'
import {
  RETRO_ACTION_TITLE_MAX,
  retroActionProblem,
  retroActionTitle,
  retroGroupTitle,
  type RetroRankedEntry,
} from '@/lib/retro'

/**
 * Turns a card or a group from the Discuss list into an action: a new item of the team, a
 * story in its backlog by default. The facilitator gives it a title (the text to start with),
 * an owner, a due date, and can put it straight into the team's next planned sprint. A task
 * needs the story or bug it belongs to, and follows that one's sprint.
 */
const props = defineProps<{
  slug: string
  projectKey: string
  retro: RetroBoard
  source: RetroRankedEntry | null
}>()
const open = defineModel<boolean>('open', { required: true })
const client = useQueryClient()
const toast = useToast()

const title = ref('')
const type = ref<'story' | 'task'>('story')
const parentKey = ref<string | null>(null)
const parentSearch = ref('')
const assigneeId = ref<string | null>(null)
const dueDate = ref('')
const nextSprint = ref(false)
const saving = ref(false)
/** The server's reasons, field by field, from the last attempt. */
const refusals = ref<string[]>([])

watch(open, (isOpen) => {
  if (!isOpen || !props.source) return
  title.value = retroActionTitle(props.source)
  type.value = 'story'
  parentKey.value = null
  parentSearch.value = ''
  assigneeId.value = null
  dueDate.value = ''
  nextSprint.value = false
  refusals.value = []
})
// A task goes where its parent goes, so it is never planned on its own.
watch(type, (value) => {
  if (value === 'task') nextSprint.value = false
  else parentKey.value = null
})

const sourceLabel = computed(() => {
  const source = props.source
  if (!source) return ''
  return source.kind === 'group' ? `Group: ${retroGroupTitle(source.group)}` : source.card.text
})

// The same key the facilitator dialog and the sprint page use for the roster.
const members = useQuery({
  queryKey: computed(() => ['project-members', props.slug, props.projectKey]),
  enabled: open,
  queryFn: () => listProjectMembers(props.slug, props.projectKey),
})
const owners = computed<UserOption[]>(() =>
  (members.data.value ?? []).map((member) => ({
    userId: member.userId,
    displayName: member.displayName,
    email: member.email,
    avatarKey: member.avatarKey,
    isAgent: member.isAgent,
  })),
)

let searchTimer: ReturnType<typeof setTimeout> | undefined
const parentQuery = ref('')
watch(parentSearch, (value) => {
  clearTimeout(searchTimer)
  searchTimer = setTimeout(() => (parentQuery.value = value.trim()), 200)
})
// A task's parent is a story or a bug of the project; the filter takes one type at a time.
const PARENTS_PER_TYPE = 10
const parents = useQuery({
  queryKey: computed(() => [
    props.slug,
    props.projectKey,
    'retro-action-parents',
    parentQuery.value,
  ]),
  enabled: computed(() => open.value && type.value === 'task'),
  placeholderData: keepPreviousData,
  // Open stories and bugs only (a task under a finished item is lost work), and as many of
  // each so one kind never crowds the other out.
  queryFn: async () => {
    const pages = await Promise.all(
      (['story', 'bug'] as const).map((itemType) =>
        listProjectItems(props.slug, props.projectKey, {
          filter: `type:${itemType} state:proposed,active,resolved`,
          q: parentQuery.value || undefined,
        }),
      ),
    )
    return pages.flatMap((page) => page.items.slice(0, PARENTS_PER_TYPE))
  },
})

const problem = computed(() =>
  retroActionProblem({ title: title.value, type: type.value, parentKey: parentKey.value }),
)

async function save() {
  const source = props.source
  if (!source || problem.value) return
  saving.value = true
  refusals.value = []
  try {
    const action = await addRetroAction(props.slug, props.retro.id, {
      ...(source.kind === 'group' ? { groupId: source.group.id } : { cardId: source.card.id }),
      title: title.value.trim(),
      type: type.value,
      parentKey: type.value === 'task' ? (parentKey.value ?? undefined) : undefined,
      assigneeId: assigneeId.value ?? undefined,
      dueDate: dueDate.value || undefined,
      sprint: nextSprint.value ? 'next' : undefined,
    })
    toast.success(`${action.itemKey} created.`)
    open.value = false
    void client.invalidateQueries({ queryKey: retroActionsKey(props.slug, props.retro.id) })
    void client.invalidateQueries({ queryKey: retrosKey(props.slug, props.retro.teamId) })
  } catch (error) {
    // A refused field (no planned sprint, an owner who cannot see the project) is said here.
    if (error instanceof ValidationError) refusals.value = Object.values(error.fieldErrors).flat()
    else toast.error(error, 'The action could not be created.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <div
    v-if="open && source"
    class="bg-background/80 fixed inset-0 z-50 grid place-items-center overflow-y-auto p-4"
    @keydown.esc="open = false"
  >
    <form
      class="bg-background border-border w-full max-w-lg rounded-lg border p-5 shadow-xl"
      aria-labelledby="retro-action-title"
      data-testid="retro-action-dialog"
      @submit.prevent="save"
    >
      <h2 id="retro-action-title" class="font-semibold">New action</h2>
      <p
        class="text-muted-foreground mt-1 line-clamp-3 text-sm break-words whitespace-pre-wrap"
        data-testid="retro-action-source"
      >
        {{ sourceLabel }}
      </p>

      <label class="mt-4 block text-sm font-medium" for="retro-action-title-input">Title</label>
      <input
        id="retro-action-title-input"
        v-model="title"
        class="border-input bg-background mt-1 h-9 w-full rounded border px-2 text-sm"
        :maxlength="RETRO_ACTION_TITLE_MAX"
        required
        data-testid="retro-action-title"
      />

      <fieldset class="mt-4">
        <legend class="text-sm font-medium">Type</legend>
        <div class="mt-1 flex gap-4 text-sm">
          <label class="inline-flex items-center gap-1.5">
            <input v-model="type" type="radio" value="story" data-testid="retro-action-story" />
            Story
          </label>
          <label class="inline-flex items-center gap-1.5">
            <input v-model="type" type="radio" value="task" data-testid="retro-action-task" />
            Task under a story or bug
          </label>
        </div>
      </fieldset>

      <div v-if="type === 'task'" class="mt-3" data-testid="retro-action-parent">
        <input
          v-model="parentSearch"
          class="border-input bg-background h-9 w-full rounded border px-2 text-sm"
          placeholder="Search stories and bugs by key or title"
          aria-label="Search for the parent"
        />
        <ul class="mt-1 max-h-44 overflow-y-auto rounded border" role="listbox" aria-label="Parent">
          <li v-if="!parents.data.value?.length" class="text-muted-foreground px-2 py-1.5 text-sm">
            {{ parents.isFetching.value ? 'Searching…' : 'No stories or bugs match.' }}
          </li>
          <li v-for="item in parents.data.value ?? []" :key="item.id">
            <button
              type="button"
              role="option"
              :aria-selected="parentKey === item.key"
              class="hover:bg-accent aria-selected:bg-accent flex w-full min-w-0 items-center gap-2 px-2 py-1.5 text-left text-sm"
              @click="parentKey = item.key"
            >
              <ItemTypeIcon :type="item.type" />
              <span class="text-muted-foreground font-mono text-xs">{{ item.key }}</span>
              <span class="truncate">{{ item.title }}</span>
            </button>
          </li>
        </ul>
      </div>

      <!-- A heading of its own: the picker shows only the person once someone is chosen. -->
      <p class="mt-4 text-sm font-medium" aria-hidden="true">Owner (optional)</p>
      <UserSelect
        class="mt-1 w-full"
        :model-value="assigneeId"
        :options="owners"
        :loading="members.isPending.value"
        label="Owner"
        placeholder="Nobody yet"
        search-placeholder="Search project members…"
        @update:model-value="(value) => (assigneeId = value as string | null)"
      />

      <label class="mt-4 block text-sm font-medium" for="retro-action-due"
        >Due date (optional)</label
      >
      <input
        id="retro-action-due"
        v-model="dueDate"
        type="date"
        class="border-input bg-background mt-1 h-9 rounded border px-2 text-sm"
        data-testid="retro-action-due"
      />

      <label class="mt-4 flex items-start gap-2 text-sm">
        <input
          v-model="nextSprint"
          type="checkbox"
          class="mt-0.5"
          :disabled="type === 'task'"
          data-testid="retro-action-next-sprint"
        />
        <span>
          Add to the next sprint
          <span class="text-muted-foreground block text-xs">{{
            type === 'task'
              ? 'A task follows its parent into a sprint.'
              : "The team's earliest planned sprint. Otherwise it goes to the backlog."
          }}</span>
        </span>
      </label>

      <p v-if="problem && title.trim()" class="text-muted-foreground mt-3 text-xs" role="status">
        {{ problem }}
      </p>
      <ul
        v-if="refusals.length"
        class="text-destructive mt-3 space-y-0.5 text-sm"
        role="alert"
        data-testid="retro-action-errors"
      >
        <li v-for="reason in refusals" :key="reason">{{ reason }}</li>
      </ul>
      <div class="mt-5 flex justify-end gap-2">
        <button
          type="button"
          class="border-input rounded border px-3 py-2 text-sm"
          @click="open = false"
        >
          Cancel</button
        ><button
          class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm disabled:opacity-60"
          :disabled="saving || !!problem"
          data-testid="retro-action-save"
        >
          {{ saving ? 'Creating…' : 'Create action' }}
        </button>
      </div>
    </form>
  </div>
</template>
