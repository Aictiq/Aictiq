<script setup lang="ts">
import { computed, nextTick, ref } from 'vue'
import { Layers, Pencil, Trash2 } from '@lucide/vue'

import { avatarUrl } from '@/api/profile'
import { deleteRetroCard, editRetroCard, type RetroBoard, type RetroCard } from '@/api/retros'
import UserAvatar from '@/components/common/UserAvatar.vue'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { useToast } from '@/composables/useToast'
import { RETRO_CARD_TEXT_MAX, retroCardLabel } from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * One card as the server sent it to this viewer. The author shows only when the retro is not
 * anonymous; the card's own author can edit and delete it while `canEdit` says so. Nothing
 * else marks a card as the viewer's own, so a shared screen does not give an anonymous
 * author away once writing is over.
 *
 * While grouping, `targets` lists what the card can be grouped with: the "Group with" menu is
 * the keyboard's way to do what dragging does, and reports the choice for the board to make.
 * The default slot sits in the card's footer, for its votes.
 */
const props = withDefaults(
  defineProps<{
    slug: string
    retroId: string
    card: RetroCard
    targets?: { label: string; target: RetroCard }[] | null
    /** A grouping request is in flight: the menu waits for its answer. */
    regrouping?: boolean
  }>(),
  { targets: null, regrouping: false },
)
const emit = defineEmits<{
  changed: [retro: RetroBoard]
  stale: []
  group: [target: RetroCard]
  ungroup: []
}>()
const toast = useToast()
const editing = ref(false)
const draft = ref('')
const busy = ref(false)
const editor = ref<HTMLTextAreaElement | null>(null)
const canSave = computed(
  () => draft.value.trim().length > 0 && draft.value.trim() !== props.card.text && !busy.value,
)

async function startEditing() {
  draft.value = props.card.text
  editing.value = true
  await nextTick()
  editor.value?.focus()
}

async function run(call: () => Promise<RetroBoard>, failed: string) {
  busy.value = true
  try {
    emit('changed', await call())
    editing.value = false
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, failed)
  } finally {
    busy.value = false
  }
}

const save = () =>
  canSave.value &&
  run(
    () =>
      editRetroCard(
        props.slug,
        props.retroId,
        props.card.id,
        draft.value.trim(),
        props.card.version,
      ),
    'The card could not be saved.',
  )
const remove = () =>
  run(
    () => deleteRetroCard(props.slug, props.retroId, props.card.id),
    'The card could not be deleted.',
  )

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') editing.value = false
  else if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
    event.preventDefault()
    void save()
  }
}
</script>

<template>
  <li
    class="bg-background rounded-md border p-2.5 text-sm shadow-xs"
    :class="card.canEdit ? 'border-primary/40' : 'border-border'"
    data-testid="retro-card"
  >
    <form v-if="editing && card.canEdit" @submit.prevent="save">
      <textarea
        ref="editor"
        v-model="draft"
        rows="3"
        class="border-input w-full resize-y rounded border px-2 py-1 text-sm"
        aria-label="Card text"
        :maxlength="RETRO_CARD_TEXT_MAX"
        @keydown="onKeydown"
      />
      <div class="mt-1 flex gap-2">
        <button
          class="border-input rounded border px-2 py-0.5 text-xs disabled:opacity-60"
          :disabled="!canSave"
        >
          {{ busy ? 'Saving…' : 'Save' }}
        </button>
        <button
          type="button"
          class="text-muted-foreground text-xs hover:underline"
          @click="editing = false"
        >
          Cancel
        </button>
      </div>
    </form>
    <template v-else>
      <p class="break-words whitespace-pre-wrap">{{ card.text }}</p>
      <div class="text-muted-foreground mt-2 flex items-center gap-1.5 text-xs">
        <template v-if="card.author">
          <UserAvatar
            size="sm"
            :name="card.author.displayName"
            :is-agent="card.author.isAgent"
            :src="avatarUrl(card.author.id, card.author.avatarKey)"
          />
          <span data-testid="retro-card-author">{{ card.author.displayName }}</span>
        </template>
        <span class="flex-1" />
        <slot />
        <DropdownMenu v-if="targets">
          <DropdownMenuTrigger as-child>
            <button
              type="button"
              class="hover:text-foreground rounded p-1 disabled:opacity-40"
              :aria-label="`Group ${retroCardLabel(card)} with…`"
              :disabled="regrouping"
              data-testid="retro-card-group-menu"
            >
              <Layers class="size-3.5" />
            </button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" class="w-64">
            <DropdownMenuLabel>Group with</DropdownMenuLabel>
            <DropdownMenuItem
              v-for="option in targets"
              :key="option.target.id"
              class="break-words"
              :disabled="regrouping"
              @select="emit('group', option.target)"
            >
              {{ option.label }}
            </DropdownMenuItem>
            <p v-if="!targets.length" class="text-muted-foreground px-1.5 py-1 text-xs">
              No other card in this column.
            </p>
            <template v-if="card.groupId">
              <DropdownMenuSeparator />
              <DropdownMenuItem :disabled="regrouping" @select="emit('ungroup')"
                >Remove from group</DropdownMenuItem
              >
            </template>
          </DropdownMenuContent>
        </DropdownMenu>
        <template v-if="card.canEdit">
          <button
            type="button"
            class="hover:text-foreground rounded p-1 disabled:opacity-40"
            :aria-label="`Edit ${retroCardLabel(card)}`"
            :disabled="busy"
            @click="startEditing"
          >
            <Pencil class="size-3.5" />
          </button>
          <button
            type="button"
            class="hover:text-foreground rounded p-1 disabled:opacity-40"
            :aria-label="`Delete ${retroCardLabel(card)}`"
            :disabled="busy"
            @click="remove"
          >
            <Trash2 class="size-3.5" />
          </button>
        </template>
      </div>
    </template>
  </li>
</template>
