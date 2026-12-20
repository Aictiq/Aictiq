<script setup lang="ts">
import { computed } from 'vue'

import type { RetroBoard } from '@/api/retros'
import RetroCard from '@/components/retros/RetroCard.vue'
import RetroCardComposer from '@/components/retros/RetroCardComposer.vue'
import { hiddenCardCount } from '@/lib/retro'

/**
 * The retro's columns and the cards the server sent this viewer. While writing with cards
 * hidden, other people's cards are not here at all, only counted, so the page cannot show
 * what it was never given.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()

const writing = computed(() => props.retro.phase === 'write')
const canWrite = computed(() => writing.value && props.retro.viewer.canParticipate)
const started = computed(() => props.retro.phase !== 'setup')
// Only hidden cards wait for a reveal; a count that runs ahead of the cards otherwise is just
// a board between a push and its refetch.
const hiding = computed(() => writing.value && props.retro.hideCardsWhileWriting)

const hiddenText = (count: number) =>
  count === 1 ? '1 card from someone else' : `${count} cards from others`
</script>

<template>
  <div class="overflow-x-auto p-4">
    <div
      class="grid gap-3"
      :style="{ gridTemplateColumns: `repeat(${retro.columns.length}, minmax(12rem, 1fr))` }"
    >
      <section
        v-for="column in retro.columns"
        :key="column.id"
        class="bg-muted/40 flex flex-col rounded-lg p-3"
        :aria-label="column.name"
        data-testid="retro-column"
      >
        <h2 class="flex items-baseline justify-between gap-2 text-sm font-semibold">
          <span class="break-words">{{ column.name }}</span>
          <span
            v-if="started"
            class="text-muted-foreground text-xs font-normal"
            data-testid="retro-card-count"
            >{{ column.cardCount }}</span
          >
        </h2>
        <ul v-if="column.cards.length" class="mt-3 space-y-2">
          <RetroCard
            v-for="card in column.cards"
            :key="card.id"
            :slug="slug"
            :retro-id="retro.id"
            :card="card"
            @changed="emit('changed', $event)"
            @stale="emit('stale')"
          />
        </ul>
        <p
          v-if="hiding && hiddenCardCount(column)"
          class="text-muted-foreground mt-3 rounded border border-dashed px-2 py-1.5 text-xs"
          data-testid="retro-hidden-cards"
        >
          {{ hiddenText(hiddenCardCount(column)) }}, shown once the facilitator reveals them.
        </p>
        <p v-else-if="started && !column.cardCount" class="text-muted-foreground mt-3 text-xs">
          No cards yet.
        </p>
        <RetroCardComposer
          v-if="canWrite"
          :slug="slug"
          :retro-id="retro.id"
          :column-id="column.id"
          :column-name="column.name"
          @changed="emit('changed', $event)"
        />
      </section>
    </div>
  </div>
</template>
