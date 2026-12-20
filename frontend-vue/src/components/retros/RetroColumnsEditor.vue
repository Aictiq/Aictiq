<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ArrowDown, ArrowUp, Plus, Trash2 } from '@lucide/vue'

import { moveRetroPhase, replaceRetroColumns, type RetroBoard } from '@/api/retros'
import RetroSaveAsTemplate from '@/components/retros/RetroSaveAsTemplate.vue'
import { useToast } from '@/composables/useToast'
import {
  RETRO_COLUMN_NAME_MAX,
  RETRO_MAX_COLUMNS,
  RETRO_MIN_COLUMNS,
  retroColumnsProblem,
} from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * The facilitator's preparation: rename, add, remove and reorder the columns, then start
 * writing. Columns are saved as one list; writing starts only from saved columns, so nobody
 * writes into a board that is about to change.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()

interface Row {
  key: string
  id?: string
  name: string
}
let nextKey = 0
const rows = ref<Row[]>([])
/** The saved columns the rows started from, and the retro version they belong to. */
const base = ref<{ id: string; name: string }[]>([])
const baseVersion = ref(0)
const busy = ref<'save' | 'start' | null>(null)

const dirty = computed(
  () =>
    rows.value.length !== base.value.length ||
    rows.value.some((row, i) => row.id !== base.value[i]!.id || row.name !== base.value[i]!.name),
)
const problem = computed(() => retroColumnsProblem(rows.value.map((row) => row.name)))

/** Shows this board's columns, and remembers which version they came from. */
function load(board: RetroBoard) {
  base.value = board.columns.map((c) => ({ id: c.id, name: c.name }))
  rows.value = board.columns.map((c) => ({ key: `c${nextKey++}`, id: c.id, name: c.name }))
  baseVersion.value = board.version
}
const reset = () => load(props.retro)
reset()
const sameColumns = (board: RetroBoard) =>
  board.columns.length === base.value.length &&
  board.columns.every((c, i) => c.id === base.value[i]!.id && c.name === base.value[i]!.name)
// A newer board replaces the rows unless they hold unsaved edits. Those are saved against the
// version they were loaded from, so a save over someone else's column change is a 409; a newer
// board with the same columns (a privacy setting changed, say) is no conflict, so the unsaved
// edits simply move on to its version.
watch(
  () => props.retro.version,
  (version) => {
    if (version === baseVersion.value) return
    if (!dirty.value) reset()
    else if (sameColumns(props.retro)) baseVersion.value = version
  },
)

function add() {
  if (rows.value.length < RETRO_MAX_COLUMNS) rows.value.push({ key: `c${nextKey++}`, name: '' })
}
function remove(index: number) {
  if (rows.value.length > RETRO_MIN_COLUMNS) rows.value.splice(index, 1)
}
function move(index: number, by: -1 | 1) {
  const target = index + by
  if (target < 0 || target >= rows.value.length) return
  const [row] = rows.value.splice(index, 1)
  rows.value.splice(target, 0, row!)
}

/** The API's plain version conflict: the retro changed since these rows were loaded. */
const isStale = (error: unknown) =>
  error instanceof ConflictError && (error.problem?.type?.endsWith('/conflict') ?? false)

async function run(kind: 'save' | 'start', call: () => Promise<RetroBoard>, failed: string) {
  busy.value = kind
  try {
    const updated = await call()
    // Load first, so the new version arriving through the parent is already ours.
    if (kind === 'save') {
      load(updated)
      toast.success('Columns saved.')
    }
    emit('changed', updated)
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    if (isStale(error)) {
      // Never write over someone else's change: show theirs, which the refetch brings.
      reset()
      toast.warning(
        'Someone else changed the retro first.',
        kind === 'save'
          ? 'Your column edits were replaced with the saved columns. Make them again if they still apply.'
          : 'The board was refreshed. Check it, then start writing again.',
      )
    } else toast.error(error, failed)
  } finally {
    busy.value = null
  }
}

const save = () =>
  run(
    'save',
    () =>
      replaceRetroColumns(
        props.slug,
        props.retro.id,
        rows.value.map((row) => ({ ...(row.id ? { id: row.id } : {}), name: row.name.trim() })),
        baseVersion.value,
      ),
    'The columns could not be saved.',
  )
const startWriting = () =>
  run(
    'start',
    () => moveRetroPhase(props.slug, props.retro.id, 'write', baseVersion.value),
    'Writing could not be started.',
  )
</script>

<template>
  <section class="p-4" aria-labelledby="retro-columns-title" data-testid="retro-columns-editor">
    <h2 id="retro-columns-title" class="font-semibold">Prepare the board</h2>
    <p class="text-muted-foreground mt-1 text-sm">
      Rename, add, remove or reorder the columns ({{ RETRO_MIN_COLUMNS }} to
      {{ RETRO_MAX_COLUMNS }}). They are fixed once writing starts.
    </p>
    <form class="mt-4 max-w-xl" @submit.prevent="save">
      <ol class="space-y-2">
        <li v-for="(row, index) in rows" :key="row.key" class="flex items-center gap-2">
          <input
            v-model="row.name"
            class="border-input min-w-0 flex-1 rounded border px-3 py-1.5 text-sm"
            :aria-label="`Column ${index + 1} name`"
            :maxlength="RETRO_COLUMN_NAME_MAX"
            placeholder="Column name"
          />
          <button
            type="button"
            class="text-muted-foreground hover:text-foreground rounded p-1.5 disabled:opacity-40"
            :aria-label="`Move column ${index + 1} up`"
            :disabled="index === 0"
            @click="move(index, -1)"
          >
            <ArrowUp class="size-4" />
          </button>
          <button
            type="button"
            class="text-muted-foreground hover:text-foreground rounded p-1.5 disabled:opacity-40"
            :aria-label="`Move column ${index + 1} down`"
            :disabled="index === rows.length - 1"
            @click="move(index, 1)"
          >
            <ArrowDown class="size-4" />
          </button>
          <button
            type="button"
            class="text-muted-foreground hover:text-foreground rounded p-1.5 disabled:opacity-40"
            :aria-label="`Remove column ${index + 1}`"
            :disabled="rows.length <= RETRO_MIN_COLUMNS"
            @click="remove(index)"
          >
            <Trash2 class="size-4" />
          </button>
        </li>
      </ol>
      <button
        type="button"
        class="text-muted-foreground hover:text-foreground mt-2 inline-flex items-center gap-1 text-sm disabled:opacity-40"
        :disabled="rows.length >= RETRO_MAX_COLUMNS"
        @click="add"
      >
        <Plus class="size-4" /> Add column
      </button>
      <p v-if="dirty && problem" class="text-destructive mt-3 text-sm" role="alert">
        {{ problem }}
      </p>
      <div class="mt-4 flex flex-wrap items-center gap-2">
        <button
          class="border-input rounded border px-3 py-1.5 text-sm disabled:opacity-60"
          :disabled="!dirty || problem !== null || busy !== null"
        >
          {{ busy === 'save' ? 'Saving…' : 'Save columns' }}
        </button>
        <button
          v-if="dirty"
          type="button"
          class="text-muted-foreground px-2 py-1.5 text-sm hover:underline"
          :disabled="busy !== null"
          @click="reset"
        >
          Discard changes
        </button>
        <span class="flex-1" />
        <span v-if="dirty" class="text-muted-foreground text-xs">Save the columns first.</span>
        <button
          type="button"
          class="bg-primary text-primary-foreground rounded px-3 py-1.5 text-sm disabled:opacity-60"
          :disabled="dirty || busy !== null"
          @click="startWriting"
        >
          {{ busy === 'start' ? 'Starting…' : 'Start writing' }}
        </button>
      </div>
    </form>
    <RetroSaveAsTemplate v-if="!dirty" :slug="slug" :retro="retro" />
  </section>
</template>
