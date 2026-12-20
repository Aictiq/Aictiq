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
import { lastDayOf } from '@/lib/sprints'
import { retroPath, teamPath } from '@/router/paths'

/** A team's retrospectives, one per sprint, newest sprint first. */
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
      <ul v-else class="divide-border border-border mt-6 divide-y rounded-lg border">
        <li v-for="retro in list" :key="retro.id">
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
    </main>
  </AppShell>
</template>
