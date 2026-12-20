<script setup lang="ts">
import { ref } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'
import { Unlink } from '@lucide/vue'

import { avatarUrl } from '@/api/profile'
import {
  removeRetroAction,
  retroActionsKey,
  retrosKey,
  type RetroAction,
  type RetroBoard,
} from '@/api/retros'
import ItemTypeIcon from '@/components/common/ItemTypeIcon.vue'
import StateBadge from '@/components/common/StateBadge.vue'
import UserAvatar from '@/components/common/UserAvatar.vue'
import { useToast } from '@/composables/useToast'
import { projectItemsPath } from '@/router/paths'

/**
 * The retro's actions, each as its item is now: key, title, state, owner and due date. The
 * facilitator can unlink one from the retro; the item itself stays.
 */
const props = defineProps<{
  slug: string
  projectKey: string
  retro: RetroBoard
  actions: RetroAction[]
  loading: boolean
  canEdit: boolean
}>()
const client = useQueryClient()
const toast = useToast()
const removing = ref<string | null>(null)

async function unlink(action: RetroAction) {
  removing.value = action.id
  try {
    await removeRetroAction(props.slug, props.retro.id, action.id)
    toast.success(`${action.itemKey} is no longer an action of this retro.`)
    void client.invalidateQueries({ queryKey: retroActionsKey(props.slug, props.retro.id) })
    void client.invalidateQueries({ queryKey: retrosKey(props.slug, props.retro.teamId) })
  } catch (error) {
    toast.error(error, 'The action could not be unlinked.')
  } finally {
    removing.value = null
  }
}
</script>

<template>
  <section class="border-t p-4" aria-label="Actions" data-testid="retro-actions">
    <h2 class="text-sm font-semibold">Actions</h2>
    <p v-if="loading" class="text-muted-foreground mt-2 text-sm">Loading actions…</p>
    <p v-else-if="!actions.length" class="text-muted-foreground mt-2 text-sm">
      {{
        canEdit
          ? 'No actions yet. Make one from a card or group above.'
          : 'No actions were recorded.'
      }}
    </p>
    <ul v-else class="mt-3 max-w-3xl space-y-1.5">
      <li
        v-for="action in actions"
        :key="action.id"
        class="bg-background flex flex-wrap items-center gap-x-3 gap-y-1 rounded-md border px-3 py-2 text-sm"
        data-testid="retro-action"
      >
        <ItemTypeIcon :type="action.type" />
        <RouterLink
          class="font-mono text-xs hover:underline"
          :to="`${projectItemsPath(slug, projectKey)}/${action.itemKey}`"
          data-testid="retro-action-key"
          >{{ action.itemKey }}</RouterLink
        >
        <span class="min-w-0 flex-1 truncate">{{ action.title }}</span>
        <StateBadge :name="action.stateName" :category="action.stateCategory" />
        <span
          class="text-muted-foreground inline-flex items-center gap-1.5 text-xs"
          data-testid="retro-action-assignee"
        >
          <template v-if="action.assignee">
            <UserAvatar
              size="sm"
              :name="action.assignee.displayName"
              :is-agent="action.assignee.isAgent"
              :src="avatarUrl(action.assignee.id, action.assignee.avatarKey)"
            />
            {{ action.assignee.displayName }}
          </template>
          <template v-else>Unassigned</template>
        </span>
        <span v-if="action.dueDate" class="text-muted-foreground text-xs">
          Due {{ action.dueDate }}
        </span>
        <button
          v-if="canEdit"
          type="button"
          class="text-muted-foreground hover:text-foreground disabled:opacity-50"
          :disabled="removing === action.id"
          :aria-label="`Unlink ${action.itemKey} from this retro`"
          title="Unlink from this retro (the item stays)"
          @click="unlink(action)"
        >
          <Unlink class="size-4" />
        </button>
      </li>
    </ul>
  </section>
</template>
