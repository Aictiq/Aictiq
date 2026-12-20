<script setup lang="ts">
import { computed } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import { avatarUrl } from '@/api/profile'
import { listRetros, retroPhaseLabels, retrosKey } from '@/api/retros'
import { getTeam, type Team } from '@/api/teams'
import EmptyState from '@/components/common/EmptyState.vue'
import UserAvatar from '@/components/common/UserAvatar.vue'
import AppShell from '@/components/shell/AppShell.vue'
import UiPageState from '@/components/UiPageState.vue'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { lastDayOf, localToday } from '@/lib/sprints'
import { retroPath, teamPath } from '@/router/paths'

/**
 * A team's retrospectives, one per sprint, newest sprint first: the running ones, which open
 * the live board, and the past (Done) ones, which open it read-only. Each counts its open
 * actions from the items as they are now, and the list refetches when an item changes.
 */
const props = defineProps<{ slug: string; projectKey: string; teamId: string }>()
useProjectRealtime(
  () => props.slug,
  () => props.projectKey,
)
const team = useQuery<Team>({
  queryKey: computed(() => ['team', props.slug, props.projectKey, props.teamId]),
  queryFn: () => getTeam(props.slug, props.projectKey, props.teamId),
})
const retros = useQuery({
  queryKey: computed(() => retrosKey(props.slug, props.teamId)),
  queryFn: () => listRetros(props.slug, props.teamId),
})
const list = computed(() => retros.data.value ?? [])
const running = computed(() => list.value.filter((retro) => retro.phase !== 'done'))
const past = computed(() => list.value.filter((retro) => retro.phase === 'done'))

/** The day it was done, in the viewer's time zone. */
const doneOn = (completedAt: string | null) =>
  completedAt ? localToday(new Date(completedAt)) : ''
const actionsText = (count: number, open: number) =>
  count === 0
    ? 'No actions'
    : `${count} action${count === 1 ? '' : 's'}, ${open === 0 ? 'none' : open} still open`
const teamName = computed(() => team.data.value?.name ?? 'Team')
</script>

<template>
  <AppShell>
    <main class="w-full p-5 sm:p-8">
      <header>
        <h1 class="text-xl font-semibold">Retros</h1>
        <p class="text-muted-foreground text-sm">
          {{ teamName }}’s retrospectives, one per sprint, newest first.
        </p>
      </header>
      <UiPageState v-if="retros.isPending.value" state="loading" />
      <UiPageState
        v-else-if="retros.isError.value"
        state="error"
        title="Retros could not be loaded."
      />
      <EmptyState
        v-else-if="!list.length"
        title="No retros yet"
        description="Start one from an active or completed sprint, on the sprints list or the sprint’s page."
      >
        <RouterLink
          class="border-input rounded border px-3 py-1.5 text-sm"
          :to="teamPath(slug, projectKey, teamId, 'sprints')"
          >Go to sprints</RouterLink
        >
      </EmptyState>
      <template v-else>
        <section v-if="running.length" class="mt-6" aria-labelledby="retros-running">
          <h2 id="retros-running" class="text-sm font-semibold">In progress</h2>
          <ul class="divide-border border-border mt-2 divide-y rounded-lg border">
            <li v-for="retro in running" :key="retro.id" data-testid="retro-running">
              <RouterLink
                class="hover:bg-muted/50 flex flex-wrap items-center gap-x-4 gap-y-1 px-4 py-3"
                :to="retroPath(slug, projectKey, teamId, retro.id)"
              >
                <span class="min-w-0 flex-1">
                  <span class="block font-medium">{{ retro.sprintName }}</span>
                  <span class="text-muted-foreground block text-xs"
                    >{{ retro.sprintStartsOn }} – {{ lastDayOf(retro.sprintEndsOn) }}</span
                  >
                </span>
                <span class="bg-muted rounded px-2 py-0.5 text-xs">{{
                  retroPhaseLabels[retro.phase]
                }}</span>
                <span class="text-muted-foreground inline-flex items-center gap-1.5 text-sm">
                  <UserAvatar
                    size="sm"
                    :name="retro.facilitator.displayName"
                    :is-agent="retro.facilitator.isAgent"
                    :src="avatarUrl(retro.facilitator.id, retro.facilitator.avatarKey)"
                  />
                  {{ retro.facilitator.displayName }}
                </span>
                <span class="text-muted-foreground w-40 text-right text-xs">
                  {{ retro.cardCount }} card{{ retro.cardCount === 1 ? '' : 's' }} ·
                  {{ retro.openActionCount }}/{{ retro.actionCount }} actions open
                </span>
              </RouterLink>
            </li>
          </ul>
        </section>
        <section class="mt-8" aria-labelledby="retros-past">
          <h2 id="retros-past" class="text-sm font-semibold">Past retros</h2>
          <p v-if="!past.length" class="text-muted-foreground mt-2 text-sm">
            None yet. A retro shows here once its facilitator moves it to Done.
          </p>
          <ul v-else class="divide-border border-border mt-2 divide-y rounded-lg border">
            <li v-for="retro in past" :key="retro.id" data-testid="retro-past">
              <RouterLink
                class="hover:bg-muted/50 flex flex-wrap items-center gap-x-4 gap-y-1 px-4 py-3"
                :to="retroPath(slug, projectKey, teamId, retro.id)"
              >
                <span class="min-w-0 flex-1">
                  <span class="block font-medium">{{ retro.sprintName }}</span>
                  <span class="text-muted-foreground block text-xs"
                    >{{ retro.sprintStartsOn }} – {{ lastDayOf(retro.sprintEndsOn) }}</span
                  >
                </span>
                <span class="text-muted-foreground text-sm" data-testid="retro-done-on"
                  >Done {{ doneOn(retro.completedAt) }}</span
                >
                <span class="w-48 text-right text-sm" data-testid="retro-actions-open">{{
                  actionsText(retro.actionCount, retro.openActionCount)
                }}</span>
              </RouterLink>
            </li>
          </ul>
        </section>
      </template>
    </main>
  </AppShell>
</template>
