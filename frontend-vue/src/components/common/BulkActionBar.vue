<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import type { WorkItem, WorkItemPriority } from '@/api/items'
import { listProjectMembers } from '@/api/projects'
import { listSprints } from '@/api/sprints'
import { listTeams } from '@/api/teams'
import type { BulkItemSet } from '@/api/templates'
import { listWorkflows } from '@/api/workflows'
import { Button } from '@/components/ui/button'
import { priorityOptions } from '@/lib/inline-edits'

/**
 * The bar over a list while rows are selected: pick any of state, assignee, priority, team
 * and sprint, then Apply sets them on every selected item in one request. A select left on
 * its first option leaves that field alone. The options come from the same queries the row
 * pickers and the item detail use, so they share one fetch.
 *
 * The sprint list is the open sprints of one team: the team picked here, else `teamId` (the
 * backlog's team), else the team every selected item shares. Without one only "Backlog (no
 * sprint)" is offered, because the server only plans an item into its own team's sprint.
 */
const props = withDefaults(
  defineProps<{
    slug: string
    projectKey: string
    items: WorkItem[]
    apply: (set: BulkItemSet) => Promise<unknown>
    teamId?: string | null
    disabled?: boolean
  }>(),
  { teamId: null, disabled: false },
)
const emit = defineEmits<{ clear: [] }>()

const UNASSIGN = '__unassigned'
const BACKLOG = '__backlog'
const stateId = ref('')
const assignee = ref('')
const priority = ref<WorkItemPriority | ''>('')
const team = ref('')
const sprint = ref('')
const busy = ref(false)

const members = useQuery({
  queryKey: computed(() => ['project-members', props.slug, props.projectKey]),
  queryFn: () => listProjectMembers(props.slug, props.projectKey),
})
const workflows = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'workflows']),
  queryFn: () => listWorkflows(props.slug, props.projectKey),
})
const teams = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'item-teams']),
  queryFn: () => listTeams(props.slug, props.projectKey),
})
const states = computed(() => {
  const list = workflows.data.value ?? []
  const workflow = list.find((entry) => entry.isDefault) ?? list[0]
  return [...(workflow?.states ?? [])].sort((a, b) => a.position - b.position)
})
const sprintTeamId = computed(() => {
  if (team.value) return team.value
  if (props.teamId) return props.teamId
  const shared = new Set(props.items.map((item) => item.teamId))
  const only = shared.size === 1 ? [...shared][0] : null
  return only ?? null
})
const sprints = useQuery({
  queryKey: computed(() => [props.slug, sprintTeamId.value, 'sprint', 'sprints']),
  queryFn: () => listSprints(props.slug, sprintTeamId.value!),
  enabled: computed(() => sprintTeamId.value !== null),
})
const openSprints = computed(() =>
  sprintTeamId.value === null
    ? []
    : (sprints.data.value ?? [])
        .filter((entry) => entry.state !== 'completed')
        .sort((a, b) => a.startsOn.localeCompare(b.startsOn)),
)
const sprintHint = computed(() =>
  sprintTeamId.value === null
    ? 'The selected items belong to different teams (or none). Pick a team to plan them into one of its sprints.'
    : undefined,
)
// A sprint of the team that was showing is no choice once another team's sprints show.
watch(sprintTeamId, () => {
  if (sprint.value !== BACKLOG) sprint.value = ''
})

const set = computed<BulkItemSet>(() => {
  const next: BulkItemSet = {}
  if (stateId.value) next.stateId = stateId.value
  if (assignee.value === UNASSIGN) next.removeAssignee = true
  else if (assignee.value) next.assigneeId = assignee.value
  if (priority.value) next.priority = priority.value
  if (team.value) next.teamId = team.value
  if (sprint.value === BACKLOG) next.removeSprint = true
  else if (sprint.value) next.sprintId = sprint.value
  return next
})
const hasChange = computed(() => Object.keys(set.value).length > 0)
// The server takes at most this many items in one bulk request.
const MAX_ITEMS = 100
const tooMany = computed(() => props.items.length > MAX_ITEMS)
const canApply = computed(
  () =>
    hasChange.value && !busy.value && !props.disabled && props.items.length > 0 && !tooMany.value,
)

function reset() {
  stateId.value = ''
  assignee.value = ''
  priority.value = ''
  team.value = ''
  sprint.value = ''
}
async function submit() {
  if (!canApply.value) return
  busy.value = true
  try {
    await props.apply(set.value)
    reset()
  } catch {
    // The caller reported it; the choices stay for another try.
  } finally {
    busy.value = false
  }
}

// The lists read Enter, Space and letters as row shortcuts; inside the bar they belong to its
// controls. Escape still travels up to clear the selection.
function keepKeysInside(event: KeyboardEvent) {
  if (event.key !== 'Escape') event.stopPropagation()
}

const select =
  'border-input bg-background h-8 max-w-44 min-w-0 rounded-md border px-2 text-xs disabled:opacity-60'
</script>

<template>
  <div
    role="toolbar"
    aria-label="Bulk edit selected items"
    aria-orientation="horizontal"
    class="bg-accent/90 border-border sticky top-2 z-20 flex flex-wrap items-center gap-2 rounded-lg border px-3 py-2 text-sm shadow-sm backdrop-blur"
    data-testid="bulk-action-bar"
    @keydown="keepKeysInside"
  >
    <strong class="mr-1" aria-live="polite">{{ items.length }} selected</strong>
    <select
      v-model="stateId"
      :class="select"
      aria-label="Set state of selected items"
      :disabled="disabled || busy"
    >
      <option value="">State…</option>
      <option v-for="state in states" :key="state.id" :value="state.id">{{ state.name }}</option>
    </select>
    <select
      v-model="assignee"
      :class="select"
      aria-label="Set assignee of selected items"
      :disabled="disabled || busy"
    >
      <option value="">Assignee…</option>
      <option :value="UNASSIGN">Unassigned</option>
      <option
        v-for="member in members.data.value ?? []"
        :key="member.userId"
        :value="member.userId"
      >
        {{ member.displayName }}
      </option>
    </select>
    <select
      v-model="priority"
      :class="select"
      aria-label="Set priority of selected items"
      :disabled="disabled || busy"
    >
      <option value="">Priority…</option>
      <option v-for="option in priorityOptions" :key="option.value" :value="option.value">
        {{ option.label }}
      </option>
    </select>
    <select
      v-model="team"
      :class="select"
      aria-label="Set team of selected items"
      :disabled="disabled || busy"
    >
      <option value="">Team…</option>
      <option v-for="option in teams.data.value ?? []" :key="option.id" :value="option.id">
        {{ option.name }}
      </option>
    </select>
    <select
      v-model="sprint"
      :class="select"
      aria-label="Set sprint of selected items"
      :title="sprintHint"
      :disabled="disabled || busy"
    >
      <option value="">Sprint…</option>
      <option :value="BACKLOG">Backlog (no sprint)</option>
      <option v-for="entry in openSprints" :key="entry.id" :value="entry.id">
        {{ entry.name }}{{ entry.state === 'active' ? ' (active)' : '' }}
      </option>
    </select>
    <Button
      size="sm"
      :disabled="!canApply"
      :title="tooMany ? `Select at most ${MAX_ITEMS} items to edit them together.` : undefined"
      data-testid="bulk-apply"
      @click="submit"
    >
      {{ busy ? 'Applying…' : `Apply to ${items.length}` }}
    </Button>
    <slot />
    <button
      type="button"
      class="text-muted-foreground hover:text-foreground ml-auto text-xs"
      :disabled="busy"
      @click="emit('clear')"
    >
      Clear selection <span class="sr-only">(Escape)</span>
    </button>
  </div>
</template>
