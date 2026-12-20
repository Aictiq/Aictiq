<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { CheckCircle2, MessagesSquare, Pencil, Play, Plus, RotateCcw, Save } from '@lucide/vue'

import { boardMove, getBoard } from '@/api/boards'
import { createItem, editItem, getItem, type WorkItem } from '@/api/items'
import { listWorkflows } from '@/api/workflows'
import { itemHistory } from '@/api/history'
import {
  completeSprint,
  getSprintCapacity,
  getSprintReport,
  getSprintTaskboard,
  listSprints,
  reopenSprint,
  updateSprintCapacity,
  type SprintCapacityMember,
  type Sprint,
  type TaskboardCell,
  type TaskboardColumns,
} from '@/api/sprints'
import { listProjectMembers } from '@/api/projects'
import AssigneeSelect from '@/components/items/AssigneeSelect.vue'
import { useSessionStore } from '@/stores/session'
import AppShell from '@/components/shell/AppShell.vue'
import SprintFormDialog from '@/components/sprints/SprintFormDialog.vue'
import SprintStartDialog from '@/components/sprints/SprintStartDialog.vue'
import RetroStartDialog from '@/components/retros/RetroStartDialog.vue'
import { getTeam } from '@/api/teams'
import { daysBetween, lastDayOf, sprintDone, sprintPercent } from '@/lib/sprints'
import { useItemModal } from '@/composables/useItemModal'
import { useToast } from '@/composables/useToast'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { useSprintRetros } from '@/composables/useSprintRetros'
import {
  moveTaskboardTask,
  moveWithFreshVersion,
  readTaskboardColumns,
  TaskChangedError,
  taskboardColumns,
  writeTaskboardColumns,
} from '@/lib/taskboard'
import ChartCard from '@/components/analytics/ChartCard.vue'
import { getBurndown, getSprintHealth } from '@/api/analytics'
import { burndownOption } from '@/lib/analytics'

const props = defineProps<{ slug: string; projectKey: string; teamId: string; sprintId: string }>()
const client = useQueryClient()
const toast = useToast()
const itemModal = useItemModal()
const session = useSessionStore()
const tab = ref<'taskboard' | 'capacity' | 'insights' | 'report'>('taskboard')
const burndownUnit = ref<'points' | 'hours'>('points')
const dragged = ref<WorkItem | null>(null)
const creatingFor = ref<string | null>(null)
const newTaskTitle = ref('')
const newTaskEstimate = ref<number | ''>('')
// Columns by state category, or the team board's own columns (every workflow state a board
// column maps, In Review included). Each person's choice, remembered in this browser.
const columnMode = ref<TaskboardColumns>(readTaskboardColumns(session.user?.id))
watch(columnMode, (mode) => writeTaskboardColumns(session.user?.id, mode))
const assigningIds = ref(new Set<string>())
const creating = ref(false)
const completing = ref(false)
// Where unfinished work goes on completion: 'next' (the next planned sprint, created when
// there is none), 'backlog', or a specific open sprint's id.
const carryTo = ref('next')
const editingSprint = ref(false)
const startOpen = ref(false)
const reopening = ref(false)
const pullBack = ref(true)
const reopenBusy = ref(false)

const sprintQuery = useQuery({
  queryKey: computed(() => [props.slug, props.teamId, 'sprint', 'sprints']),
  queryFn: () => listSprints(props.slug, props.teamId),
})
const sprint = computed<Sprint | null>(
  () => sprintQuery.data.value?.find((entry) => entry.id === props.sprintId) ?? null,
)
const workflow = useQuery({
  queryKey: computed(() => ['workflow', props.slug, props.projectKey]),
  queryFn: async () =>
    (await listWorkflows(props.slug, props.projectKey)).find((entry) => entry.isDefault),
})
// Creating the team board here also ensures a task drag targets one of its valid states.
const boardQuery = useQuery({
  queryKey: computed(() => ['board', props.slug, props.teamId]),
  enabled: computed(() => Boolean(props.slug && props.teamId)),
  queryFn: () => getBoard(props.slug, props.teamId, { take: 0 }),
})
// Every sprint query key carries 'sprint': realtime pushes invalidate on that part.
const taskboardKey = computed(() => [
  'taskboard',
  props.slug,
  props.sprintId,
  columnMode.value,
  'sprint',
])
const taskboard = useQuery({
  queryKey: taskboardKey,
  queryFn: () => getSprintTaskboard(props.slug, props.sprintId, { columns: columnMode.value }),
})
const membersQuery = useQuery({
  queryKey: computed(() => ['project-members', props.slug, props.projectKey]),
  queryFn: () => listProjectMembers(props.slug, props.projectKey),
})
const members = computed(() => membersQuery.data.value ?? [])
const capacityKey = computed(() => ['capacity', props.slug, props.sprintId, 'sprint'])
const capacity = useQuery({
  queryKey: capacityKey,
  queryFn: () => getSprintCapacity(props.slug, props.sprintId),
})
const columns = computed(() => taskboardColumns(taskboard.data.value))
const taskboardRows = computed(() => taskboard.data.value?.rows ?? [])
// Edited in a local copy: query data is read-only, and writing into it silently did nothing.
const capacityDraft = ref<SprintCapacityMember[]>([])
watch(
  () => capacity.data.value,
  (data) => {
    capacityDraft.value = (data?.members ?? []).map((member) => ({ ...member }))
  },
  { immediate: true },
)
const capacityData = computed(() => capacity.data.value)
useProjectRealtime(
  () => props.slug,
  () => props.projectKey,
)
const activeSprintExists = computed(() =>
  (sprintQuery.data.value ?? []).some((entry) => entry.state === 'active'),
)
const burndown = useQuery({
  queryKey: computed(() => ['burndown', props.slug, props.sprintId, burndownUnit.value, 'sprint']),
  queryFn: () => getBurndown(props.slug, props.sprintId, burndownUnit.value),
})
const health = useQuery({
  queryKey: computed(() => ['sprint-health', props.slug, props.sprintId, 'sprint']),
  queryFn: () => getSprintHealth(props.slug, props.sprintId),
})
const burndownData = computed(() => burndown.data.value?.days ?? [])
const healthData = computed(() => health.data.value)
const burndownLoading = computed(() => burndown.isLoading.value)
const team = useQuery({
  queryKey: computed(() => ['team', props.slug, props.projectKey, props.teamId]),
  queryFn: () => getTeam(props.slug, props.projectKey, props.teamId),
})
// The sprint's retro: open it, or start it once the sprint has begun.
const {
  retroFor,
  mayStart: mayStartRetro,
  linkTo: retroLink,
  choose: chooseRetroTemplate,
  choosing: choosingRetro,
  start: startRetro,
  starting: startingRetro,
} = useSprintRetros(
  () => props.slug,
  () => props.projectKey,
  () => props.teamId,
)
const closeRetroChoice = (open: boolean) => {
  if (!open) choosingRetro.value = null
}
const sprintRetro = computed(() => retroFor(props.sprintId))
// Editing, starting, completing and capacity are for a project admin or the team lead.
// Moving and planning work on the taskboard stays open to every member.
const canManage = computed(() => team.data.value?.canManage === true)
const report = useQuery({
  queryKey: computed(() => ['sprint-report', props.slug, props.sprintId, 'sprint']),
  enabled: computed(() => tab.value === 'report'),
  queryFn: () => getSprintReport(props.slug, props.sprintId),
})
const reportGroups = computed(() => {
  const items = report.data.value?.items ?? []
  return (
    [
      ['completed', 'Completed'],
      ['open', 'Still open'],
      ['carriedOver', 'Carried over'],
      ['cancelled', 'Cancelled'],
      ['removedMidSprint', 'Removed during the sprint'],
    ] as const
  )
    .map(([outcome, label]) => ({
      outcome,
      label,
      items: items.filter((x) => x.outcome === outcome),
    }))
    .filter((group) => group.items.length)
})
const unfinished = computed(() => {
  const progress = sprint.value?.progress
  return progress
    ? {
        items: progress.totalItems - progress.completedItems,
        points: progress.pointsTotal - progress.pointsDone,
      }
    : { items: 0, points: 0 }
})
const timing = computed(() => {
  const current = sprint.value
  if (!current) return ''
  if (current.state === 'completed') return 'Completed'
  // daysLeft counts from today once the first day has passed, so the length comes from the dates.
  if (current.state === 'planned')
    return `Planned · ${daysBetween(current.startsOn, current.endsOn)} days long`
  return current.daysLeft === 1 ? 'Last day' : `${current.daysLeft} days left`
})
const openSprints = computed(() =>
  (sprintQuery.data.value ?? []).filter(
    (entry) => entry.id !== props.sprintId && entry.state !== 'completed',
  ),
)

async function invalidate() {
  await Promise.all([
    client.invalidateQueries({ queryKey: ['taskboard', props.slug, props.sprintId] }),
    client.invalidateQueries({ queryKey: capacityKey.value }),
    client.invalidateQueries({ queryKey: [props.slug, props.teamId, 'sprint'] }),
    client.invalidateQueries({ queryKey: ['sprint-report', props.slug, props.sprintId] }),
  ])
}
function targetState(cell: { category: string | null }) {
  return workflow.data.value?.states.find((state) => state.category === cell.category)?.id ?? null
}
// A board column is named by id alone: the server picks the column's state the workflow
// allows from the task's current one, and applies the board's WIP limit, as on the board.
async function move(task: WorkItem, cell: TaskboardCell) {
  if (!taskboard.data.value || cell.tasks.some((entry) => entry.id === task.id)) return
  const columnId = cell.columnId ?? undefined
  const stateId = columnId ? undefined : (targetState(cell) ?? undefined)
  if (!columnId && (!stateId || task.stateId === stateId)) return
  const snapshot = taskboard.data.value
  const key = taskboardKey.value
  client.setQueryData(key, moveTaskboardTask(snapshot, task, { cellKey: cell.key, stateId }))
  try {
    if (!boardQuery.data.value) await boardQuery.refetch()
    await moveWithFreshVersion(
      task,
      (version) =>
        boardMove(
          props.slug,
          task.key,
          columnId ? { toColumnId: columnId, version } : { toStateId: stateId!, version },
        ),
      () => getItem(props.slug, task.key),
    )
    await invalidate()
  } catch (error) {
    client.setQueryData(key, snapshot)
    if (!(error instanceof TaskChangedError)) toast.error(error, 'The task could not be moved.')
    else {
      await invalidate()
      toast.info(`${await lastEditor(task.key)} changed it, the board is refreshed.`)
    }
  }
}
// Who saved the task last, by its history; a name for the toast, never a reason to fail.
async function lastEditor(key: string) {
  const actor = await itemHistory(props.slug, key).then(
    (page) => page.items[0]?.actor,
    () => null,
  )
  if (!actor) return 'Someone else'
  return actor.id === session.user?.id ? 'You' : actor.displayName
}
async function changeAssignee(task: WorkItem, assigneeId: string | null) {
  if (task.assigneeId === assigneeId || assigningIds.value.has(task.id)) return
  assigningIds.value = new Set([...assigningIds.value, task.id])
  try {
    await editItem(props.slug, task, { assigneeId })
    await invalidate()
  } catch (error) {
    toast.error(error, 'The assignment could not be changed.')
  } finally {
    const next = new Set(assigningIds.value)
    next.delete(task.id)
    assigningIds.value = next
  }
}
async function saveHours(task: WorkItem, event: Event) {
  const hours = Number((event.target as HTMLInputElement).value)
  if (!Number.isFinite(hours) || hours < 0 || hours === task.remainingHours) return
  try {
    await editItem(props.slug, task, { remainingHours: hours })
    await invalidate()
  } catch (error) {
    toast.error(error, 'Remaining hours could not be updated.')
  }
}
async function createTask(parentKey: string) {
  if (!newTaskTitle.value.trim()) return
  const estimate = newTaskEstimate.value === '' ? null : Number(newTaskEstimate.value)
  if (estimate !== null && (!Number.isFinite(estimate) || estimate < 0)) return
  creating.value = true
  try {
    const parent = await getItem(props.slug, parentKey)
    // The server starts a task's remaining hours at its estimate.
    const task = await createItem(props.slug, props.projectKey, {
      type: 'task',
      title: newTaskTitle.value.trim(),
      parentId: parent.id,
      teamId: props.teamId,
      ...(estimate !== null ? { estimateHours: estimate } : {}),
    })
    await import('@/api/items').then(({ moveItem }) =>
      moveItem(props.slug, task.key, { sprintId: props.sprintId, version: task.version }),
    )
    creatingFor.value = null
    newTaskTitle.value = ''
    newTaskEstimate.value = ''
    await invalidate()
  } catch (error) {
    toast.error(error, 'The task could not be created.')
  } finally {
    creating.value = false
  }
}
async function saveCapacity() {
  if (!capacity.data.value) return
  try {
    await updateSprintCapacity(
      props.slug,
      props.sprintId,
      capacityDraft.value.map((member) => ({
        userId: member.userId,
        hoursPerDay: Number(member.hoursPerDay),
        daysOff: Number(member.daysOff),
      })),
    )
    await capacity.refetch()
    toast.saved('Capacity saved.')
  } catch (error) {
    toast.saveFailed(error, 'Capacity could not be saved.')
  }
}
async function changeParentState(parent: WorkItem, event: Event) {
  const select = event.target as HTMLSelectElement
  if (!select.value || select.value === parent.stateId) return
  try {
    await editItem(props.slug, parent, { stateId: select.value })
    await invalidate()
  } catch (error) {
    select.value = parent.stateId
    toast.error(error, 'The state could not be changed.')
    await invalidate()
  }
}
function openComplete() {
  carryTo.value = 'next'
  completing.value = true
}
async function complete() {
  try {
    await completeSprint(
      props.slug,
      props.sprintId,
      carryTo.value === 'backlog'
        ? { moveUnfinishedToBacklog: true }
        : carryTo.value === 'next'
          ? { moveUnfinishedToNextSprint: true }
          : { moveUnfinishedTo: carryTo.value },
    )
    completing.value = false
    await invalidate()
    toast.success('Sprint completed.')
  } catch (error) {
    toast.error(error, 'The sprint could not be completed.')
  }
}
// What the completion carried over, as it recorded it; the dialog says where it stays.
const carriedOver = computed(() => ({
  items: sprint.value?.outcome?.carriedOverItems ?? 0,
  points: sprint.value?.outcome?.carriedOverPoints ?? 0,
}))
function openReopen() {
  pullBack.value = carriedOver.value.items > 0
  reopening.value = true
}
async function reopen() {
  if (reopenBusy.value) return
  reopenBusy.value = true
  try {
    await reopenSprint(props.slug, props.sprintId, pullBack.value && carriedOver.value.items > 0)
    reopening.value = false
    await Promise.all([
      invalidate(),
      client.invalidateQueries({ queryKey: ['burndown', props.slug, props.sprintId] }),
      client.invalidateQueries({ queryKey: ['sprint-health', props.slug, props.sprintId] }),
    ])
    toast.success('Sprint reopened.')
  } catch (error) {
    toast.error(error, 'The sprint could not be reopened.')
  } finally {
    reopenBusy.value = false
  }
}
</script>

<template>
  <AppShell>
    <main class="w-full p-5 sm:p-8">
      <template v-if="sprint"
        ><header class="flex flex-wrap items-start justify-between gap-4">
          <div>
            <RouterLink
              class="text-muted-foreground text-sm hover:underline"
              :to="`/o/${slug}/p/${projectKey}/teams/${teamId}/sprints`"
              >Sprints</RouterLink
            >
            <h1 class="mt-1 text-xl font-semibold">{{ sprint.name }}</h1>
            <p class="text-muted-foreground mt-1 text-sm">
              {{ sprint.goal || 'No sprint goal set.' }}
            </p>
            <p class="text-muted-foreground mt-1 text-xs">
              {{ sprint.startsOn }} – {{ lastDayOf(sprint.endsOn) }}
            </p>
          </div>
          <div class="text-right text-sm">
            <strong>{{ timing }}</strong>
            <p class="text-muted-foreground">
              {{ sprint.progress.remainingHours }}h remaining · {{ sprint.progress.pointsDone }}/{{
                sprint.progress.pointsTotal
              }}
              points
            </p>
            <div v-if="sprintRetro || mayStartRetro(sprint)" class="mt-2 flex justify-end">
              <RouterLink
                v-if="sprintRetro"
                class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
                :to="retroLink(sprintRetro.id)"
                ><MessagesSquare class="size-4" /> Open retro</RouterLink
              ><button
                v-else
                class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
                :disabled="startingRetro !== null"
                @click="chooseRetroTemplate(sprint)"
              >
                <MessagesSquare class="size-4" />
                {{ startingRetro ? 'Starting…' : 'Start retro' }}
              </button>
            </div>
            <div v-if="canManage" class="mt-2 flex justify-end gap-2">
              <button
                class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
                @click="editingSprint = true"
              >
                <Pencil class="size-4" /> Edit
              </button>
              <button
                v-if="sprint.state === 'planned' && !activeSprintExists"
                class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
                @click="startOpen = true"
              >
                <Play class="size-4" /> Start sprint
              </button>
              <button
                v-if="sprint.state === 'active'"
                class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
                @click="openComplete"
              >
                <CheckCircle2 class="size-4" /> Complete sprint
              </button>
              <button
                v-if="sprint.state === 'completed' && !activeSprintExists"
                class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
                @click="openReopen"
              >
                <RotateCcw class="size-4" /> Reopen
              </button>
            </div>
          </div>
        </header>
        <div class="bg-muted mt-5 h-2 overflow-hidden rounded">
          <div
            class="bg-primary h-full"
            :style="{
              width: `${sprintPercent(sprint)}%`,
            }"
          />
        </div>
        <p class="text-muted-foreground mt-1 text-right text-xs">
          {{ sprintDone(sprint).done }}/{{ sprintDone(sprint).total }} items complete
        </p>
        <nav class="border-border mt-6 flex gap-4 border-b" aria-label="Sprint detail tabs">
          <button
            v-for="entry in [
              ['taskboard', 'Taskboard'],
              ['capacity', 'Capacity'],
              ['insights', 'Insights'],
              ['report', 'Report'],
            ] as const"
            :key="entry[0]"
            class="border-b-2 px-1 py-2 text-sm"
            :class="
              tab === entry[0]
                ? 'border-primary text-foreground'
                : 'border-transparent text-muted-foreground'
            "
            @click="tab = entry[0]"
          >
            {{ entry[1] }}
          </button>
        </nav>
        <section v-if="tab === 'taskboard'" class="mt-5 overflow-x-auto">
          <div
            class="mb-3 flex items-center justify-end gap-2 text-xs"
            role="group"
            aria-label="Taskboard columns"
          >
            <span class="text-muted-foreground">Columns</span>
            <span class="border-border inline-flex overflow-hidden rounded border">
              <button
                v-for="entry in [
                  ['categories', 'Categories'],
                  ['board', 'Board columns'],
                ] as const"
                :key="entry[0]"
                type="button"
                class="px-2 py-1"
                :class="
                  columnMode === entry[0]
                    ? 'bg-primary text-primary-foreground'
                    : 'bg-background text-muted-foreground hover:text-foreground'
                "
                :aria-pressed="columnMode === entry[0]"
                @click="columnMode = entry[0]"
              >
                {{ entry[1] }}
              </button>
            </span>
          </div>
          <p v-if="taskboard.isError.value" class="text-destructive">
            The taskboard could not be loaded.
          </p>
          <table v-else class="border-border w-full min-w-[52rem] border-collapse border text-sm">
            <thead>
              <tr class="bg-muted/50">
                <th class="border-border w-64 min-w-48 border p-3 text-left font-medium">Story</th>
                <th
                  v-for="column in columns"
                  :key="column.key"
                  class="border-border min-w-52 border p-3 text-left font-medium"
                >
                  {{ column.name }}
                </th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in taskboardRows" :key="row.parentKey ?? row.name">
                <th class="border-border align-top p-3 text-left font-medium">
                  <button
                    v-if="row.parentKey"
                    type="button"
                    class="text-left hover:underline"
                    @click="itemModal.open(row.parentKey)"
                  >
                    {{ row.name }}</button><span v-else>{{ row.name }}</span
                  ><span class="text-muted-foreground ml-1 text-xs">{{ row.remainingHours }}h</span
                  ><select
                    v-if="row.parent && workflow.data.value"
                    :value="row.parent.stateId"
                    class="border-input bg-background mt-2 block w-full rounded border px-1.5 py-1 text-xs font-normal"
                    :aria-label="`State of ${row.parent.key}`"
                    @change="row.parent && changeParentState(row.parent, $event)"
                  >
                    <option
                      v-for="state in workflow.data.value.states"
                      :key="state.id"
                      :value="state.id"
                    >
                      {{ state.name }}
                    </option></select
                  ><button
                    v-if="row.parentKey"
                    class="text-primary mt-3 flex items-center gap-1 text-xs"
                    @click="creatingFor = row.parentKey"
                  >
                    <Plus class="size-3" /> Add task
                  </button>
                  <form
                    v-if="creatingFor === row.parentKey"
                    class="mt-2 flex gap-1"
                    @submit.prevent="row.parentKey && createTask(row.parentKey)"
                  >
                    <input
                      v-model="newTaskTitle"
                      class="border-input min-w-0 flex-1 rounded border px-2 py-1 text-xs"
                      placeholder="Task title"
                      aria-label="Task title"
                      autofocus
                    /><input
                      v-model="newTaskEstimate"
                      type="number"
                      min="0"
                      step="0.25"
                      class="border-input w-16 rounded border px-1 py-1 text-xs"
                      placeholder="Est. h"
                      aria-label="Estimate (hours)"
                    /><button
                      class="bg-primary text-primary-foreground rounded px-2 text-xs"
                      :disabled="creating"
                    >
                      Add
                    </button>
                  </form>
                </th>
                <td
                  v-for="cell in row.cells"
                  :key="cell.key"
                  class="border-border min-h-32 align-top border p-2"
                  @dragover.prevent
                  @drop.prevent="dragged && move(dragged, cell)"
                >
                  <div
                    v-for="task in cell.tasks"
                    :key="task.id"
                    draggable="true"
                    class="bg-background border-border mb-2 rounded border p-2 shadow-sm"
                    @dragstart="dragged = task"
                    @dragend="dragged = null"
                  >
                    <button
                      type="button"
                      class="block w-full text-left"
                      @click="itemModal.open(task.key)"
                    >
                      <span class="block font-medium hover:underline">{{ task.title }}</span>
                      <span class="text-muted-foreground mt-1 block text-xs">{{ task.key }}</span>
                    </button>
                    <label class="text-muted-foreground mt-2 flex items-center gap-1 text-xs"
                      >Remaining
                      <input
                        :value="task.remainingHours ?? 0"
                        type="number"
                        min="0"
                        step="0.25"
                        class="border-input w-16 rounded border px-1 py-0.5"
                        :aria-label="`Remaining hours for ${task.key}`"
                        @change="saveHours(task, $event)"
                      />
                      h<span v-if="task.estimateHours != null" class="ml-auto whitespace-nowrap"
                        >of {{ task.estimateHours }}h</span
                      ></label
                    >
                    <AssigneeSelect
                      class="mt-2 w-full"
                      :model-value="task.assigneeId"
                      :members="members"
                      :label="`Assignee for ${task.key}`"
                      :disabled="assigningIds.has(task.id) || membersQuery.isPending.value"
                      @change="changeAssignee(task, $event)"
                    />
                  </div>
                </td>
              </tr>
            </tbody>
          </table>
          <p
            v-if="!taskboard.isPending.value && !taskboardRows.length"
            class="text-muted-foreground py-12 text-center"
          >
            No stories or tasks are in this sprint yet.
          </p>
        </section>
        <section v-else-if="tab === 'capacity'" class="mt-5">
          <div class="mb-4 flex items-end justify-between">
            <div>
              <h2 class="font-medium">Team capacity</h2>
              <p class="text-muted-foreground text-sm">
                {{ capacityData?.workingDays ?? 0 }} working days ·
                {{ capacityData?.assignedRemainingHours ?? 0 }}h assigned of
                {{ capacityData?.capacityHours ?? 0 }}h
              </p>
            </div>
            <button
              v-if="canManage"
              class="bg-primary text-primary-foreground inline-flex items-center gap-2 rounded px-3 py-2 text-sm"
              @click="saveCapacity"
            >
              <Save class="size-4" /> Save capacity
            </button>
          </div>
          <div class="border-border overflow-hidden rounded-lg border">
            <div
              v-for="member in capacityDraft"
              :key="member.userId"
              class="border-border grid gap-3 border-b p-4 last:border-b-0 md:grid-cols-[minmax(10rem,1fr)_7rem_7rem_minmax(12rem,1fr)] md:items-center"
            >
              <div>
                <strong>{{ member.displayName }}</strong><span
                  v-if="member.isAgent"
                  class="text-muted-foreground ml-1 text-xs"
                  >Agent</span
                >
              </div>
              <label class="text-sm"
                >Hours/day<input
                  v-model.number="member.hoursPerDay"
                  :disabled="!canManage"
                  type="number"
                  min="0"
                  max="24"
                  step="0.25"
                  class="border-input mt-1 w-full rounded border px-2 py-1 disabled:opacity-60" /></label
              ><label class="text-sm"
                >Days off<input
                  v-model.number="member.daysOff"
                  :disabled="!canManage"
                  type="number"
                  min="0"
                  :max="member.workingDays"
                  class="border-input mt-1 w-full rounded border px-2 py-1 disabled:opacity-60"
              /></label>
              <div>
                <div class="text-muted-foreground flex justify-between text-xs">
                  <span>{{ member.assignedRemainingHours }}h assigned</span
                  ><span>{{ member.capacityHours }}h capacity</span>
                </div>
                <div class="bg-muted mt-1 h-2 overflow-hidden rounded">
                  <div
                    class="h-full"
                    :class="member.utilizationPercent > 100 ? 'bg-destructive' : 'bg-primary'"
                    :style="{ width: `${Math.min(member.utilizationPercent, 100)}%` }"
                  />
                </div>
              </div>
            </div>
          </div>
        </section>
        <section v-else-if="tab === 'report'" class="mt-5">
          <p v-if="report.isError.value" class="text-destructive">
            The report could not be loaded.
          </p>
          <p v-else-if="sprint.state === 'planned'" class="text-muted-foreground py-12 text-center">
            The report starts when the sprint does.
          </p>
          <template v-else-if="report.data.value">
            <dl class="grid gap-3 sm:grid-cols-3 lg:grid-cols-6">
              <div
                v-for="tile in [
                  [
                    'Committed',
                    report.data.value.outcome.committedItems,
                    report.data.value.outcome.committedPoints,
                  ],
                  [
                    'Added after start',
                    report.data.value.addedAfterStartItems,
                    report.data.value.addedAfterStartPoints,
                  ],
                  [
                    'Removed after start',
                    report.data.value.removedAfterStartItems,
                    report.data.value.removedAfterStartPoints,
                  ],
                  [
                    'Completed',
                    sprint.state === 'completed'
                      ? report.data.value.outcome.completedItems
                      : sprint.progress.completedItems,
                    sprint.state === 'completed'
                      ? report.data.value.outcome.completedPoints
                      : sprint.progress.pointsDone,
                  ],
                  [
                    'Carried over',
                    report.data.value.outcome.carriedOverItems,
                    report.data.value.outcome.carriedOverPoints,
                  ],
                  ['Cancelled', report.data.value.cancelledItems, null],
                ] as const"
                :key="tile[0]"
                class="border-border rounded-lg border p-3"
              >
                <dt class="text-muted-foreground text-xs">{{ tile[0] }}</dt>
                <dd class="mt-1 text-lg font-semibold">
                  {{ tile[1] ?? '–' }}
                  <span v-if="tile[2] != null" class="text-muted-foreground text-sm font-normal"
                    >· {{ tile[2] }} pts</span
                  >
                </dd>
              </div>
            </dl>
            <div v-for="group in reportGroups" :key="group.outcome" class="mt-6">
              <h2 class="text-sm font-medium">
                {{ group.label }}
                <span class="text-muted-foreground">({{ group.items.length }})</span>
              </h2>
              <ul class="border-border mt-2 divide-y rounded-lg border">
                <li
                  v-for="item in group.items"
                  :key="item.id"
                  class="flex items-center gap-3 px-3 py-2 text-sm"
                >
                  <button
                    type="button"
                    class="text-muted-foreground w-24 shrink-0 text-left hover:underline"
                    @click="itemModal.open(item.key)"
                  >
                    {{ item.key }}
                  </button>
                  <span class="min-w-0 flex-1 truncate">{{ item.title }}</span>
                  <span v-if="item.addedAfterStart" class="bg-muted rounded px-1.5 py-0.5 text-xs"
                    >added mid-sprint</span
                  >
                  <span class="text-muted-foreground w-14 text-right">{{
                    item.points != null ? `${item.points} pts` : ''
                  }}</span>
                </li>
              </ul>
            </div>
          </template>
          <p v-else class="text-muted-foreground py-12 text-center">Loading report…</p>
        </section>
        <section v-else class="mt-5 grid gap-5 lg:grid-cols-[minmax(0,1fr)_18rem]">
          <div>
            <div class="mb-3 flex justify-end gap-1">
              <button
                v-for="unit in ['points', 'hours'] as const"
                :key="unit"
                class="rounded px-3 py-1 text-sm capitalize"
                :class="burndownUnit === unit ? 'bg-primary text-primary-foreground' : 'bg-muted'"
                @click="burndownUnit = unit"
              >
                {{ unit }}
              </button>
            </div>
            <ChartCard
              title="Burndown"
              :option="burndownOption(burndownData)"
              :loading="burndownLoading"
              :empty="!burndownData.length"
              :csv-rows="[
                ['Date', 'Scope', 'Remaining', 'Completed', 'Ideal'],
                ...burndownData.map((day) => [
                  day.day,
                  day.scope,
                  day.remaining,
                  day.completed,
                  day.idealRemaining,
                ]),
              ]"
            />
          </div>
          <aside class="border-border rounded-lg border p-4">
            <h2 class="font-medium">Sprint health</h2>
            <dl class="mt-4 space-y-3 text-sm">
              <div class="flex justify-between">
                <dt>Done</dt>
                <dd>{{ healthData?.percentDone ?? 0 }}%</dd>
              </div>
              <div class="flex justify-between">
                <dt>Blocked</dt>
                <dd>{{ healthData?.blockedCount ?? 0 }}</dd>
              </div>
              <div class="flex justify-between">
                <dt>Unestimated</dt>
                <dd>{{ healthData?.unestimatedCount ?? 0 }}</dd>
              </div>
              <div class="flex justify-between">
                <dt>Unassigned</dt>
                <dd>{{ healthData?.unassignedCount ?? 0 }}</dd>
              </div>
              <div class="flex justify-between">
                <dt>Agent share</dt>
                <dd>{{ healthData?.agentSharePercent ?? 0 }}%</dd>
              </div>
              <div v-if="healthData?.projectedCompletionOn" class="border-border border-t pt-3">
                <dt class="text-muted-foreground">Projected completion</dt>
                <dd>{{ healthData.projectedCompletionOn }}</dd>
              </div>
            </dl>
          </aside>
        </section></template
      >
      <p v-else-if="sprintQuery.isError.value" class="text-destructive">
        This sprint could not be loaded.
      </p>
      <p v-else class="text-muted-foreground py-16 text-center">Loading sprint…</p>
    </main>
    <div
      v-if="completing && canManage"
      class="bg-background/80 fixed inset-0 z-50 grid place-items-center p-4"
      @keydown.esc="completing = false"
    >
      <form
        class="bg-background border-border w-full max-w-md rounded-lg border p-5 shadow-xl"
        @submit.prevent="complete"
      >
        <h2 class="font-semibold">Complete sprint</h2>
        <p class="text-muted-foreground mt-1 text-sm">
          <template v-if="unfinished.items"
            >{{ unfinished.items }} unfinished item(s), {{ unfinished.points }} points. Choose where
            they go; finished and cancelled work stays in this sprint's report.</template
          ><template v-else>All work in this sprint is finished.</template>
        </p>
        <label class="mt-4 block text-sm font-medium"
          >Carry unfinished work to<select
            v-model="carryTo"
            class="border-input mt-1 w-full rounded border px-3 py-2"
          >
            <option value="next">
              {{
                openSprints.some((x) => x.state === 'planned')
                  ? 'The next sprint'
                  : 'A new next sprint'
              }}
            </option>
            <option value="backlog">Backlog</option>
            <option v-for="target in openSprints" :key="target.id" :value="target.id">
              {{ target.name }}
            </option>
          </select></label
        >
        <div class="mt-5 flex justify-end gap-2">
          <button
            type="button"
            class="border-input rounded border px-3 py-2 text-sm"
            @click="completing = false"
          >
            Cancel</button
          ><button class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm">
            Complete sprint
          </button>
        </div>
      </form>
    </div>
    <div
      v-if="reopening"
      class="bg-background/80 fixed inset-0 z-50 grid place-items-center p-4"
      @keydown.esc="reopening = false"
    >
      <form
        class="bg-background border-border w-full max-w-md rounded-lg border p-5 shadow-xl"
        aria-labelledby="reopen-sprint-title"
        @submit.prevent="reopen"
      >
        <h2 id="reopen-sprint-title" class="font-semibold">Reopen sprint</h2>
        <p class="text-muted-foreground mt-1 text-sm">
          The sprint becomes active again and its recorded outcome is cleared until you complete it
          again. What it committed to at its start stays.
        </p>
        <p class="text-muted-foreground mt-3 text-sm">
          <template v-if="carriedOver.items"
            >Its completion carried over {{ carriedOver.items }} unfinished item(s),
            {{ carriedOver.points }} points. They stay where they went unless you bring them
            back.</template
          ><template v-else>Its completion carried no unfinished work over.</template>
        </p>
        <label v-if="carriedOver.items" class="mt-4 flex items-start gap-2 text-sm">
          <input v-model="pullBack" type="checkbox" class="mt-0.5" />
          <span
            >Bring carried-over work back into this sprint
            <span class="text-muted-foreground block text-xs"
              >Only items still open and still where they were sent; their tasks come with
              them.</span
            ></span
          >
        </label>
        <div class="mt-5 flex justify-end gap-2">
          <button
            type="button"
            class="border-input rounded border px-3 py-2 text-sm"
            @click="reopening = false"
          >
            Cancel</button
          ><button
            class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm"
            :disabled="reopenBusy"
          >
            Reopen sprint
          </button>
        </div>
      </form>
    </div>
    <SprintFormDialog
      v-if="sprint && canManage"
      v-model:open="editingSprint"
      :slug="slug"
      :team-id="teamId"
      :sprint="sprint"
      :sprints="sprintQuery.data.value ?? []"
      :sprint-length-days="team.data.value?.sprintLengthDays ?? 14"
      @saved="invalidate"
    />
    <SprintStartDialog
      v-if="sprint && canManage && sprint.state === 'planned'"
      v-model:open="startOpen"
      :slug="slug"
      :sprint="sprint"
      :sprints="sprintQuery.data.value ?? []"
      :estimation-unit="team.data.value?.estimationUnit ?? 'points'"
      @started="invalidate"
    />
    <RetroStartDialog
      v-if="choosingRetro"
      :open="true"
      :slug="slug"
      :team-id="teamId"
      :sprint-name="choosingRetro.name"
      :starting="startingRetro !== null"
      @update:open="closeRetroChoice"
      @start="(template) => startRetro(choosingRetro!, template)"
    />
  </AppShell>
</template>
