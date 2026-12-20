<script setup lang="ts">
import { ref } from 'vue'
import { ChevronDown, ChevronRight } from '@lucide/vue'

import { avatarUrl } from '@/api/profile'
import type { RetroAction, RetroPreviousRetro } from '@/api/retros'
import ItemTypeIcon from '@/components/common/ItemTypeIcon.vue'
import StateBadge from '@/components/common/StateBadge.vue'
import UserAvatar from '@/components/common/UserAvatar.vue'
import { projectItemsPath, retroPath } from '@/router/paths'

/**
 * What the team's previous retro left open, shown above the board in every phase: its actions
 * whose item is not completed or removed, each as the item is now. Nothing shows for a team's
 * first retro; a short line says so when everything from last time is closed, or when the
 * list could not be loaded.
 */
defineProps<{
  slug: string
  projectKey: string
  teamId: string
  previousRetro: RetroPreviousRetro | null
  actions: RetroAction[]
  error: boolean
}>()
const open = ref(true)
</script>

<template>
  <section
    v-if="previousRetro || error"
    class="border-border mt-6 rounded-lg border p-4"
    aria-labelledby="retro-previous-title"
    data-testid="retro-previous-actions"
  >
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h2 id="retro-previous-title" class="text-sm font-semibold">
        <button
          type="button"
          class="flex items-center gap-1.5"
          :aria-expanded="open"
          aria-controls="retro-previous-list"
          data-testid="retro-previous-toggle"
          @click="open = !open"
        >
          <component :is="open ? ChevronDown : ChevronRight" class="size-4" aria-hidden="true" />
          Previous actions
          <span v-if="!error" class="text-muted-foreground font-normal"
            >({{ actions.length }} open)</span
          >
        </button>
      </h2>
      <RouterLink
        v-if="previousRetro"
        class="text-muted-foreground text-xs hover:underline"
        :to="retroPath(slug, projectKey, teamId, previousRetro.id)"
        data-testid="retro-previous-link"
        >From the {{ previousRetro.sprintName }} retro</RouterLink
      >
    </div>
    <div v-show="open" id="retro-previous-list">
      <p v-if="error" class="text-destructive mt-2 text-sm" data-testid="retro-previous-error">
        The previous retro's actions could not be loaded.
      </p>
      <p v-else-if="!actions.length" class="text-muted-foreground mt-2 text-sm">
        Everything from last time is done or dropped.
      </p>
      <ul v-else class="mt-3 space-y-1.5">
        <li
          v-for="action in actions"
          :key="action.id"
          class="bg-background flex flex-wrap items-center gap-x-3 gap-y-1 rounded-md border px-3 py-2 text-sm"
          data-testid="retro-previous-action"
        >
          <ItemTypeIcon :type="action.type" />
          <RouterLink
            class="font-mono text-xs hover:underline"
            :to="`${projectItemsPath(slug, projectKey)}/${action.itemKey}`"
            >{{ action.itemKey }}</RouterLink
          >
          <span class="min-w-0 flex-1 truncate">{{ action.title }}</span>
          <StateBadge :name="action.stateName" :category="action.stateCategory" />
          <span class="text-muted-foreground inline-flex items-center gap-1.5 text-xs">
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
        </li>
      </ul>
    </div>
  </section>
</template>
