<script setup lang="ts">
import { computed } from 'vue'

import { ListPlus } from '@lucide/vue'

import type { RetroAction, RetroBoard, RetroCard } from '@/api/retros'
import {
  retroActionsFor,
  retroGroupTitle,
  retroRankedEntries,
  type RetroRankedEntry,
} from '@/lib/retro'

/**
 * What the team discusses, most votes first: each group with its cards, and every card on its
 * own, as the server ranked them. Only totals show, never who voted for what. Every card
 * names its author, grouped or not, unless the retro is anonymous. Each line names the
 * actions made from it; the facilitator makes new ones from here.
 */
const props = withDefaults(
  defineProps<{ retro: RetroBoard; actions?: RetroAction[]; canRecord?: boolean }>(),
  { actions: () => [], canRecord: false },
)
const emit = defineEmits<{ action: [entry: RetroRankedEntry] }>()
const entries = computed(() => retroRankedEntries(props.retro))
const votesText = (votes: number) => (votes === 1 ? '1 vote' : `${votes} votes`)
const authorOf = (card: RetroCard) =>
  props.retro.isAnonymous ? null : (card.author?.displayName ?? null)
</script>

<template>
  <section class="p-4" aria-label="Ranked for discussion" data-testid="retro-discuss-list">
    <h2 class="text-sm font-semibold">Most votes first</h2>
    <p v-if="!entries.length" class="text-muted-foreground mt-3 text-sm">No cards to discuss.</p>
    <ol v-else class="mt-3 max-w-3xl space-y-2">
      <li
        v-for="(entry, index) in entries"
        :key="entry.kind === 'group' ? entry.group.id : entry.card.id"
        class="bg-background flex items-start gap-3 rounded-md border p-3 text-sm"
        data-testid="retro-ranked"
      >
        <span class="text-muted-foreground w-5 shrink-0 pt-0.5 text-right text-xs">{{
          index + 1
        }}</span>
        <div class="min-w-0 flex-1">
          <p class="text-muted-foreground text-xs">{{ entry.column.name }}</p>
          <template v-if="entry.kind === 'group'">
            <p
              class="mt-0.5 font-semibold break-words"
              :class="!entry.group.title && 'text-muted-foreground italic'"
            >
              {{ retroGroupTitle(entry.group) }}
            </p>
            <ul class="text-muted-foreground mt-1 list-disc space-y-0.5 pl-5">
              <li
                v-for="card in entry.cards"
                :key="card.id"
                class="break-words whitespace-pre-wrap"
              >
                {{ card.text }}
                <span
                  v-if="authorOf(card)"
                  class="text-xs whitespace-nowrap"
                  data-testid="retro-ranked-author"
                  >({{ authorOf(card) }})</span
                >
              </li>
            </ul>
          </template>
          <p v-else class="mt-0.5 break-words whitespace-pre-wrap">{{ entry.card.text }}</p>
          <p
            v-if="entry.kind === 'card' && authorOf(entry.card)"
            class="text-muted-foreground mt-1 text-xs"
            data-testid="retro-ranked-author"
          >
            {{ authorOf(entry.card) }}
          </p>
          <p
            v-if="retroActionsFor(actions, entry).length || canRecord"
            class="mt-2 flex flex-wrap items-center gap-1.5"
          >
            <span
              v-for="action in retroActionsFor(actions, entry)"
              :key="action.id"
              class="bg-muted rounded px-1.5 py-0.5 font-mono text-xs"
              data-testid="retro-ranked-action"
              >{{ action.itemKey }}</span
            >
            <button
              v-if="canRecord"
              type="button"
              class="text-muted-foreground hover:text-foreground inline-flex items-center gap-1 text-xs"
              data-testid="retro-make-action"
              @click="emit('action', entry)"
            >
              <ListPlus class="size-3.5" /> Make an action
            </button>
          </p>
        </div>
        <span
          class="bg-muted shrink-0 rounded px-1.5 py-0.5 text-xs font-medium"
          data-testid="retro-ranked-votes"
          >{{ votesText(entry.votes) }}</span
        >
      </li>
    </ol>
  </section>
</template>
