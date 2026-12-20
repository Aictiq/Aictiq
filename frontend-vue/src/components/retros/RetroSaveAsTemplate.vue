<script setup lang="ts">
import { computed, ref } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'

import type { RetroBoard } from '@/api/retros'
import { createRetroTemplate, retroTemplatesKey } from '@/api/retroTemplates'
import { getTeam } from '@/api/teams'
import { useToast } from '@/composables/useToast'
import { RETRO_TEMPLATE_NAME_MAX } from '@/lib/retro'
import { ApiError } from '@/utils/api'

/**
 * Saves the retro's saved columns and vote limits as a template of its team, for whoever may
 * manage the team (a project admin or the team's lead, in a writable project): the team's
 * `canManage`, the very rule its templates follow. Offered only for saved columns, so the
 * template is exactly what this retro starts writing with.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const client = useQueryClient()
const toast = useToast()

// The key the sprint facts beside the board read the team under, so this costs no request.
const team = useQuery({
  queryKey: computed(() => ['team', props.slug, props.retro.projectKey, props.retro.teamId]),
  queryFn: () => getTeam(props.slug, props.retro.projectKey, props.retro.teamId),
})
const allowed = computed(() => team.data.value?.canManage === true)
const naming = ref(false)
const name = ref('')
const busy = ref(false)
const error = ref<string | null>(null)

async function save() {
  const trimmed = name.value.trim()
  if (!trimmed || busy.value) return
  busy.value = true
  error.value = null
  try {
    await createRetroTemplate(props.slug, props.retro.projectKey, props.retro.teamId, {
      name: trimmed,
      columns: props.retro.columns.map((c) => c.name),
      votesPerPerson: props.retro.voting.votesPerPerson,
      maxVotesPerTarget: props.retro.voting.maxPerTarget,
    })
    toast.saved(`${trimmed} saved as a team template.`)
    naming.value = false
    name.value = ''
    void client.invalidateQueries({ queryKey: retroTemplatesKey(props.slug) })
  } catch (failure) {
    // A taken name (409) or a refused field (422) is said beside the field; the rest as a toast.
    if (failure instanceof ApiError && (failure.status === 409 || failure.status === 422))
      error.value =
        Object.values(failure.fieldErrors)[0]?.[0] ?? failure.problem?.detail ?? failure.title
    else toast.error(failure, 'The template could not be saved.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div v-if="allowed" class="mt-3" data-testid="retro-save-as-template">
    <button
      v-if="!naming"
      type="button"
      class="text-muted-foreground text-sm hover:underline"
      @click="naming = true"
    >
      Save as template
    </button>
    <form v-else class="flex flex-wrap items-center gap-2" @submit.prevent="save">
      <input
        v-model="name"
        class="border-input min-w-0 flex-1 rounded border px-3 py-1.5 text-sm"
        aria-label="Template name"
        placeholder="Template name"
        :maxlength="RETRO_TEMPLATE_NAME_MAX"
      />
      <button
        class="border-input rounded border px-3 py-1.5 text-sm disabled:opacity-60"
        :disabled="busy || !name.trim()"
      >
        {{ busy ? 'Saving…' : 'Save template' }}
      </button>
      <button
        type="button"
        class="text-muted-foreground px-2 py-1.5 text-sm hover:underline"
        @click="naming = false"
      >
        Cancel
      </button>
      <p v-if="error" class="text-destructive w-full text-xs" role="alert">{{ error }}</p>
    </form>
  </div>
</template>
