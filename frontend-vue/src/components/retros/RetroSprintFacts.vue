<script setup lang="ts">
import { computed } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import { getSprintReport, getTeamVelocity, type SprintState } from '@/api/sprints'
import { getTeam } from '@/api/teams'
import { retroVelocityComparison } from '@/lib/retro'

/**
 * The sprint's facts beside the board, from the sprint report: what was committed and
 * completed, what came and went mid-sprint, what was carried over or cancelled, and velocity
 * against the team's average. The numbers are the recorded outcome, never today's state of the
 * items, and the queries are the sprint page's own (same keys), so both share one cache and
 * refresh together. While the sprint runs, only what the report already has shows.
 */
const props = defineProps<{
  slug: string
  projectKey: string
  teamId: string
  sprintId: string
  sprintState: SprintState
}>()

const report = useQuery({
  queryKey: computed(() => ['sprint-report', props.slug, props.sprintId, 'sprint']),
  queryFn: () => getSprintReport(props.slug, props.sprintId),
})
const velocity = useQuery({
  // The sprints page's velocity chart reads the same window under the same key.
  queryKey: computed(() => [props.slug, props.teamId, 'sprint', 'velocity']),
  queryFn: () => getTeamVelocity(props.slug, props.teamId, 6),
})
const team = useQuery({
  queryKey: computed(() => ['team', props.slug, props.projectKey, props.teamId]),
  queryFn: () => getTeam(props.slug, props.projectKey, props.teamId),
})

// The report's own state first: it refreshes with the sprint, where the board's copy may lag.
const completed = computed(() => (report.data.value?.state ?? props.sprintState) === 'completed')
const figure = (value: number) => (Math.round(value * 10) / 10).toLocaleString()
const items = (count: number) => (count === 1 ? '1 item' : `${count} items`)

/** Each fact the report has: a label, an item count and points (null when not counted in points). */
const facts = computed(() => {
  const data = report.data.value
  if (!data) return []
  const { outcome } = data
  const rows: { label: string; items: number | null; points: number | null }[] = [
    { label: 'Committed', items: outcome.committedItems, points: outcome.committedPoints },
    { label: 'Completed', items: outcome.completedItems, points: outcome.completedPoints },
    {
      label: 'Added mid-sprint',
      items: data.addedAfterStartItems,
      points: data.addedAfterStartPoints,
    },
    {
      label: 'Removed mid-sprint',
      items: data.removedAfterStartItems,
      points: data.removedAfterStartPoints,
    },
    { label: 'Carried over', items: outcome.carriedOverItems, points: outcome.carriedOverPoints },
    { label: 'Cancelled', items: data.cancelledItems, points: null },
  ]
  // A running sprint has no completed or carried-over outcome yet: those lines wait for it.
  return rows.filter((row) => row.items !== null)
})

// A running sprint has no completed points yet, and is not in the velocity list either.
const comparison = computed(() =>
  retroVelocityComparison(
    props.sprintId,
    report.data.value?.outcome.completedPoints ?? null,
    velocity.data.value?.sprints ?? [],
  ),
)
const versus = computed(() => {
  const { difference } = comparison.value
  if (difference === null) return ''
  if (Math.abs(difference) < 0.05) return 'on the average'
  return difference > 0 ? `${figure(difference)} above` : `${figure(-difference)} below`
})
const inHours = computed(() => team.data.value?.estimationUnit === 'hours')
// A team estimating in hours has no points to show: its zeros are left out, as on the velocity chart.
const showPoints = (points: number | null): points is number =>
  points !== null && (!inHours.value || points !== 0)
// The velocity chart's rule: a team in hours that never counted a point gets a sentence, not zeros.
const hasPoints = computed(() =>
  (velocity.data.value?.sprints ?? []).some(
    (sprint) => sprint.committedPoints > 0 || sprint.completedPoints > 0,
  ),
)
// Until the team is known, neither the points nor the velocity block show, so nothing flashes.
const teamKnown = computed(() => !team.isPending.value)
</script>

<template>
  <aside
    class="border-border rounded-lg border p-4"
    aria-labelledby="retro-facts-title"
    data-testid="retro-sprint-facts"
  >
    <h2 id="retro-facts-title" class="text-sm font-semibold">Sprint facts</h2>
    <p
      v-if="!completed"
      class="text-muted-foreground mt-1 text-xs"
      data-testid="retro-facts-provisional"
    >
      The sprint is still running. Completed and carried-over work are recorded when it completes.
    </p>
    <p v-if="report.isError.value" class="text-destructive mt-3 text-sm">
      The sprint report could not be loaded.
    </p>
    <p v-else-if="report.isPending.value || !teamKnown" class="text-muted-foreground mt-3 text-sm">
      Loading…
    </p>
    <dl v-else class="mt-3 space-y-2 text-sm">
      <div
        v-for="fact in facts"
        :key="fact.label"
        class="flex items-baseline justify-between gap-3"
        data-testid="retro-fact"
      >
        <dt class="text-muted-foreground">{{ fact.label }}</dt>
        <dd class="text-right tabular-nums">
          {{ items(fact.items!) }}
          <span v-if="showPoints(fact.points)" class="text-muted-foreground"
            >· {{ figure(fact.points) }} pts</span
          >
        </dd>
      </div>
    </dl>
    <div
      v-if="teamKnown"
      class="border-border mt-4 border-t pt-3 text-sm"
      data-testid="retro-facts-velocity"
    >
      <h3 class="font-medium">Velocity</h3>
      <p v-if="velocity.isError.value" class="text-destructive mt-1">
        Velocity could not be loaded.
      </p>
      <p v-else-if="inHours && !hasPoints" class="text-muted-foreground mt-1">
        Velocity counts story points, and this team estimates in hours.
      </p>
      <template v-else-if="velocity.data.value">
        <p v-if="comparison.points !== null" class="mt-1">
          <b class="tabular-nums">{{ figure(comparison.points) }} pts</b> completed<template
            v-if="versus"
            >, {{ versus }}</template
          >
        </p>
        <p class="text-muted-foreground mt-1">
          <template v-if="comparison.average !== null">
            Team average
            <b class="text-foreground tabular-nums">{{ figure(comparison.average) }} pts</b> over
            {{
              comparison.sprintCount === 1
                ? '1 other sprint'
                : `${comparison.sprintCount} other sprints`
            }}.
          </template>
          <template v-else>No other completed sprint to compare with yet.</template>
        </p>
      </template>
    </div>
  </aside>
</template>
