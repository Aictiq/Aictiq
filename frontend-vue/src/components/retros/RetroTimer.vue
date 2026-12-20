<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { Timer } from '@lucide/vue'

import { setRetroTimer, type RetroBoard } from '@/api/retros'
import { useServerClock } from '@/composables/useServerClock'
import { useToast } from '@/composables/useToast'
import { formatRetroCountdown, RETRO_TIMER_PRESETS, retroTimerRemaining } from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * The facilitator's countdown. Its end is a server time and every client counts down to it
 * on the server's clock, so the whole room sees the same number. At zero it says so and
 * stops there: moving on is the facilitator's call, never the timer's.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const clock = useServerClock()
const busy = ref(false)

// Re-read the clock a few times a second while a timer counts down; nothing ticks before it
// starts or once it reaches zero.
const tick = ref(0)
let ticking: ReturnType<typeof setInterval> | null = null
function stopTicking() {
  if (ticking) clearInterval(ticking)
  ticking = null
}
function startTicking() {
  ticking ??= setInterval(() => tick.value++, 250)
}

const remaining = computed(() => {
  void tick.value
  const timer = props.retro.timer
  return timer ? retroTimerRemaining(timer.endsAt, clock.now()) : null
})
// Time left (a new or restarted timer included) keeps it ticking; zero or no timer stops it.
watch(
  remaining,
  (left) => {
    if (left) startTicking()
    else stopTicking()
  },
  { immediate: true },
)
onBeforeUnmount(stopTicking)
const controls = computed(
  () =>
    props.retro.viewer.isFacilitator &&
    props.retro.viewer.canParticipate &&
    props.retro.phase !== 'setup' &&
    props.retro.phase !== 'done',
)

async function set(seconds: number | null) {
  busy.value = true
  try {
    emit('changed', await setRetroTimer(props.slug, props.retro.id, seconds, props.retro.version))
  } catch (error) {
    // Someone moved the retro first: show where it is now.
    if (error instanceof ConflictError) emit('stale')
    toast.error(
      error,
      seconds === null ? 'The timer could not be stopped.' : 'The timer could not be started.',
    )
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div
    v-if="remaining !== null || controls"
    class="flex flex-wrap items-center gap-2 text-sm"
    data-testid="retro-timer"
  >
    <template v-if="remaining !== null">
      <Timer class="text-muted-foreground size-4" aria-hidden="true" />
      <span v-if="remaining > 0" role="timer" class="font-mono text-base tabular-nums">
        {{ formatRetroCountdown(remaining) }}
      </span>
      <span v-else role="status" class="text-destructive font-medium">Time's up</span>
    </template>
    <template v-if="controls">
      <button
        v-for="seconds in RETRO_TIMER_PRESETS"
        :key="seconds"
        type="button"
        class="border-input rounded border px-2 py-1 text-xs disabled:opacity-60"
        :disabled="busy"
        :aria-label="`Start a ${seconds / 60} minute timer`"
        @click="set(seconds)"
      >
        {{ seconds / 60 }} min
      </button>
      <button
        v-if="remaining !== null"
        type="button"
        class="text-muted-foreground px-1 py-1 text-xs hover:underline disabled:opacity-60"
        :disabled="busy"
        @click="set(null)"
      >
        Stop
      </button>
    </template>
  </div>
</template>
