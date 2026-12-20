<script setup lang="ts">
import { ref } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'
import { reactToComment, unreactFromComment, type WorkItemComment } from '@/api/comments'
import ReactionBar from '@/components/common/ReactionBar.vue'
import { useToast } from '@/composables/useToast'

/** An item comment's reactions: the shared bar, saved against the item's comments. */
const props = defineProps<{
  slug: string
  itemKey: string
  comment: WorkItemComment
  canReact: boolean
}>()
const client = useQueryClient()
const toast = useToast()
const saving = ref(false)

async function toggle(emoji: string) {
  if (!props.canReact || saving.value) return
  saving.value = true
  try {
    const reacted = props.comment.reactions.some(
      (reaction) => reaction.emoji === emoji && reaction.reactedByMe,
    )
    const change = reacted ? unreactFromComment : reactToComment
    await change(props.slug, props.itemKey, props.comment.id, emoji)
    await client.invalidateQueries({ queryKey: [props.slug, props.itemKey, 'comments'] })
  } catch (error) {
    toast.saveFailed(error, 'Your reaction could not be saved.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <ReactionBar :reactions="comment.reactions" :can-react="canReact" :busy="saving" @toggle="toggle">
    <slot />
  </ReactionBar>
</template>
