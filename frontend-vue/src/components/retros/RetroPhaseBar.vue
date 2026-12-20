<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Check } from '@lucide/vue'

import { moveRetroPhase, retroPhaseLabels, type RetroBoard, type RetroPhase } from '@/api/retros'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { useToast } from '@/composables/useToast'
import { canMoveRetro, nextRetroPhase, retroPhaseOrder, skippedRetroPhases } from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * Where the retro is, out of all its phases, and for the facilitator the way forward: the
 * next phase in one click, a later one by picking it. Skipping a phase, revealing hidden
 * cards or finishing asks first, since a retro never goes back. Preparing has its own "Start writing", which waits
 * for the columns to be saved, so the bar offers no move from there.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const busy = ref(false)
const confirming = ref<RetroPhase | null>(null)

const current = computed(() => retroPhaseOrder.indexOf(props.retro.phase))
const next = computed(() => nextRetroPhase(props.retro.phase))
// Leaving Write is when hidden cards show, so with hiding on the step says exactly that.
const nextLabel = computed(() =>
  props.retro.phase === 'write' && props.retro.hideCardsWhileWriting
    ? 'Reveal cards'
    : `Next: ${next.value ? retroPhaseLabels[next.value] : ''}`,
)
const controls = computed(
  () =>
    props.retro.viewer.isFacilitator &&
    props.retro.viewer.canParticipate &&
    props.retro.phase !== 'setup' &&
    props.retro.phase !== 'done',
)
// A confirmation outlives what it asks about when the role is handed on, the project turns
// read-only or the retro moves (from another tab) while it is open: close it then.
watch([controls, () => props.retro.phase], () => {
  if (confirming.value && (!controls.value || !canMoveRetro(props.retro.phase, confirming.value)))
    confirming.value = null
})

// Leaving Write while cards are hidden shows everyone's cards and ends writing for everyone.
const reveals = computed(() => props.retro.phase === 'write' && props.retro.hideCardsWhileWriting)
const skipped = computed(() =>
  confirming.value ? skippedRetroPhases(props.retro.phase, confirming.value) : [],
)
const target = computed(() => (confirming.value ? retroPhaseLabels[confirming.value] : ''))
const confirmText = computed(() => {
  const passed = skipped.value.map((phase) => retroPhaseLabels[phase]).join(', ')
  const skipping = passed ? `This skips ${passed}. ` : ''
  const revealing = reveals.value
    ? 'Everyone sees every card, and nobody can add, change or delete a card any more. '
    : ''
  return confirming.value === 'done'
    ? `${skipping}${revealing}The board becomes read-only, and a finished retro cannot be reopened.`
    : `${skipping}${revealing}A retro never goes back to an earlier phase.`
})
const confirmTitle = computed(() => {
  if (confirming.value === 'done') return 'Finish the retro?'
  return reveals.value && !skipped.value.length ? 'Reveal the cards?' : `Skip to ${target.value}?`
})
const confirmAction = computed(() => {
  if (confirming.value === 'done') return 'Finish the retro'
  return reveals.value && !skipped.value.length ? 'Reveal cards' : `Skip to ${target.value}`
})

/** The next phase goes straight on; a skip, a reveal or the end asks first. */
function choose(phase: RetroPhase) {
  if (phase === 'done' || phase !== next.value || reveals.value) confirming.value = phase
  else void move(phase)
}

async function move(phase: RetroPhase) {
  busy.value = true
  try {
    emit('changed', await moveRetroPhase(props.slug, props.retro.id, phase, props.retro.version))
    confirming.value = null
  } catch (error) {
    // Someone moved it first: show where it is now rather than moving it again.
    if (error instanceof ConflictError) {
      confirming.value = null
      emit('stale')
    }
    toast.error(error, 'The retro could not be moved on.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <nav
    class="flex flex-wrap items-center gap-x-4 gap-y-2"
    aria-label="Retro phases"
    data-testid="retro-phase-bar"
  >
    <ol class="flex flex-wrap items-center gap-1 text-xs">
      <li v-for="(phase, index) in retroPhaseOrder" :key="phase">
        <span
          v-if="index === current"
          aria-current="step"
          class="bg-primary text-primary-foreground inline-block rounded px-2 py-1 font-medium"
          data-testid="retro-phase"
          >{{ retroPhaseLabels[phase] }}</span
        >
        <button
          v-else-if="controls && index > current"
          type="button"
          class="border-input hover:bg-muted rounded border px-2 py-1 disabled:opacity-60"
          :disabled="busy"
          :title="`Move to ${retroPhaseLabels[phase]}`"
          @click="choose(phase)"
        >
          {{ retroPhaseLabels[phase] }}
        </button>
        <span
          v-else
          class="inline-flex items-center gap-1 rounded px-2 py-1"
          :class="index < current ? 'text-muted-foreground' : 'text-muted-foreground/70'"
        >
          <Check v-if="index < current" class="size-3" aria-hidden="true" />
          {{ retroPhaseLabels[phase] }}
        </span>
      </li>
    </ol>
    <Button v-if="controls && next" size="sm" :disabled="busy" @click="choose(next)">
      {{ nextLabel }}
    </Button>

    <Dialog
      :open="confirming !== null"
      @update:open="(open: boolean) => !open && !busy && (confirming = null)"
    >
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{{ confirmTitle }}</DialogTitle>
          <DialogDescription>{{ confirmText }}</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button variant="ghost" :disabled="busy" @click="confirming = null">Cancel</Button>
          <Button :disabled="busy" @click="confirming && move(confirming)">
            {{ confirmAction }}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </nav>
</template>
