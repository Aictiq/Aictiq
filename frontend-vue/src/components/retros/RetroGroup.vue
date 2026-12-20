<script setup lang="ts">
import { computed, nextTick, ref } from 'vue'
import { Pencil } from '@lucide/vue'

import { renameRetroGroup, type RetroBoard, type RetroGroup } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { RETRO_GROUP_TITLE_MAX, retroGroupTitle } from '@/lib/retro'
import { ApiError, ConflictError } from '@/utils/api'

/**
 * A group of related cards in one column, under a title anyone taking part can edit while
 * grouping. The cards go in the default slot, the group's votes in the `votes` slot. Nothing
 * here says who grouped or titled it: the server does not keep that.
 */
const props = defineProps<{ slug: string; retroId: string; group: RetroGroup; editable: boolean }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const editing = ref(false)
const draft = ref('')
const busy = ref(false)
const input = ref<HTMLInputElement | null>(null)
const title = computed(() => retroGroupTitle(props.group))

async function startEditing() {
  draft.value = props.group.title
  editing.value = true
  await nextTick()
  input.value?.focus()
}

async function save() {
  if (busy.value) return
  const next = draft.value.trim()
  if (next === props.group.title) {
    editing.value = false
    return
  }
  busy.value = true
  try {
    emit(
      'changed',
      await renameRetroGroup(props.slug, props.retroId, props.group.id, next, props.group.version),
    )
    editing.value = false
  } catch (error) {
    // Renamed or dissolved by someone else meanwhile: show the board as it is now.
    if (error instanceof ConflictError || (error instanceof ApiError && error.status === 404)) {
      editing.value = false
      emit('stale')
    }
    toast.error(error, 'The group title could not be saved.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <li
    class="border-primary/30 bg-primary/5 rounded-lg border p-2"
    :aria-label="`Group: ${title}`"
    data-testid="retro-group"
  >
    <form v-if="editing && editable" class="mb-2 flex items-center gap-1.5" @submit.prevent="save">
      <input
        ref="input"
        v-model="draft"
        class="border-input bg-background min-w-0 flex-1 rounded border px-2 py-0.5 text-sm"
        aria-label="Group title"
        placeholder="Untitled group"
        :maxlength="RETRO_GROUP_TITLE_MAX"
        @keydown.esc.prevent="editing = false"
      />
      <button
        class="border-input rounded border px-2 py-0.5 text-xs disabled:opacity-60"
        :disabled="busy"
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
    </form>
    <h3 v-else class="mb-2 flex items-center gap-1 px-0.5 text-xs font-semibold">
      <span
        class="min-w-0 flex-1 break-words"
        :class="!group.title && 'text-muted-foreground italic'"
        data-testid="retro-group-title"
        >{{ title }}</span
      >
      <slot name="votes" />
      <button
        v-if="editable"
        type="button"
        class="text-muted-foreground hover:text-foreground rounded p-1"
        aria-label="Edit group title"
        @click="startEditing"
      >
        <Pencil class="size-3.5" />
      </button>
    </h3>
    <ul class="space-y-2">
      <slot />
    </ul>
  </li>
</template>
