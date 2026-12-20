<script setup lang="ts">
import { computed } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import { getRetroMood, retroMoodKey, retroMoodLabels, retroMoodVotersText } from '@/api/retroMood'

/**
 * The mood check's result once it has closed: the team's average and how many gave each
 * score, never anyone's own. With fewer scores than the server requires, only how many there
 * were.
 */
const props = defineProps<{ slug: string; retroId: string }>()

const query = useQuery({
  queryKey: computed(() => retroMoodKey(props.slug, props.retroId)),
  queryFn: () => getRetroMood(props.slug, props.retroId),
})
const mood = computed(() => query.data.value ?? null)
// Highest score first, as a chart of how the sprint felt reads.
const rows = computed(() => {
  const distribution = mood.value?.distribution
  if (!distribution) return []
  const voters = mood.value?.voters || 1
  return retroMoodLabels
    .map((label, index) => ({
      score: index + 1,
      label,
      count: distribution[index] ?? 0,
      share: ((distribution[index] ?? 0) / voters) * 100,
    }))
    .reverse()
})
</script>

<template>
  <section
    v-if="mood?.enabled && !mood.open"
    class="border-border mt-5 rounded-lg border px-4 py-3 text-sm"
    aria-label="Team mood"
    data-testid="retro-mood-results"
  >
    <template v-if="mood.average !== null">
      <p class="flex flex-wrap items-baseline gap-x-2">
        <span class="font-medium">Team mood</span>
        <span class="text-lg font-semibold tabular-nums" data-testid="retro-mood-average">{{
          mood.average.toFixed(1)
        }}</span>
        <span class="text-muted-foreground">out of 5, from {{ mood.voters }} scores</span>
      </p>
      <ul class="mt-2 max-w-sm space-y-1" aria-label="How many gave each score">
        <li v-for="row in rows" :key="row.score" class="flex items-center gap-2">
          <span class="text-muted-foreground w-16 shrink-0">{{ row.score }} {{ row.label }}</span>
          <span class="bg-muted h-2 flex-1 overflow-hidden rounded-full">
            <span
              class="bg-primary block h-full rounded-full"
              :style="{ width: `${row.share}%` }"
            />
          </span>
          <span class="w-6 text-right tabular-nums">{{ row.count }}</span>
        </li>
      </ul>
    </template>
    <p v-else class="text-muted-foreground" data-testid="retro-mood-hidden">
      Mood check: {{ retroMoodVotersText(mood.voters) }} scored. The result shows only when at least
      {{ mood.minVoters }} people score, so no score can be told apart.
    </p>
  </section>
</template>
