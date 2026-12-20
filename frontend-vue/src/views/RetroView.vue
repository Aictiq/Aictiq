<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { UserRoundCog } from '@lucide/vue'
import { useRouter } from 'vue-router'

import { avatarUrl } from '@/api/profile'
import {
  getRetro,
  listRetroActions,
  retroActionsKey,
  retroKey,
  retrosKey,
  type RetroBoard,
  type RetroReadOnlyReason,
} from '@/api/retros'
import UserAvatar from '@/components/common/UserAvatar.vue'
import RetroActionDialog from '@/components/retros/RetroActionDialog.vue'
import RetroActionsPanel from '@/components/retros/RetroActionsPanel.vue'
import RetroCardsBoard from '@/components/retros/RetroBoard.vue'
import RetroColumnsEditor from '@/components/retros/RetroColumnsEditor.vue'
import RetroDiscussList from '@/components/retros/RetroDiscussList.vue'
import RetroExportLinks from '@/components/retros/RetroExportLinks.vue'
import RetroSummaryLinks from '@/components/retros/RetroSummaryLinks.vue'
import RetroFacilitatorDialog from '@/components/retros/RetroFacilitatorDialog.vue'
import RetroMoodPrompt from '@/components/retros/RetroMoodPrompt.vue'
import RetroMoodResults from '@/components/retros/RetroMoodResults.vue'
import RetroPhaseBar from '@/components/retros/RetroPhaseBar.vue'
import RetroPreviousActions from '@/components/retros/RetroPreviousActions.vue'
import RetroPrivacySettings from '@/components/retros/RetroPrivacySettings.vue'
import RetroSprintFacts from '@/components/retros/RetroSprintFacts.vue'
import RetroTimer from '@/components/retros/RetroTimer.vue'
import RetroVoteLimits from '@/components/retros/RetroVoteLimits.vue'
import { Badge } from '@/components/ui/badge'
import AppShell from '@/components/shell/AppShell.vue'
import UiPageState from '@/components/UiPageState.vue'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { useServerClock } from '@/composables/useServerClock'
import { canRecordRetroActions, retroVotesLeftText, type RetroRankedEntry } from '@/lib/retro'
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
    const started = serverClock.begin()
    const board = await getRetro(props.slug, props.retroId)
    serverClock.sample(board.serverNow, started)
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
// This retro's actions (from Discuss on) and the previous retro's open ones (in every phase).
// The key carries `items`, so a change to an action's item elsewhere (its state, its owner)
// refreshes the list too.
const actions = useQuery({
  queryKey: computed(() => retroActionsKey(props.slug, props.retroId)),
  queryFn: () => listRetroActions(props.slug, props.retroId),
})
const canRecord = computed(() => !!retro.value && canRecordRetroActions(retro.value))
const actionSource = ref<RetroRankedEntry | null>(null)
const actionOpen = ref(false)
function makeAction(entry: RetroRankedEntry) {
  actionSource.value = entry
  actionOpen.value = true
}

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

// Hiding only matters until the cards are revealed.
const hidingCards = computed(
  () =>
    !!retro.value?.hideCardsWhileWriting &&
    (retro.value.phase === 'setup' || retro.value.phase === 'write'),
)
const writingHint = computed(() =>
  retro.value?.hideCardsWhileWriting
    ? 'Write your cards. Everyone else sees only how many there are until the facilitator reveals them.'
    : 'Write your cards. Everyone sees them as they are written.',
)

const votingHint = computed(() => {
  const most = retro.value?.voting.maxPerTarget ?? 0
  return `Vote for what you most want to discuss, up to ${most === 1 ? '1 vote' : `${most} votes`} on one card or group. Totals show once voting ends.`
})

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
            </p>
            <p v-if="retro.isAnonymous || hidingCards" class="mt-2 flex flex-wrap gap-1.5">
              <Badge v-if="retro.isAnonymous" variant="secondary" data-testid="retro-anonymous"
                >Anonymous cards</Badge
              >
              <Badge v-if="hidingCards" variant="outline" data-testid="retro-hidden-badge"
                >Cards hidden while writing</Badge
              >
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
            <!-- From Discuss on: before it, cards are still hidden or moving and votes uncounted. -->
            <RetroExportLinks
              v-if="retro.phase === 'discuss' || retro.phase === 'done'"
              :slug="slug"
              :retro-id="retro.id"
            />
            <!-- Written to the wiki once the retro is done; the facilitator may rewrite it. -->
            <RetroSummaryLinks
              v-if="retro.phase === 'done'"
              :slug="slug"
              :project-key="retro.projectKey"
              :retro-id="retro.id"
              :can-update="retro.viewer.isFacilitator && retro.viewer.readOnlyReason === 'done'"
              :completed-at="retro.completedAt"
              :server-now="retro.serverNow"
            />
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
        <!-- The mood check: scored while it is open, its result once grouping starts. -->
        <RetroMoodPrompt
          v-if="retro.moodCheck && (retro.phase === 'setup' || retro.phase === 'write')"
          :slug="slug"
          :retro="retro"
        />
        <RetroMoodResults v-else-if="retro.moodCheck" :slug="slug" :retro-id="retro.id" />
        <!-- The facts sit beside the board on a wide screen and under it on a narrow one. -->
        <div class="grid gap-6 2xl:grid-cols-[minmax(0,1fr)_17rem]">
          <div class="min-w-0">
            <RetroPreviousActions
              :slug="slug"
              :project-key="retro.projectKey"
              :team-id="retro.teamId"
              :previous-retro="actions.data.value?.previousRetro ?? null"
              :actions="actions.data.value?.previous ?? []"
              :error="actions.isError.value"
            />
            <section
              class="border-border mt-6 rounded-lg border border-dashed"
              aria-label="Retro board"
              data-testid="retro-board"
            >
              <template v-if="preparing">
                <RetroPrivacySettings
                  :slug="slug"
                  :retro="retro"
                  @changed="changed"
                  @stale="query.refetch()"
                />
                <RetroVoteLimits
                  :slug="slug"
                  :retro="retro"
                  @changed="changed"
                  @stale="query.refetch()"
                />
                <RetroColumnsEditor
                  :slug="slug"
                  :retro="retro"
                  @changed="changed"
                  @stale="query.refetch()"
                />
              </template>
              <template v-else-if="retro.ranking">
                <RetroDiscussList
                  :slug="slug"
                  :retro="retro"
                  :actions="actions.data.value?.actions ?? []"
                  :can-record="canRecord"
                  @action="makeAction"
                />
                <RetroActionsPanel
                  :slug="slug"
                  :project-key="retro.projectKey"
                  :retro="retro"
                  :actions="actions.data.value?.actions ?? []"
                  :loading="actions.isPending.value"
                  :can-edit="canRecord"
                />
              </template>
              <template v-else>
                <UiPageState
                  v-if="retro.phase === 'setup'"
                  state="empty"
                  title="Getting ready"
                  :description="waiting"
                />
                <p
                  v-if="retro.phase === 'write' && retro.viewer.canParticipate"
                  class="text-muted-foreground px-4 pt-4 text-sm"
                  data-testid="retro-writing-hint"
                >
                  {{ writingHint }}
                </p>
                <p
                  v-if="retro.phase === 'group' && retro.viewer.canParticipate"
                  class="text-muted-foreground px-4 pt-4 text-sm"
                  data-testid="retro-grouping-hint"
                >
                  Drag a card onto a related card in the same column to group them, or use its
                  “Group with” menu. Drop a grouped card on free space in its column to take it out.
                </p>
                <p
                  v-if="retro.phase === 'vote' && retro.voting.remaining !== null"
                  class="flex flex-wrap items-baseline justify-between gap-2 px-4 pt-4 text-sm"
                  data-testid="retro-voting-hint"
                >
                  <span class="text-muted-foreground">{{ votingHint }}</span>
                  <span class="font-medium" role="status" data-testid="retro-votes-left">{{
                    retroVotesLeftText(retro.voting.remaining)
                  }}</span>
                </p>
                <RetroCardsBoard
                  :slug="slug"
                  :retro="retro"
                  @changed="changed"
                  @stale="query.refetch()"
                />
              </template>
            </section>
          </div>
          <RetroSprintFacts
            class="2xl:mt-6 2xl:self-start"
            :slug="slug"
            :project-key="retro.projectKey"
            :team-id="retro.teamId"
            :sprint-id="retro.sprintId"
            :sprint-state="retro.sprintState"
          />
        </div>
      </template>
    </main>
    <RetroActionDialog
      v-if="retro && canRecord"
      v-model:open="actionOpen"
      :slug="slug"
      :project-key="retro.projectKey"
      :retro="retro"
      :source="actionSource"
    />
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
