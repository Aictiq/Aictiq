<script setup lang="ts">
import { ChevronDown, ChevronRight, CircleAlert, FolderInput, GripVertical, Plus, X } from '@lucide/vue'
import { keepPreviousData, useQueries, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, watch } from 'vue'
import { RouterLink } from 'vue-router'

import { createItem, getTeamBacklog, moveItem, reparentItem, type BacklogSection, type WorkItem, type WorkItemType } from '@/api/items'
import { getSprintCapacity, getSprintReport, getTeamVelocity, listSprints } from '@/api/sprints'
import { getTeam } from '@/api/teams'
import BulkActionBar from '@/components/common/BulkActionBar.vue'
import ItemTypeIcon from '@/components/common/ItemTypeIcon.vue'
import AssigneeSelect from '@/components/items/AssigneeSelect.vue'
import ItemFilterBar from '@/components/items/ItemFilterBar.vue'
import ItemRowActions from '@/components/items/ItemRowActions.vue'
import ParentPickerDialog from '@/components/items/ParentPickerDialog.vue'
import PrioritySelect from '@/components/items/PrioritySelect.vue'
import StateSelect from '@/components/items/StateSelect.vue'
import AppShell from '@/components/shell/AppShell.vue'
import {
  backlogSections, flattenBacklog, loadCollapsedSections, rankMoveForDrop, saveCollapsedSections, sectionEstimate, sectionExpand,
  type BacklogSectionView,
} from '@/lib/backlog'
import { vNearEnd } from '@/lib/nearEnd'
import { useBulkEdit } from '@/composables/useBulkEdit'
import { useCreateTicket } from '@/composables/useCreateTicket'
import { allowsParent, childTypes, opensOnCreate, requiresParent, typeLabels } from '@/lib/hierarchy'
import { useInlineItemEdits } from '@/composables/useInlineItemEdits'
import { useItemModal } from '@/composables/useItemModal'
import { itemQueryError, useItemQueryParams } from '@/composables/useItemQueryParams'
import { useShortcut } from '@/composables/useShortcuts'
import { useToast } from '@/composables/useToast'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { ConflictError, toApiError } from '@/utils/api'

const props = defineProps<{ slug: string; projectKey: string; teamId: string }>()
const createTicket = useCreateTicket()
const toast = useToast()
const client = useQueryClient()
useProjectRealtime(() => props.slug, () => props.projectKey)
const collapsed = ref(new Set<string>())
const dragging = ref<Set<string> | null>(null)
const edits = useInlineItemEdits({
  slug: () => props.slug,
  projectKey: () => props.projectKey,
  listKey: () => [props.slug, props.teamId, 'items', 'backlog'],
  related: () => [
    [props.slug, props.teamId, 'sprint', 'sprints'],
    [props.slug, props.teamId, 'velocity'],
    ...sprintIds.value.map((id) => ['capacity', props.slug, id, 'sprint']),
  ],
})
// One template for the header and every row, so the columns line up. On narrow screens the
// row controls fold down to their icon or avatar and keep the title its room.
const rowGrid =
  'grid-cols-[minmax(0,1fr)_1.25rem_1.25rem_1.75rem_2.5rem_3rem_3.25rem] sm:grid-cols-[minmax(0,1fr)_7.5rem_7.5rem_9rem_3.5rem_4.5rem_3.5rem]'

const SECTION_PAGE = 50
// The server's per-section cap (MaxBacklogTake).
const SECTION_MAX = 2000
const { filter, search, update } = useItemQueryParams()
const filtered = computed(() => Boolean(filter.value || search.value))
const sectionTake = ref<Partial<Record<BacklogSection, number>>>({})
watch([() => props.teamId, filter, search], () => { sectionTake.value = {} })
// Whole sections fold away (a sprint, or the backlog), remembered per team in this browser.
const collapsedSections = ref(loadCollapsedSections(props.teamId))
watch(() => props.teamId, (teamId) => { collapsedSections.value = loadCollapsedSections(teamId) })
const expand = computed(() => sectionExpand(sectionTake.value, collapsedSections.value))
const backlog = useQuery({
  queryKey: computed(() => [props.slug, props.teamId, 'items', 'backlog', filter.value, search.value, expand.value]),
  queryFn: () => getTeamBacklog(props.slug, props.teamId, { filter: filter.value, q: search.value, take: SECTION_PAGE, expand: expand.value }),
  // Growing a section swaps the query key; keep the current rows on screen meanwhile.
  placeholderData: keepPreviousData,
})
const queryError = computed(() => itemQueryError(backlog.error.value))
const sprints = useQuery({
  queryKey: computed(() => [props.slug, props.teamId, 'sprint', 'sprints']),
  queryFn: () => listSprints(props.slug, props.teamId),
})
const sprintList = computed(() => sprints.data.value ?? [])
const velocity = useQuery({
  queryKey: computed(() => [props.slug, props.teamId, 'velocity']),
  queryFn: () => getTeamVelocity(props.slug, props.teamId),
})
const velocityData = computed(() => velocity.data.value)
const activeSprint = computed(() => sprintList.value.find((s) => s.state === 'active') ?? null)
const team = useQuery({
  queryKey: computed(() => ['team', props.slug, props.projectKey, props.teamId]),
  queryFn: () => getTeam(props.slug, props.projectKey, props.teamId),
})
const estimationUnit = computed(() => team.data.value?.estimationUnit)

type Section = BacklogSectionView
const sections = computed<Section[]>(() => backlogSections(backlog.data.value))
const sprintSections = computed(() => sections.value.filter((section) => section.sprint !== null))
const sprintIds = computed(() => sprintSections.value.map((section) => section.id))
// Capacity per open sprint, from the same query the sprint page uses (its key carries
// 'sprint', so realtime sprint and item events refresh it).
const capacities = useQueries({
  queries: computed(() => sprintIds.value.map((id) => ({
    queryKey: ['capacity', props.slug, id, 'sprint'],
    queryFn: () => getSprintCapacity(props.slug, id),
  }))),
})
const capacityOf = (id: string) => capacities.value[sprintIds.value.indexOf(id)]?.data
// Work that joined the running sprint after it started, from the sprint report's scope log.
const report = useQuery({
  queryKey: computed(() => ['sprint-report', props.slug, activeSprint.value?.id, 'sprint']),
  queryFn: () => getSprintReport(props.slug, activeSprint.value!.id),
  enabled: computed(() => activeSprint.value !== null),
})
const addedMidSprint = computed(() => new Set(
  (report.data.value?.items ?? []).filter((entry) => entry.addedAfterStart && entry.nowInSprintId === activeSprint.value?.id).map((entry) => entry.id),
))
const allItems = computed(() => sections.value.flatMap((section) => section.items))
// The rows in the order they show, so a shift click ranges over what the eye sees.
const visibleItems = computed(() =>
  sections.value.flatMap((section) =>
    collapsedSections.value.has(section.id) ? [] : flattenBacklog(section.items, collapsed.value).map((row) => row.item)),
)
const bulk = useBulkEdit({
  slug: () => props.slug,
  projectKey: () => props.projectKey,
  items: () => visibleItems.value,
  blocked: () => Boolean(itemModal.openKey.value) || createTicket.state.open || moving.value !== null,
})
const selected = bulk.selected
const capacityPercent = (id: string) => {
  const data = capacityOf(id)
  return data?.capacityHours ? Math.round((data.assignedRemainingHours / data.capacityHours) * 100) : 0
}
const round = (value: number) => Math.round(value * 10) / 10

const hasMore = (section: Section) => section.items.length < Math.min(section.count, SECTION_MAX)
function loadMore(section: Section) {
  if (!hasMore(section) || backlog.isFetching.value) return
  sectionTake.value = { ...sectionTake.value, [section.id]: Math.min(section.items.length + SECTION_PAGE, SECTION_MAX) }
}

function invalidate() {
  return Promise.all([
    client.invalidateQueries({ queryKey: [props.slug, props.teamId, 'items', 'backlog'] }),
    client.invalidateQueries({ queryKey: [props.slug, props.teamId, 'sprint', 'sprints'] }),
    client.invalidateQueries({ queryKey: [props.slug, props.teamId, 'velocity'] }),
    client.invalidateQueries({ predicate: (query) => ['capacity', 'sprint-report'].includes(query.queryKey[0] as string) && query.queryKey[1] === props.slug }),
  ])
}
function toggleSection(id: BacklogSection) {
  const next = new Set(collapsedSections.value)
  if (next.has(id)) next.delete(id); else next.add(id)
  collapsedSections.value = next
  saveCollapsedSections(props.teamId, next, sections.value)
}
function toggleCollapsed(id: string) {
  const next = new Set(collapsed.value)
  if (next.has(id)) next.delete(id); else next.add(id)
  collapsed.value = next
}
function toggleSelection(key: string, event: MouseEvent) {
  if (event.shiftKey || event.metaKey || event.ctrlKey) bulk.toggle(key, event.shiftKey)
  else bulk.select(new Set([key]), key)
}
function startDrag(item: WorkItem) {
  dragging.value = selected.value.has(item.key) ? new Set(selected.value) : new Set([item.key])
}
async function dropOn(target: WorkItem | null, section: Section, reparent = false) {
  const keys = dragging.value
  dragging.value = null
  if (!keys?.size) return
  const rank = rankMoveForDrop(section.items, keys, target?.key ?? null)
  try {
    // Move one at a time so each request carries the fresh version returned by the prior
    // one. The server's rank lock makes the sequence atomic with respect to other moves.
    for (const key of keys) {
      const item = allItems.value.find((entry) => entry.key === key)
      if (!item) continue
      await moveItem(props.slug, key, {
        ...rank, teamId: props.teamId, sprintId: section.sprint?.id, removeSprint: section.sprint === null && item.sprintId !== null,
        parentKey: reparent ? target?.key : undefined, version: item.version,
      })
    }
    bulk.clear()
  } catch (error) {
    if (error instanceof ConflictError) toast.info('The backlog changed. Your move was not applied; showing the latest order.')
    else toast.error(error, 'The backlog move could not be saved.')
  } finally {
    await invalidate()
  }
}
// "Move under…": the visible way to re-parent, for one row or every selected row. The
// picker searches the whole project, so a parent outside this team's backlog still counts.
const moving = ref<WorkItem[] | null>(null)
const movingBusy = ref(false)
const movingError = ref<string | null>(null)
const selectedItems = computed(() => allItems.value.filter((item) => selected.value.has(item.key)))
function startMoveUnder(item?: WorkItem) {
  const items = item && !selected.value.has(item.key) ? [item] : selectedItems.value
  if (!items.length) return
  movingError.value = null
  moving.value = items
}
async function moveUnder(parent: WorkItem | null) {
  const items = moving.value
  if (!items?.length || movingBusy.value) return
  movingBusy.value = true
  movingError.value = null
  let moved = 0
  try {
    for (const item of items) {
      if ((parent?.id ?? null) === item.parentId) continue
      await reparentItem(props.slug, item.key, parent?.key ?? null, item.version)
      moved++
    }
    moving.value = null
    bulk.clear()
    const subject = items.length === 1 ? items[0]!.key : `${items.length} items`
    toast.saved(parent ? `${subject} moved under ${parent.key}.` : `${subject} no longer ha${items.length === 1 ? 's' : 've'} a parent.`)
  } catch (error) {
    if (error instanceof ConflictError) movingError.value = 'An item changed meanwhile. Reload and try again.'
    else {
      const problem = toApiError(error)
      movingError.value = Object.values(problem.fieldErrors).flat()[0] ?? problem.problem?.detail ?? problem.title
    }
    if (moved) movingError.value = `${moved} moved, then: ${movingError.value}`
  } finally {
    movingBusy.value = false
    await Promise.all([
      invalidate(),
      client.invalidateQueries({ predicate: (query) => query.queryKey[0] === props.slug && query.queryKey[2] === 'children' }),
    ])
  }
}
function keyboardReorder(event: KeyboardEvent, item: WorkItem, section: Section) {
  if (!event.altKey || (event.key !== 'ArrowUp' && event.key !== 'ArrowDown')) return
  event.preventDefault()
  const index = section.items.findIndex((entry) => entry.key === item.key)
  const offset = event.key === 'ArrowUp' ? -1 : 2
  const neighbour = section.items[index + offset] ?? null
  if (event.key === 'ArrowUp' && !neighbour) return
  dragging.value = new Set([item.key])
  void dropOn(neighbour, section)
}

// Quick add: always on screen, keeps its type and parent between entries so a run of
// stories under one epic is just typing and Enter.
const quickTypes: WorkItemType[] = ['story', 'bug', 'epic', 'feature']
const quickType = ref<WorkItemType>('story')
const quickTitle = ref('')
const quickParentId = ref('')
const quickInput = ref<HTMLInputElement | null>(null)
const saving = ref(false)
const quickParents = computed(() => allItems.value.filter((item) => allowsParent(item.type, quickType.value)))
watch(quickType, () => {
  if (!quickParents.value.some((item) => item.id === quickParentId.value)) quickParentId.value = requiresParent(quickType.value) ? (quickParents.value[0]?.id ?? '') : ''
})
useShortcut('c', () => { if (!itemModal.openKey.value) quickInput.value?.focus() })

// Adding beneath a row opens a draft directly under it.
const childDraft = ref<{ parent: WorkItem; type: WorkItemType; title: string } | null>(null)
const childInput = ref<HTMLInputElement[] | null>(null)
async function startChild(parent: WorkItem) {
  const types = childTypes(parent.type)
  if (!types[0]) return
  childDraft.value = { parent, type: types[0], title: '' }
  if (collapsed.value.has(parent.id)) toggleCollapsed(parent.id)
  await nextTick()
  childInput.value?.[0]?.focus()
}

async function submit(type: WorkItemType, title: string, parentId: string | null) {
  if (!title.trim() || saving.value) return null
  saving.value = true
  try {
    const created = await createItem(props.slug, props.projectKey, { type, title: title.trim(), teamId: props.teamId, parentId })
    toast.success(`${created.key} created.`)
    await invalidate()
    if (opensOnCreate(created.type)) itemModal.open(created.key)
    return created
  } catch (error) {
    toast.error(error, 'The item could not be created.')
    return null
  } finally {
    saving.value = false
  }
}
async function submitQuick() {
  if (requiresParent(quickType.value) && !quickParentId.value) {
    toast.info(`A ${typeLabels[quickType.value].toLowerCase()} needs a parent.`, 'Pick one, or add it from the parent row’s + button.')
    return
  }
  const created = await submit(quickType.value, quickTitle.value, quickParentId.value || null)
  if (created) {
    quickTitle.value = ''
    if (!opensOnCreate(created.type)) quickInput.value?.focus()
  }
}
async function submitChild() {
  const draft = childDraft.value
  if (!draft) return
  const created = await submit(draft.type, draft.title, draft.parent.id)
  if (created) {
    draft.title = ''
    if (!opensOnCreate(created.type)) childInput.value?.[0]?.focus()
  }
}

const childTypeNames = (item: WorkItem) => childTypes(item.type).map((type) => typeLabels[type].toLowerCase()).join(' / ')

// A real link, so middle-click and copy-link still give the item's own page; a plain click opens
// it over the backlog instead.
const itemLink = (item: WorkItem) => `/o/${props.slug}/p/${props.projectKey}/items/${item.key}`
const itemModal = useItemModal()
function openItem(event: MouseEvent, item: WorkItem) {
  if (event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return
  event.preventDefault()
  itemModal.open(item.key)
}
const estimate = (item: WorkItem) => item.points ?? (item.rollup.totalCount ? item.rollup.pointsTotal : null)
const remaining = (item: WorkItem) => item.remainingHours ?? (item.rollup.totalCount ? item.rollup.remainingHours : null)
</script>

<template>
  <AppShell>
    <section class="grid w-full gap-6 px-5 py-8 lg:grid-cols-[minmax(0,1fr)_18rem]">
      <div class="min-w-0">
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div>
            <h1 class="text-xl font-semibold">Backlog</h1>
            <p class="text-muted-foreground text-sm">Plan, rank and shape your team’s upcoming work.</p>
          </div>
          <button
            type="button"
            class="bg-primary text-primary-foreground inline-flex h-9 items-center gap-1.5 rounded-md px-3 text-sm"
            data-testid="backlog-create-ticket"
            @click="createTicket.open(props.projectKey, { teamId: props.teamId })"
          >
            <Plus class="size-4" /> Create ticket
          </button>
        </div>

        <form class="border-border bg-card mt-5 flex flex-wrap items-center gap-2 rounded-lg border p-2" aria-label="Quick add" @submit.prevent="submitQuick">
          <label class="sr-only" for="quick-type">Type</label>
          <select id="quick-type" v-model="quickType" class="border-input bg-background h-9 rounded-md border px-2 text-sm">
            <option v-for="type in quickTypes" :key="type" :value="type">{{ typeLabels[type] }}</option>
          </select>
          <label class="sr-only" for="quick-title">Title</label>
          <input
            id="quick-title" ref="quickInput" v-model="quickTitle" class="border-input bg-background h-9 min-w-48 flex-1 rounded-md border px-3 text-sm"
            :placeholder="`Add a ${typeLabels[quickType].toLowerCase()}… (press c)`" autocomplete="off" maxlength="500"
          >
          <label class="sr-only" for="quick-parent">Parent</label>
          <select id="quick-parent" v-model="quickParentId" class="border-input bg-background h-9 max-w-56 rounded-md border px-2 text-sm" :disabled="quickType === 'epic'">
            <option v-if="!requiresParent(quickType)" value="">No parent</option>
            <option v-for="parent in quickParents" :key="parent.id" :value="parent.id">{{ parent.key }} · {{ parent.title }}</option>
          </select>
          <button class="bg-primary text-primary-foreground inline-flex h-9 items-center gap-1.5 rounded-md px-3 text-sm disabled:opacity-50" :disabled="saving || !quickTitle.trim()">
            <Plus class="size-4" /> Add
          </button>
        </form>

        <ItemFilterBar
          class="mt-3"
          :filter="filter"
          :search="search"
          :error="queryError"
          @update:filter="update({ f: $event })"
          @update:search="update({ q: $event })"
        />

        <BulkActionBar
          v-if="selectedItems.length" class="mt-3" :slug="slug" :project-key="projectKey" :items="selectedItems" :team-id="teamId"
          :apply="bulk.apply" :disabled="!edits.canEdit.value" data-testid="backlog-selection" @clear="bulk.clear"
        >
          <button
            type="button" class="bg-background hover:bg-muted inline-flex h-8 items-center gap-1.5 rounded-md border px-2.5 disabled:opacity-50"
            :disabled="!edits.canEdit.value || selectedItems.some((item) => item.type === 'epic')"
            :title="selectedItems.some((item) => item.type === 'epic') ? 'Epics cannot have a parent' : undefined"
            data-testid="backlog-move-under" @click="startMoveUnder()"
          >
            <FolderInput class="size-4" aria-hidden="true" /> Move under…
          </button>
        </BulkActionBar>
        <ParentPickerDialog
          :open="moving !== null" :slug="slug" :project-key="projectKey" :items="moving ?? []" :busy="movingBusy" :error="movingError"
          @update:open="(open: boolean) => { if (!open) moving = null }" @pick="moveUnder"
        />

        <p v-if="backlog.isError.value && !queryError" class="text-destructive mt-6 text-sm">The backlog could not be loaded.</p>
        <p v-else-if="backlog.isPending.value" class="text-muted-foreground mt-6 text-sm">Loading backlog…</p>

        <section
          v-for="section in sections" :key="section.id" class="border-border mt-5 overflow-hidden rounded-lg border" :aria-label="section.title"
          :data-backlog-section="section.id"
        >
          <!-- The section's bar is a drop target too, so a folded sprint still takes work. -->
          <header
            class="bg-muted/40 text-muted-foreground flex flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2 text-xs"
            :class="!collapsedSections.has(section.id) && 'border-b'" @dragover.prevent @drop.prevent="dropOn(null, section)"
          >
            <button
              type="button" class="text-foreground hover:bg-background -ml-1 inline-flex items-center gap-1 rounded px-1 py-0.5"
              :aria-expanded="!collapsedSections.has(section.id)" :aria-controls="`backlog-section-${section.id}`"
              :data-testid="`toggle-section-${section.id}`" @click="toggleSection(section.id)"
            >
              <ChevronRight v-if="collapsedSections.has(section.id)" class="size-4" aria-hidden="true" /><ChevronDown v-else class="size-4" aria-hidden="true" />
              <strong class="text-sm">{{ section.title }}</strong>
            </button>
            <span>{{ section.hint }}<template v-if="section.dates"> · {{ section.dates }}</template></span>
            <span class="ml-auto flex flex-wrap items-center gap-x-2" :data-testid="`section-summary-${section.id}`">
              <span>{{ section.count }} {{ section.count === 1 ? 'item' : 'items' }}</span>
              <span>· {{ sectionEstimate(section, estimationUnit) }}</span>
              <span
                v-if="section.sprint && capacityOf(section.id)" :class="capacityPercent(section.id) > 100 && 'text-destructive font-medium'"
                :title="`Remaining hours assigned in ${section.title}, against the team's capacity for it`"
              >· {{ round(capacityOf(section.id)!.assignedRemainingHours) }}/{{ round(capacityOf(section.id)!.capacityHours) }} h capacity ({{ capacityPercent(section.id) }}%)</span>
            </span>
          </header>
          <div v-if="!collapsedSections.has(section.id)" :id="`backlog-section-${section.id}`">
            <div class="text-muted-foreground grid gap-2 border-b px-3 py-1.5 text-xs font-medium" :class="rowGrid" aria-hidden="true">
              <span /><span><span class="hidden sm:inline">State</span></span><span><span class="hidden sm:inline">Priority</span></span><span><span class="hidden sm:inline">Assignee</span></span>
              <span>Points</span><span class="truncate">Remaining</span><span />
            </div>
            <template v-for="row in flattenBacklog(section.items, collapsed)" :key="row.item.id">
              <div
                class="hover:bg-accent/60 group grid cursor-pointer items-center gap-2 border-b px-3 py-1.5 text-sm"
                :class="[rowGrid, selected.has(row.item.key) && 'bg-accent']" :data-backlog-row="row.item.key" draggable="true" tabindex="0"
                @click="toggleSelection(row.item.key, $event)" @mousedown="$event.shiftKey && $event.preventDefault()" @keydown="keyboardReorder($event, row.item, section)"
                @dragstart="startDrag(row.item)" @dragover.prevent @drop.prevent="dropOn(row.item, section, $event.altKey)"
              >
                <div class="flex min-w-0 items-center gap-1.5" :style="{ paddingLeft: `${row.depth * 22}px` }">
                  <input
                    type="checkbox" class="accent-primary size-4 flex-none cursor-pointer" :checked="selected.has(row.item.key)"
                    :aria-label="`Select ${row.item.key}`" :aria-describedby="bulk.failures.value.has(row.item.key) ? `bulk-failure-${row.item.key}` : undefined"
                    :data-testid="`select-${row.item.key}`" @click.stop="bulk.toggle(row.item.key, $event.shiftKey)"
                  >
                  <GripVertical class="text-muted-foreground/60 size-4 flex-none" />
                  <button v-if="row.hasChildren" class="text-muted-foreground rounded p-0.5" :aria-label="collapsed.has(row.item.id) ? `Expand ${row.item.key}` : `Collapse ${row.item.key}`" @click.stop="toggleCollapsed(row.item.id)">
                    <ChevronRight v-if="collapsed.has(row.item.id)" class="size-4" /><ChevronDown v-else class="size-4" />
                  </button>
                  <span v-else class="w-5 flex-none" />
                  <ItemTypeIcon :type="row.item.type" />
                  <RouterLink :to="itemLink(row.item)" class="text-muted-foreground hover:text-foreground flex-none font-mono text-xs" @click.stop="openItem($event, row.item)">{{ row.item.key }}</RouterLink>
                  <RouterLink :to="itemLink(row.item)" class="truncate font-medium hover:underline" @click.stop="openItem($event, row.item)">{{ row.item.title }}</RouterLink>
                  <span
                    v-if="section.sprint?.state === 'active' && addedMidSprint.has(row.item.id)"
                    class="flex-none rounded border border-amber-500/50 bg-amber-500/10 px-1.5 text-[11px] text-amber-700 dark:text-amber-300"
                    title="Added after the sprint started" :data-testid="`mid-sprint-${row.item.key}`"
                  >added mid-sprint</span>
                  <button
                    v-if="childTypes(row.item.type).length" class="text-muted-foreground hover:text-foreground hover:bg-background ml-auto flex-none rounded p-1 opacity-60 group-hover:opacity-100"
                    :title="`Add ${childTypeNames(row.item)} to ${row.item.key}`"
                    :aria-label="`Add child to ${row.item.key}`" @click.stop="startChild(row.item)"
                  ><Plus class="size-3.5" /></button>
                </div>
                <StateSelect
                  class="w-full" :model-value="row.item.stateId" :states="edits.statesFor(row.item)" :fallback-name="row.item.stateCategory"
                  :label="`State of ${row.item.key}`" :disabled="!edits.canEdit.value || edits.isBusy(row.item)" collapse
                  @change="edits.changeState(row.item, $event)"
                />
                <PrioritySelect
                  class="w-full" :model-value="row.item.priority" :label="`Priority of ${row.item.key}`"
                  :disabled="!edits.canEdit.value || edits.isBusy(row.item)" collapse
                  @change="edits.changePriority(row.item, $event)"
                />
                <AssigneeSelect
                  class="w-full" :model-value="row.item.assigneeId" :members="edits.members.value" :label="`Assignee for ${row.item.key}`"
                  :disabled="!edits.canEdit.value || edits.isBusy(row.item) || edits.membersLoading.value" collapse
                  @change="edits.changeAssignee(row.item, $event)"
                />
                <span class="text-muted-foreground">{{ estimate(row.item) ?? '-' }}</span>
                <span class="text-muted-foreground">{{ remaining(row.item) ?? '-' }}</span>
                <ItemRowActions
                  :item-key="row.item.key" :busy="edits.isBusy(row.item)" :can-duplicate="edits.canEdit.value"
                  :can-move="edits.canEdit.value && row.item.type !== 'epic'"
                  class="opacity-60 group-hover:opacity-100 focus-within:opacity-100"
                  @copy-link="edits.copyLink(row.item)" @duplicate="edits.duplicate(row.item)" @move-under="startMoveUnder(row.item)"
                />
                <p
                  v-if="bulk.failures.value.has(row.item.key)" :id="`bulk-failure-${row.item.key}`" :data-testid="`bulk-failure-${row.item.key}`"
                  class="text-destructive col-span-full inline-flex items-center gap-1 text-xs" :style="{ paddingLeft: `${row.depth * 22 + 22}px` }"
                >
                  <CircleAlert class="size-3.5 flex-none" aria-hidden="true" />{{ bulk.failures.value.get(row.item.key) }}
                </p>
              </div>
              <form
                v-if="childDraft?.parent.id === row.item.id" class="bg-muted/30 flex items-center gap-2 border-b px-3 py-2"
                :style="{ paddingLeft: `${(row.depth + 1) * 22 + 36}px` }" :aria-label="`Add child to ${row.item.key}`"
                @submit.prevent="submitChild" @keydown.esc="childDraft = null"
              >
                <select v-model="childDraft.type" class="border-input bg-background h-8 rounded-md border px-2 text-sm" aria-label="Child type">
                  <option v-for="type in childTypes(row.item.type)" :key="type" :value="type">{{ typeLabels[type] }}</option>
                </select>
                <input ref="childInput" v-model="childDraft.title" class="border-input bg-background h-8 min-w-0 flex-1 rounded-md border px-3 text-sm" :placeholder="`New ${typeLabels[childDraft.type].toLowerCase()} in ${row.item.key}`" maxlength="500" autocomplete="off">
                <button class="bg-primary text-primary-foreground h-8 rounded-md px-3 text-sm disabled:opacity-50" :disabled="saving || !childDraft.title.trim()">Add</button>
                <button type="button" class="text-muted-foreground hover:text-foreground rounded p-1" aria-label="Cancel" @click="childDraft = null"><X class="size-4" /></button>
              </form>
            </template>
            <div
              v-if="hasMore(section)" :key="`more-${section.id}-${section.items.length}`" v-near-end="() => loadMore(section)"
              class="text-muted-foreground border-b px-3 py-2 text-center text-xs"
            >
              <button type="button" class="hover:text-foreground" :disabled="backlog.isFetching.value" @click="loadMore(section)">
                {{ backlog.isFetching.value ? 'Loading…' : `Show more (${section.count - section.items.length} more)` }}
              </button>
            </div>
            <div class="text-muted-foreground px-3 py-3 text-center text-xs" @dragover.prevent @drop.prevent="dropOn(null, section)">
              <template v-if="section.items.length">Drop here to move to the end of {{ section.title }}</template>
              <template v-else-if="filtered">Nothing in {{ section.title }} matches the filter.</template>
              <template v-else-if="section.sprint">Nothing planned yet. Drag items here to plan them into {{ section.title }}.</template>
              <template v-else>The backlog is empty. Use the bar above to add the first item.</template>
            </div>
          </div>
        </section>
        <p v-if="sections.length" class="text-muted-foreground mt-3 text-xs">+ on a row adds a child · Ctrl-click or a checkbox selects several (Shift for a range, Esc clears), then edit them all from the bar or “Move under…” sets their parent (or hold Alt while dropping onto a row) · Alt+↑/↓ reorders the focused item</p>
      </div>
      <aside class="space-y-4">
        <div class="border-border rounded-lg border p-4">
          <h2 class="font-medium">Sprint planning</h2>
          <p v-if="activeSprint" class="text-muted-foreground mt-1 text-sm">
            {{ activeSprint.name }}: {{ activeSprint.progress.pointsDone }}/{{ activeSprint.progress.pointsTotal }} pts done
          </p>
          <ul v-if="sprintSections.length" class="mt-3 space-y-3 text-sm" data-testid="backlog-capacity">
            <li v-for="section in sprintSections" :key="section.id">
              <div class="flex justify-between gap-2">
                <span class="truncate">{{ section.title }}</span>
                <strong :class="capacityPercent(section.id) > 100 && 'text-destructive'">{{ capacityOf(section.id) ? `${capacityPercent(section.id)}%` : '-' }}</strong>
              </div>
              <div class="bg-muted mt-1 h-2 overflow-hidden rounded">
                <div class="h-full" :class="capacityPercent(section.id) > 100 ? 'bg-destructive' : 'bg-primary'" :style="{ width: `${Math.min(capacityPercent(section.id), 100)}%` }" />
              </div>
              <p class="text-muted-foreground mt-0.5 text-xs">
                {{ section.hint }} · {{ sectionEstimate(section, estimationUnit) }}<template v-if="capacityOf(section.id)"> · {{ round(capacityOf(section.id)!.capacityHours) }} h capacity</template>
              </p>
            </li>
          </ul>
          <p v-else class="text-muted-foreground mt-3 text-sm">Plan a sprint to see its capacity.</p>
        </div>
        <div class="border-border rounded-lg border p-4">
          <h2 class="font-medium">Velocity forecast</h2>
          <p class="text-muted-foreground mt-2 text-sm">Average {{ velocityData?.averageVelocity ?? 0 }} points/sprint</p>
          <p v-if="velocityData?.forecast" class="text-muted-foreground text-sm">Next scope {{ velocityData.forecast.scopePoints }} pts · forecast {{ velocityData.forecast.velocity }} pts</p>
        </div>
      </aside>
    </section>
  </AppShell>
</template>
