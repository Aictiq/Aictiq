<script setup lang="ts">
import { RouterLink } from 'vue-router'
import type { Notification } from '@/api/notifications'
import { factoryRunPath } from '@/router/paths'
import { useOrganizationsStore } from '@/stores/organizations'
import NotificationRow from '@/components/notifications/NotificationRow.vue'

defineProps<{ entries: Notification[] }>()
const emit = defineEmits<{ select: [entry: Notification] }>()
const organizations = useOrganizationsStore()

function destination(entry: Notification) {
  const organization = organizations.organizations.find((org) => org.id === entry.organizationId)
  const slug = organization?.slug
  if (slug && entry.runId && organization?.canOperateFactory) {
    return factoryRunPath(slug, entry.runId)
  }
  if (slug && entry.sprintId && entry.teamId && entry.projectKey) {
    return {
      name: 'sprint-detail',
      params: {
        slug,
        projectKey: entry.projectKey,
        teamId: entry.teamId,
        sprintId: entry.sprintId,
      },
    }
  }
  const key = entry.itemKey
  const separator = key?.lastIndexOf('-') ?? -1
  if (!slug || !key || separator < 1) return '/inbox'
  return {
    name: 'item-detail',
    params: { slug, projectKey: key.slice(0, separator), itemKey: key },
  }
}
</script>

<template>
  <ul class="divide-border divide-y">
    <li v-for="entry in entries" :key="entry.id">
      <RouterLink
        :to="destination(entry)"
        class="hover:bg-accent focus-visible:bg-accent flex gap-3 px-4 py-3 outline-none"
        :class="!entry.readAt && 'bg-muted/40'"
        @click="emit('select', entry)"
      >
        <NotificationRow :entry="entry" />
        <span
          v-if="!entry.readAt"
          class="bg-primary mt-1.5 size-2 shrink-0 rounded-full"
          aria-label="Unread"
        />
      </RouterLink>
    </li>
  </ul>
</template>
