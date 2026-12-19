<script setup lang="ts">
import { computed } from 'vue'
import { useQuery } from '@tanstack/vue-query'
import VChart from 'vue-echarts'

import { getTeamVelocity } from '@/api/sprints'
import type { EstimationUnit } from '@/api/teams'
import { velocityOption } from '@/lib/analytics'

/**
 * Committed against completed points for the team's last six completed sprints, with the
 * average of the last three drawn over them. The numbers are the velocity endpoint's, the same
 * the dashboard widget and the backlog forecast read. Velocity is counted in story points only,
 * so a team that estimates in hours is told that rather than shown a row of zeros.
 */
const props = defineProps<{ slug: string; teamId: string; estimationUnit?: EstimationUnit }>()

const ROLLING = 3
const velocity = useQuery({
  // Under 'sprint' so completing or editing a sprint, which invalidates that key, refreshes it.
  queryKey: computed(() => [props.slug, props.teamId, 'sprint', 'velocity']),
  queryFn: () => getTeamVelocity(props.slug, props.teamId, 6),
})
// The API lists the newest sprint first; a chart reads oldest to newest.
const sprints = computed(() => [...(velocity.data.value?.sprints ?? [])].reverse())
const hasPoints = computed(() =>
  sprints.value.some((sprint) => sprint.committedPoints > 0 || sprint.completedPoints > 0),
)
const option = computed(() => velocityOption(sprints.value, { rollingWindow: ROLLING }))
const figure = (value: number | undefined) => (Math.round((value ?? 0) * 10) / 10).toLocaleString()
</script>

<template>
  <section
    class="border-border mt-6 rounded-lg border p-4"
    aria-labelledby="sprint-velocity-title"
    data-testid="sprint-velocity"
  >
    <div class="flex flex-wrap items-baseline justify-between gap-2">
      <h2 id="sprint-velocity-title" class="font-medium">Velocity</h2>
      <p v-if="sprints.length && hasPoints" class="text-muted-foreground text-sm">
        <b class="text-foreground">{{ figure(velocity.data.value?.averageVelocity) }}</b> points per
        sprint on average · last {{ Math.min(ROLLING, sprints.length) }}:
        <b class="text-foreground">{{ figure(velocity.data.value?.rollingAverageVelocity) }}</b>
      </p>
    </div>
    <p v-if="velocity.isError.value" class="text-destructive mt-3 text-sm">
      Velocity could not be loaded.
    </p>
    <div v-else-if="velocity.isPending.value" class="h-56" aria-hidden="true" />
    <p v-else-if="!sprints.length" class="text-muted-foreground mt-3 text-sm">
      Complete a sprint to see how much the team commits to and delivers.
    </p>
    <p
      v-else-if="!hasPoints && estimationUnit === 'hours'"
      class="text-muted-foreground mt-3 text-sm"
    >
      Velocity counts story points, and this team estimates in hours.
    </p>
    <!-- vue-echarts' own height rule beats a Tailwind class on the chart: size the wrapper. -->
    <div v-else class="mt-2 h-56">
      <VChart :option="option" autoresize aria-label="Velocity of the last completed sprints" />
    </div>
  </section>
</template>
