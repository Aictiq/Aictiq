<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useEventListener } from '@vueuse/core'

import {
  groupRetroCard,
  setRetroVote,
  ungroupRetroCard,
  type RetroBoard,
  type RetroCard as RetroCardData,
  type RetroColumn,
  type RetroVoteTarget,
} from '@/api/retros'
import RetroCard from '@/components/retros/RetroCard.vue'
import RetroCardComposer from '@/components/retros/RetroCardComposer.vue'
import RetroGroup from '@/components/retros/RetroGroup.vue'
import RetroVoteControls from '@/components/retros/RetroVoteControls.vue'
import { useToast } from '@/composables/useToast'
import {
  hiddenCardCount,
  retroColumnEntries,
  retroGroupTargets,
  retroGroupTitle,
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
 * what people vote on, so they no longer move: while voting, each group and each card on its
 * own carries the viewer's vote controls. A grouped card takes no votes of its own. From
 * Discuss on the page shows the ranked list instead of this board.
 *
 * One request at a time: every vote control waits while a vote is saving, so answers cannot
 * arrive out of order and leave a wrong count of votes left on screen.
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
const voting = computed(() => props.retro.phase === 'vote' && props.retro.viewer.canParticipate)
const cardLabel = (card: RetroCardData) =>
  `the card “${card.text.length > 40 ? `${card.text.slice(0, 39)}…` : card.text}”`
const entries = computed(
  () =>
    new Map(
      props.retro.columns.map((column) => [
        column.id,
        retroColumnEntries(column, props.retro.groups),
      ]),
    ),
)

/** Each card's "Group with" choices, worked out once per board rather than on every render. */
const targets = computed(() => {
  if (!grouping.value) return null
  const byCard = new Map<string, ReturnType<typeof retroGroupTargets>>()
  for (const column of props.retro.columns) {
    const columnEntries = entries.value.get(column.id) ?? []
    for (const card of column.cards) byCard.set(card.id, retroGroupTargets(card, columnEntries))
  }
  return byCard
})

const hiddenText = (count: number) =>
  count === 1 ? '1 card from someone else' : `${count} cards from others`

const busy = ref(false)
const dragged = ref<RetroCardData | null>(null)
/** What a drop would land on: a card id, a group id, or `column:` and a column id. */
const dropTarget = ref<string | null>(null)

async function run(call: () => Promise<RetroBoard>, failed: string) {
  busy.value = true
  try {
    emit('changed', await call())
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, failed)
  } finally {
    busy.value = false
  }
}
const regrouped = 'The cards could not be regrouped.'
const group = (card: RetroCardData, target: RetroCardData) =>
  run(() => groupRetroCard(props.slug, props.retro.id, card, target), regrouped)
const ungroup = (card: RetroCardData) =>
  run(() => ungroupRetroCard(props.slug, props.retro.id, card), regrouped)
const vote = (target: RetroVoteTarget, count: number) =>
  !busy.value &&
  run(() => setRetroVote(props.slug, props.retro.id, target, count), 'The vote could not be saved.')

/** Whether the dragged card can be grouped with this one: same column, not already together. */
const joins = (card: RetroCardData, target: RetroCardData) =>
  card.id !== target.id &&
  card.columnId === target.columnId &&
  (!target.groupId || target.groupId !== card.groupId)

/** Marks a drag as one of this board's cards, so a file or text dragged in is never taken for one. */
const CARD_DRAG = 'application/x-aictiq-retro-card'

function startDrag(event: DragEvent, card: RetroCardData) {
  dragged.value = card
  event.dataTransfer?.setData(CARD_DRAG, card.id)
  event.dataTransfer?.setData('text/plain', card.text)
  if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move'
}
function clearDrag() {
  dragged.value = null
  dropTarget.value = null
}
/** The card being dragged, when this drag is one of this board's cards. */
function draggedCard(event: DragEvent): RetroCardData | null {
  const types = event.dataTransfer?.types
  return dragged.value && (!types || types.includes(CARD_DRAG)) ? dragged.value : null
}
// A drag that ends anywhere (outside the board, cancelled with Escape, its card re-rendered
// away) is over: nothing stays armed for the next drop.
useEventListener(document, 'dragend', clearDrag)
useEventListener(document, 'drop', clearDrag)
// A refetch that moved the dragged card (someone else grouped it, or grouping ended) makes
// the drag stale: whatever it would drop was decided on the board before.
watch(
  () => props.retro,
  (retro) => {
    const card = dragged.value
    if (!card) return
    const now = retro.columns.flatMap((column) => column.cards).find((x) => x.id === card.id)
    if (!grouping.value || now?.groupId !== card.groupId || now.columnId !== card.columnId)
      clearDrag()
  },
)
/** Takes the drag: the caller has already decided the drop is allowed here. */
function accept(event: DragEvent, target: string) {
  event.preventDefault()
  dropTarget.value = target
}
function overCard(event: DragEvent, card: RetroCardData) {
  event.stopPropagation()
  const moving = draggedCard(event)
  if (moving && joins(moving, card)) accept(event, card.id)
}
function dropOnCard(event: DragEvent, card: RetroCardData) {
  event.stopPropagation()
  event.preventDefault()
  const moving = draggedCard(event)
  clearDrag()
  if (moving && joins(moving, card)) void group(moving, card)
}
type GroupEntry = Extract<RetroColumnEntry, { kind: 'group' }>
function overGroup(event: DragEvent, entry: GroupEntry) {
  event.stopPropagation()
  const moving = draggedCard(event)
  if (moving && joins(moving, entry.cards[0]!)) accept(event, entry.group.id)
}
function dropOnGroup(event: DragEvent, entry: GroupEntry) {
  event.stopPropagation()
  event.preventDefault()
  const moving = draggedCard(event)
  clearDrag()
  if (moving && joins(moving, entry.cards[0]!)) void group(moving, entry.cards[0]!)
}
const leaves = (card: RetroCardData | null, column: RetroColumn) =>
  !!card?.groupId && card.columnId === column.id
function overColumn(event: DragEvent, column: RetroColumn) {
  if (leaves(draggedCard(event), column)) accept(event, `column:${column.id}`)
}
function dropOnColumn(event: DragEvent, column: RetroColumn) {
  // Only a card of this board leaves its group here; anything else dropped is not ours to take.
  const moving = draggedCard(event)
  if (!moving || !leaves(moving, column)) return
  event.preventDefault()
  clearDrag()
  void ungroup(moving)
}

/** A card's props and listeners: draggable, and with its "Group with" menu, while grouping. */
function cardBindings(card: RetroCardData) {
  return {
    slug: props.slug,
    retroId: props.retro.id,
    card,
    targets: targets.value?.get(card.id) ?? null,
    regrouping: busy.value,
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
              <template v-if="voting" #votes>
                <RetroVoteControls
                  :retro="retro"
                  :label="`the group ${retroGroupTitle(entry.group)}`"
                  :my-votes="entry.group.myVotes"
                  :disabled="busy"
                  @vote="vote({ groupId: entry.group.id }, $event)"
                />
              </template>
              <RetroCard
                v-for="card in entry.cards"
                :key="card.id"
                v-bind="cardBindings(card)"
                v-on="cardListeners(card)"
              />
            </RetroGroup>
            <RetroCard v-else v-bind="cardBindings(entry.card)" v-on="cardListeners(entry.card)">
              <RetroVoteControls
                v-if="voting"
                :retro="retro"
                :label="cardLabel(entry.card)"
                :my-votes="entry.card.myVotes"
                :disabled="busy"
                @vote="vote({ cardId: entry.card.id }, $event)"
              />
            </RetroCard>
          </template>
        </ul>
        <p
          v-if="leaves(dragged, column)"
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
