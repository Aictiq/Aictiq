<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { UserRoundCog } from '@lucide/vue'
import { useRouter } from 'vue-router'

import { avatarUrl } from '@/api/profile'
import {
  getRetro,
  retroKey,
  retrosKey,
  type RetroBoard,
  type RetroReadOnlyReason,
} from '@/api/retros'
import UserAvatar from '@/components/common/UserAvatar.vue'
import RetroColumnsEditor from '@/components/retros/RetroColumnsEditor.vue'
import RetroFacilitatorDialog from '@/components/retros/RetroFacilitatorDialog.vue'
import RetroPhaseBar from '@/components/retros/RetroPhaseBar.vue'
import RetroTimer from '@/components/retros/RetroTimer.vue'
import AppShell from '@/components/shell/AppShell.vue'
import UiPageState from '@/components/UiPageState.vue'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { useServerClock } from '@/composables/useServerClock'
import { retroPath, teamPath } from '@/router/paths'
import { ApiError } from '@/utils/api'

/**
 * One sprint's retrospective. Every control here follows `retro.viewer`, which the server
 * works out per person; the board itself only ever shows what the server sent this viewer.
 */
const props = defineProps<{ slug: string; projectKey: string; teamId: string; retroId: string }>()
const client = useQueryClient()
const router = useRouter()
// Another person's change (a phase, a hand-off, a card) refetches the board within a second.
useProjectRealtime(
  () => props.slug,
  () => props.projectKey,
)
const handOffOpen = ref(false)
const serverClock = useServerClock()

const query = useQuery({
  queryKey: computed(() => retroKey(props.slug, props.retroId)),
  // Each load is also a reading of the server's clock, which the timer counts down on.
  queryFn: async () => {
    const sentAt = Date.now()
    const board = await getRetro(props.slug, props.retroId)
    serverClock.sample(board.serverNow, sentAt, Date.now())
    return board
  },
})
const retro = computed(() => query.data.value ?? null)
// A link can name the wrong team or project (the retro's id is what finds it): move to the
// retro's own address, so the rail, the breadcrumbs and the realtime group are its project's.
watch(retro, (board) => {
  if (board && (board.teamId !== props.teamId || board.projectKey !== props.projectKey))
    void router.replace(retroPath(props.slug, board.projectKey, board.teamId, board.id))
})
const notFound = computed(
  () => query.error.value instanceof ApiError && query.error.value.status === 404,
)

const readOnlyText: Record<Exclude<RetroReadOnlyReason, 'none'>, string> = {
  archived: 'This project is archived, so its retros are read-only.',
  orgReadOnly: 'This organization is read-only, so its retros cannot change.',
  done: 'This retro is done. What it recorded stays as it is.',
}
const readOnly = computed(() => {
  const reason = retro.value?.viewer.readOnlyReason
  return reason && reason !== 'none' ? readOnlyText[reason] : null
})
const waiting = computed(() =>
  retro.value?.viewer.isFacilitator
    ? 'You are facilitating. The board opens once you start the retro.'
    : `${retro.value?.facilitator.displayName ?? 'The facilitator'} is preparing the retro. The board opens once they start it.`,
)
// Preparing is the facilitator's, and only while the retro can still change.
const preparing = computed(
  () =>
    retro.value?.phase === 'setup' &&
    retro.value.viewer.isFacilitator &&
    retro.value.viewer.canParticipate,
)

function changed(updated: RetroBoard) {
  client.setQueryData(retroKey(props.slug, props.retroId), updated)
  void client.invalidateQueries({ queryKey: retrosKey(props.slug, props.teamId) })
}
</script>

<template>
  <AppShell>
    <main class="w-full p-5 sm:p-8">
      <UiPageState
        v-if="notFound"
        state="empty"
        title="Retro not found"
        description="It does not exist, or you cannot see the project it belongs to."
      />
      <UiPageState
        v-else-if="query.isError.value"
        state="error"
        title="The retro could not be loaded."
      />
      <UiPageState v-else-if="!retro" state="loading" />
      <template v-else>
        <header class="flex flex-wrap items-start justify-between gap-4">
          <div>
            <RouterLink
              class="text-muted-foreground text-sm hover:underline"
              :to="teamPath(slug, projectKey, teamId, 'retros')"
              >Retros</RouterLink
            >
            <h1 class="mt-1 text-xl font-semibold">Retro: {{ retro.sprintName }}</h1>
            <p class="text-muted-foreground mt-1 text-sm">
              <RouterLink
                class="hover:underline"
                :to="`${teamPath(slug, projectKey, teamId, 'sprints')}/${retro.sprintId}`"
                >Open the sprint</RouterLink
              >
              <template v-if="retro.isAnonymous"> · Anonymous cards</template>
            </p>
          </div>
          <div class="flex flex-col items-end gap-2 text-sm">
            <span class="inline-flex items-center gap-1.5" data-testid="retro-facilitator">
              <span class="text-muted-foreground">Facilitator</span>
              <UserAvatar
                size="sm"
                :name="retro.facilitator.displayName"
                :is-agent="retro.facilitator.isAgent"
                :src="avatarUrl(retro.facilitator.id, retro.facilitator.avatarKey)"
              />
              {{ retro.facilitator.displayName }}
            </span>
            <button
              v-if="retro.viewer.canHandOff"
              class="border-input inline-flex items-center gap-1 rounded border px-2.5 py-1.5"
              @click="handOffOpen = true"
            >
              <UserRoundCog class="size-4" /> Hand off
            </button>
          </div>
        </header>
        <div class="mt-4 flex flex-wrap items-center justify-between gap-3">
          <RetroPhaseBar :slug="slug" :retro="retro" @changed="changed" @stale="query.refetch()" />
          <RetroTimer :slug="slug" :retro="retro" @changed="changed" @stale="query.refetch()" />
        </div>
        <p
          v-if="readOnly"
          role="status"
          class="bg-muted text-muted-foreground mt-5 rounded-md px-3 py-2 text-sm"
        >
          {{ readOnly }}
        </p>
        <section
          class="border-border mt-6 rounded-lg border border-dashed"
          aria-label="Retro board"
          data-testid="retro-board"
        >
          <RetroColumnsEditor
            v-if="preparing"
            :slug="slug"
            :retro="retro"
            @changed="changed"
            @stale="query.refetch()"
          />
          <template v-else>
            <UiPageState
              v-if="retro.phase === 'setup'"
              state="empty"
              title="Getting ready"
              :description="waiting"
            />
            <div class="overflow-x-auto p-4">
              <div
                class="grid gap-3"
                :style="{
                  gridTemplateColumns: `repeat(${retro.columns.length}, minmax(12rem, 1fr))`,
                }"
              >
                <section
                  v-for="column in retro.columns"
                  :key="column.id"
                  class="bg-muted/40 rounded-lg p-3"
                  :aria-label="column.name"
                  data-testid="retro-column"
                >
                  <h2 class="flex items-baseline justify-between gap-2 text-sm font-semibold">
                    <span class="break-words">{{ column.name }}</span>
                    <span
                      v-if="retro.phase !== 'setup'"
                      class="text-muted-foreground text-xs font-normal"
                      >{{ column.cardCount }}</span
                    >
                  </h2>
                  <p
                    v-if="retro.phase !== 'setup' && !column.cards.length"
                    class="text-muted-foreground mt-3 text-xs"
                  >
                    No cards yet.
                  </p>
                </section>
              </div>
            </div>
          </template>
        </section>
      </template>
    </main>
    <RetroFacilitatorDialog
      v-if="retro?.viewer.canHandOff"
      v-model:open="handOffOpen"
      :slug="slug"
      :project-key="projectKey"
      :retro="retro"
      @handed="changed"
      @stale="query.refetch()"
    />
  </AppShell>
</template>
