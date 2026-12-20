<script setup lang="ts">
import { computed, ref } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { CalendarPlus, MessagesSquare, Pencil, Play, Trash2 } from '@lucide/vue'

import { deleteSprint, listSprints, type Sprint } from '@/api/sprints'
import SprintFormDialog from '@/components/sprints/SprintFormDialog.vue'
import SprintStartDialog from '@/components/sprints/SprintStartDialog.vue'
import RetroStartDialog from '@/components/retros/RetroStartDialog.vue'
import SprintVelocityChart from '@/components/sprints/SprintVelocityChart.vue'
import { getTeam, type Team } from '@/api/teams'
import AppShell from '@/components/shell/AppShell.vue'
import { useToast } from '@/composables/useToast'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { useSprintRetros } from '@/composables/useSprintRetros'
import { lastDayOf, sprintDone, sprintPercent } from '@/lib/sprints'

const props = defineProps<{ slug: string; projectKey: string; teamId: string }>()
const client = useQueryClient()
const toast = useToast()
// Someone else's sprint or item change refreshes the list, its progress and the velocity chart.
useProjectRealtime(
  () => props.slug,
  () => props.projectKey,
)
// Each sprint's retro, or a start for an active or completed one that has none yet.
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
const dialogOpen = ref(false)
const editing = ref<Sprint | null>(null)
const starting = ref<Sprint | null>(null)
const startOpen = ref(false)
const team = useQuery<Team>({
  queryKey: computed(() => ['team', props.slug, props.projectKey, props.teamId]),
  queryFn: () => getTeam(props.slug, props.projectKey, props.teamId),
})
const sprints = useQuery({
  queryKey: computed(() => [props.slug, props.teamId, 'sprint', 'sprints']),
  queryFn: () => listSprints(props.slug, props.teamId),
})
const sprintList = computed(() => sprints.data.value ?? [])
const teamName = computed(() => team.data.value?.name ?? 'Team')
// Running sprints is for a project admin or the team lead; everyone else reads them.
const canManage = computed(() => team.data.value?.canManage === true)
// Only one sprint per team runs at a time; offering Start on the others only leads to a 409.
const activeSprintExists = computed(() => sprintList.value.some((x) => x.state === 'active'))

function newForm() {
  editing.value = null
  dialogOpen.value = true
}
function edit(sprint: Sprint) {
  editing.value = sprint
  dialogOpen.value = true
}
function start(sprint: Sprint) {
  starting.value = sprint
  startOpen.value = true
}
async function remove(sprint: Sprint) {
  const planned = sprint.progress.totalItems
  if (
    !window.confirm(
      `Delete ${sprint.name}?` +
        (planned ? ` Its ${planned} planned item(s) go back to the backlog.` : ''),
    )
  )
    return
  try {
    await deleteSprint(props.slug, sprint.id)
    await client.invalidateQueries({ queryKey: [props.slug, props.teamId, 'sprint'] })
    await client.invalidateQueries({ queryKey: [props.slug, props.teamId, 'items', 'backlog'] })
    toast.success(`${sprint.name} deleted.`)
  } catch (error) {
    toast.error(error, 'The sprint could not be deleted.')
  }
}
</script>

<template>
  <AppShell>
    <main class="w-full p-5 sm:p-8">
      <header class="flex flex-wrap items-start justify-between gap-4">
        <div>
          <h1 class="text-xl font-semibold">Sprints</h1>
          <p class="text-muted-foreground text-sm">{{ teamName }}’s sprints, newest first.</p>
        </div>
        <button
          v-if="canManage"
          class="bg-primary text-primary-foreground inline-flex items-center gap-2 rounded-md px-3 py-2 text-sm"
          @click="newForm"
        >
          <CalendarPlus class="size-4" /> New sprint
        </button>
      </header>
      <SprintVelocityChart
        :slug="slug"
        :team-id="teamId"
        :estimation-unit="team.data.value?.estimationUnit"
      />
      <p v-if="sprints.isError.value" class="text-destructive mt-6">Sprints could not be loaded.</p>
      <div v-else class="mt-6 grid gap-4 md:grid-cols-2 xl:grid-cols-3">
        <article
          v-for="sprint in sprintList"
          :key="sprint.id"
          class="border-border rounded-lg border p-4"
        >
          <div class="flex items-start gap-3">
            <RouterLink
              class="min-w-0 flex-1"
              :to="`/o/${slug}/p/${projectKey}/teams/${teamId}/sprints/${sprint.id}`"
              ><h2 class="font-medium hover:underline">{{ sprint.name }}</h2>
              <p class="text-muted-foreground mt-1 line-clamp-2 min-h-10 text-sm">
                {{ sprint.goal || 'No sprint goal set.' }}
              </p></RouterLink
            ><span class="bg-muted rounded px-2 py-0.5 text-xs capitalize">{{ sprint.state }}</span>
          </div>
          <div class="mt-4">
            <div class="text-muted-foreground flex justify-between text-xs">
              <span>{{ sprintDone(sprint).done }}/{{ sprintDone(sprint).total }} done</span
              ><span>{{ sprintPercent(sprint) }}%</span>
            </div>
            <div class="bg-muted mt-1.5 h-2 overflow-hidden rounded">
              <div class="bg-primary h-full" :style="{ width: `${sprintPercent(sprint)}%` }" />
            </div>
          </div>
          <p class="text-muted-foreground mt-3 text-xs">
            {{ sprint.startsOn }} – {{ lastDayOf(sprint.endsOn) }}
            <template v-if="sprint.state !== 'completed'"
              >· {{ sprint.progress.remainingHours }}h remaining</template
            >
          </p>
          <div class="mt-4 flex gap-2">
            <RouterLink
              class="border-input rounded border px-2.5 py-1.5 text-sm"
              :to="`/o/${slug}/p/${projectKey}/teams/${teamId}/sprints/${sprint.id}`"
              >Open</RouterLink
            ><RouterLink
              v-if="retroFor(sprint.id)"
              class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5 text-sm"
              :to="retroLink(retroFor(sprint.id)!.id)"
              ><MessagesSquare class="size-3.5" /> Open retro</RouterLink
            ><button
              v-else-if="mayStartRetro(sprint)"
              class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5 text-sm"
              :disabled="startingRetro !== null"
              @click="chooseRetroTemplate(sprint)"
            >
              <MessagesSquare class="size-3.5" />
              {{ startingRetro === sprint.id ? 'Starting…' : 'Start retro' }}</button
            ><button
              v-if="canManage && sprint.state === 'planned' && !activeSprintExists"
              class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5 text-sm"
              @click="start(sprint)"
            >
              <Play class="size-3.5" /> Start</button
            ><button
              v-if="canManage"
              class="text-muted-foreground ml-auto rounded p-1.5"
              :aria-label="`Edit ${sprint.name}`"
              @click="edit(sprint)"
            >
              <Pencil class="size-4" /></button
            ><button
              v-if="canManage && sprint.state === 'planned'"
              class="text-muted-foreground hover:text-destructive rounded p-1.5"
              :aria-label="`Delete ${sprint.name}`"
              @click="remove(sprint)"
            >
              <Trash2 class="size-4" />
            </button>
          </div>
        </article>
        <p
          v-if="!sprints.isPending.value && !sprintList.length"
          class="text-muted-foreground py-12 text-center md:col-span-2 xl:col-span-3"
        >
          {{
            canManage
              ? 'Create your first sprint to begin planning.'
              : 'No sprints yet. A project admin or the team lead creates them.'
          }}
        </p>
      </div>
    </main>
    <SprintFormDialog
      v-if="canManage"
      v-model:open="dialogOpen"
      :slug="slug"
      :team-id="teamId"
      :sprint="editing"
      :sprints="sprintList"
      :sprint-length-days="team.data.value?.sprintLengthDays ?? 14"
      @saved="client.invalidateQueries({ queryKey: [slug, teamId, 'sprint'] })"
    />
    <SprintStartDialog
      v-if="canManage && starting"
      v-model:open="startOpen"
      :slug="slug"
      :sprint="starting"
      :sprints="sprintList"
      :estimation-unit="team.data.value?.estimationUnit ?? 'points'"
      @started="client.invalidateQueries({ queryKey: [slug, teamId, 'sprint'] })"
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
