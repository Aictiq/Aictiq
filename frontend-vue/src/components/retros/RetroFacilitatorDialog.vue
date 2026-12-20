<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import { hasProjectRole, listProjectMembers } from '@/api/projects'
import { handOffRetro, type RetroBoard } from '@/api/retros'
import UserSelect, { type UserOption } from '@/components/common/UserSelect.vue'
import { useToast } from '@/composables/useToast'
import { ConflictError } from '@/utils/api'

/**
 * Hands the facilitator role to someone else: any person who may write in the project.
 * Agents and guests are listed but cannot be chosen, so nobody wonders where they went.
 */
const props = defineProps<{ slug: string; projectKey: string; retro: RetroBoard }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ handed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const chosen = ref<string | null>(null)
const saving = ref(false)

// The same key the sprint page uses for the roster.
const members = useQuery({
  queryKey: computed(() => ['project-members', props.slug, props.projectKey]),
  enabled: open,
  queryFn: () => listProjectMembers(props.slug, props.projectKey),
})
const options = computed<UserOption[]>(() =>
  (members.data.value ?? []).map((member) => {
    const current = member.userId === props.retro.facilitator.id
    const hint = current
      ? 'Facilitating now'
      : member.isAgent
        ? 'Agents cannot facilitate'
        : !hasProjectRole(member.role, 'member')
          ? 'Guests cannot facilitate'
          : undefined
    return {
      userId: member.userId,
      displayName: member.displayName,
      email: member.email,
      avatarKey: member.avatarKey,
      isAgent: member.isAgent,
      disabled: hint !== undefined,
      hint,
    }
  }),
)

watch(open, (isOpen) => {
  if (isOpen) chosen.value = null
})

async function save() {
  if (!chosen.value) return
  saving.value = true
  try {
    const retro = await handOffRetro(props.slug, props.retro.id, chosen.value, props.retro.version)
    toast.success(`${retro.facilitator.displayName} is now facilitating.`)
    open.value = false
    emit('handed', retro)
  } catch (error) {
    // Someone else changed the retro first: show theirs rather than retrying over it.
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, 'The facilitator role could not be handed on.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <div
    v-if="open"
    class="bg-background/80 fixed inset-0 z-50 grid place-items-center p-4"
    @keydown.esc="open = false"
  >
    <form
      class="bg-background border-border w-full max-w-md rounded-lg border p-5 shadow-xl"
      aria-labelledby="retro-facilitator-title"
      @submit.prevent="save"
    >
      <h2 id="retro-facilitator-title" class="font-semibold">Hand off facilitation</h2>
      <p class="text-muted-foreground mt-1 text-sm">
        The facilitator moves the retro through its phases and records its actions.
      </p>
      <UserSelect
        class="mt-4 w-full"
        :model-value="chosen"
        :options="options"
        :loading="members.isPending.value"
        label="New facilitator"
        placeholder="Choose the new facilitator…"
        search-placeholder="Search project members…"
        @update:model-value="(value) => (chosen = value as string | null)"
      />
      <div class="mt-5 flex justify-end gap-2">
        <button
          type="button"
          class="border-input rounded border px-3 py-2 text-sm"
          @click="open = false"
        >
          Cancel</button
        ><button
          class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm disabled:opacity-60"
          :disabled="saving || !chosen"
        >
          {{ saving ? 'Handing off…' : 'Hand off' }}
        </button>
      </div>
    </form>
  </div>
</template>
