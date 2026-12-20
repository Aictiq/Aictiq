import { computed, ref, toValue, type MaybeRefOrGetter } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useRouter } from 'vue-router'

import { getProject, hasProjectRole } from '@/api/projects'
import { listRetros, retrosKey, startRetro, type RetroSummary } from '@/api/retros'
import type { Sprint } from '@/api/sprints'
import { useToast } from '@/composables/useToast'
import { retroPath } from '@/router/paths'

/**
 * A sprint screen's link to its retros. The team's retro list is read once and maps each
 * sprint to its retro, so the sprint API stays as it is. Starting one is offered to whoever
 * may write in the project, on an active or completed sprint without a retro, and opens it.
 */
export function useSprintRetros(
  slug: MaybeRefOrGetter<string>,
  projectKey: MaybeRefOrGetter<string>,
  teamId: MaybeRefOrGetter<string>,
) {
  const client = useQueryClient()
  const router = useRouter()
  const toast = useToast()
  const starting = ref<string | null>(null)

  const retros = useQuery({
    queryKey: computed(() => retrosKey(toValue(slug), toValue(teamId))),
    queryFn: () => listRetros(toValue(slug), toValue(teamId)),
  })
  // The same key the item pages use for the project.
  const project = useQuery({
    queryKey: computed(() => [toValue(slug), toValue(projectKey), 'project']),
    queryFn: () => getProject(toValue(slug), toValue(projectKey)),
  })
  const canStart = computed(
    () =>
      hasProjectRole(project.data.value?.role, 'member') &&
      project.data.value?.isArchived === false,
  )
  const bySprint = computed(
    () => new Map((retros.data.value ?? []).map((retro) => [retro.sprintId, retro])),
  )

  const retroFor = (sprintId: string): RetroSummary | undefined => bySprint.value.get(sprintId)
  const mayStart = (sprint: Pick<Sprint, 'id' | 'state'>) =>
    canStart.value && sprint.state !== 'planned' && retros.isSuccess.value && !retroFor(sprint.id)
  const linkTo = (retroId: string) =>
    retroPath(toValue(slug), toValue(projectKey), toValue(teamId), retroId)

  async function start(sprint: Pick<Sprint, 'id'>) {
    if (starting.value) return
    starting.value = sprint.id
    try {
      const retro = await startRetro(toValue(slug), sprint.id)
      client.setQueryData(['retro', toValue(slug), retro.id], retro)
      void client.invalidateQueries({ queryKey: retrosKey(toValue(slug), toValue(teamId)) })
      await router.push(linkTo(retro.id))
    } catch (error) {
      toast.error(error, 'The retro could not be started.')
    } finally {
      starting.value = null
    }
  }

  return { retroFor, mayStart, linkTo, start, starting }
}
