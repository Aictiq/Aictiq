<script setup lang="ts">
import { computed, ref } from 'vue'

import {
  groupRetroCard,
  ungroupRetroCard,
  type RetroBoard,
  type RetroCard as RetroCardData,
  type RetroColumn,
} from '@/api/retros'
import RetroCard from '@/components/retros/RetroCard.vue'
import RetroCardComposer from '@/components/retros/RetroCardComposer.vue'
import RetroGroup from '@/components/retros/RetroGroup.vue'
import { useToast } from '@/composables/useToast'
import {
  hiddenCardCount,
  retroColumnEntries,
  retroGroupTargets,
  type RetroColumnEntry,
} from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * The retro's columns and the cards the server sent this viewer. While writing with cards
 * hidden, other people's cards are not here at all, only counted, so the page cannot show
 * what it was never given.
 *
 * While grouping, a card dragged onto another card of its column joins that card's group (or
 * the two make one), and a grouped card dropped on its column's free space leaves its group.
 * Each card's "Group with" menu does the same from the keyboard. From Vote on the groups are
 * what people vote on, so they no longer move.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()

const writing = computed(() => props.retro.phase === 'write')
const canWrite = computed(() => writing.value && props.retro.viewer.canParticipate)
const started = computed(() => props.retro.phase !== 'setup')
// Only hidden cards wait for a reveal; a count that runs ahead of the cards otherwise is just
// a board between a push and its refetch.
const hiding = computed(() => writing.value && props.retro.hideCardsWhileWriting)
const grouping = computed(() => props.retro.phase === 'group' && props.retro.viewer.canParticipate)
const entries = computed(
  () =>
    new Map(
      props.retro.columns.map((column) => [
        column.id,
        retroColumnEntries(column, props.retro.groups),
      ]),
    ),
)

const hiddenText = (count: number) =>
  count === 1 ? '1 card from someone else' : `${count} cards from others`

const busy = ref(false)
const dragged = ref<RetroCardData | null>(null)
/** What a drop would land on: a card id, a group id, or `column:` and a column id. */
const dropTarget = ref<string | null>(null)

async function regroup(call: () => Promise<RetroBoard>) {
  busy.value = true
  try {
    emit('changed', await call())
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, 'The cards could not be regrouped.')
  } finally {
    busy.value = false
  }
}
const group = (card: RetroCardData, target: RetroCardData) =>
  regroup(() => groupRetroCard(props.slug, props.retro.id, card, target))
const ungroup = (card: RetroCardData) =>
  regroup(() => ungroupRetroCard(props.slug, props.retro.id, card))

/** Whether the dragged card can be grouped with this one: same column, not already together. */
const joins = (card: RetroCardData, target: RetroCardData) =>
  card.id !== target.id &&
  card.columnId === target.columnId &&
  (!target.groupId || target.groupId !== card.groupId)

function startDrag(event: DragEvent, card: RetroCardData) {
  dragged.value = card
  event.dataTransfer?.setData('text/plain', card.id)
  if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move'
}
function clearDrag() {
  dragged.value = null
  dropTarget.value = null
}
/** Takes the drag: the caller has already decided the drop is allowed here. */
function accept(event: DragEvent, target: string) {
  event.preventDefault()
  dropTarget.value = target
}
function overCard(event: DragEvent, card: RetroCardData) {
  event.stopPropagation()
  if (dragged.value && joins(dragged.value, card)) accept(event, card.id)
}
function dropOnCard(event: DragEvent, card: RetroCardData) {
  event.stopPropagation()
  event.preventDefault()
  const moving = dragged.value
  clearDrag()
  if (moving && joins(moving, card)) void group(moving, card)
}
type GroupEntry = Extract<RetroColumnEntry, { kind: 'group' }>
function overGroup(event: DragEvent, entry: GroupEntry) {
  event.stopPropagation()
  if (dragged.value && joins(dragged.value, entry.cards[0]!)) accept(event, entry.group.id)
}
function dropOnGroup(event: DragEvent, entry: GroupEntry) {
  event.stopPropagation()
  event.preventDefault()
  const moving = dragged.value
  clearDrag()
  if (moving && joins(moving, entry.cards[0]!)) void group(moving, entry.cards[0]!)
}
const leaves = (column: RetroColumn) =>
  !!dragged.value?.groupId && dragged.value.columnId === column.id
function overColumn(event: DragEvent, column: RetroColumn) {
  if (leaves(column)) accept(event, `column:${column.id}`)
}
function dropOnColumn(event: DragEvent, column: RetroColumn) {
  event.preventDefault()
  const moving = dragged.value
  const allowed = leaves(column)
  clearDrag()
  if (moving && allowed) void ungroup(moving)
}

/** A card's props and listeners: draggable, and with its "Group with" menu, while grouping. */
function cardBindings(card: RetroCardData) {
  return {
    slug: props.slug,
    retroId: props.retro.id,
    card,
    targets: grouping.value
      ? retroGroupTargets(card, entries.value.get(card.columnId) ?? [])
      : null,
    draggable: grouping.value && !busy.value ? 'true' : undefined,
    class: dropTarget.value === card.id ? 'ring-primary ring-2' : undefined,
  }
}
function cardListeners(card: RetroCardData) {
  return {
    changed: (retro: RetroBoard) => emit('changed', retro),
    stale: () => emit('stale'),
    group: (target: RetroCardData) => void group(card, target),
    ungroup: () => void ungroup(card),
    dragstart: (event: DragEvent) => grouping.value && startDrag(event, card),
    dragend: clearDrag,
    dragover: (event: DragEvent) => overCard(event, card),
    drop: (event: DragEvent) => dropOnCard(event, card),
  }
}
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
        :class="dropTarget === `column:${column.id}` && 'ring-primary ring-2'"
        :aria-label="column.name"
        data-testid="retro-column"
        @dragover="overColumn($event, column)"
        @drop="dropOnColumn($event, column)"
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
          <template
            v-for="entry in entries.get(column.id)"
            :key="entry.kind === 'group' ? entry.group.id : entry.card.id"
          >
            <RetroGroup
              v-if="entry.kind === 'group'"
              :slug="slug"
              :retro-id="retro.id"
              :group="entry.group"
              :editable="grouping"
              :class="dropTarget === entry.group.id && 'ring-primary ring-2'"
              @changed="emit('changed', $event)"
              @stale="emit('stale')"
              @dragover="overGroup($event, entry)"
              @drop="dropOnGroup($event, entry)"
            >
              <RetroCard
                v-for="card in entry.cards"
                :key="card.id"
                v-bind="cardBindings(card)"
                v-on="cardListeners(card)"
              />
            </RetroGroup>
            <RetroCard v-else v-bind="cardBindings(entry.card)" v-on="cardListeners(entry.card)" />
          </template>
        </ul>
        <p
          v-if="dragged && leaves(column)"
          class="text-muted-foreground mt-3 rounded border border-dashed px-2 py-3 text-center text-xs"
          data-testid="retro-ungroup-zone"
        >
          Drop here to take the card out of its group.
        </p>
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
