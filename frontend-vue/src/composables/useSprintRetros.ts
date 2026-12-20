import { computed, ref, toValue, type MaybeRefOrGetter } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useRouter } from 'vue-router'

import { getSubscription } from '@/api/billing'
import { getProject, hasProjectRole } from '@/api/projects'
import { listRetros, retrosKey, startRetro, type RetroSummary } from '@/api/retros'
import type { RetroTemplateChoice } from '@/api/retroTemplates'
import type { Sprint } from '@/api/sprints'
import { useToast } from '@/composables/useToast'
import { retroPath } from '@/router/paths'

/**
 * A sprint screen's link to its retros. The team's retro list is read once and maps each
 * sprint to its retro, so the sprint API stays as it is. Starting one is offered to whoever
 * may write in the project, on an active or completed sprint without a retro: `choose` opens
 * the template choice for a sprint, and `start` starts it from the chosen template and opens it.
 * Not while the project is archived or the organization read-only: the API would refuse.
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
  /** The sprint whose retro template is being chosen; null while no choice is open. */
  const choosing = ref<Pick<Sprint, 'id' | 'name'> | null>(null)

  const retros = useQuery({
    queryKey: computed(() => retrosKey(toValue(slug), toValue(teamId))),
    queryFn: () => listRetros(toValue(slug), toValue(teamId)),
  })
  // The same key the item pages use for the project.
  const project = useQuery({
    queryKey: computed(() => [toValue(slug), toValue(projectKey), 'project']),
    queryFn: () => getProject(toValue(slug), toValue(projectKey)),
  })
  // The shell's payment banner reads the same query, so this costs no extra request.
  const subscription = useQuery({
    queryKey: computed(() => ['billing-subscription', toValue(slug)]),
    queryFn: () => getSubscription(toValue(slug)),
    staleTime: 5 * 60_000,
    retry: false,
  })
  const canStart = computed(
    () =>
      hasProjectRole(project.data.value?.role, 'member') &&
      project.data.value?.isArchived === false &&
      subscription.data.value?.readOnly !== true,
  )
  const bySprint = computed(
    () => new Map((retros.data.value ?? []).map((retro) => [retro.sprintId, retro])),
  )

  const retroFor = (sprintId: string): RetroSummary | undefined => bySprint.value.get(sprintId)
  const mayStart = (sprint: Pick<Sprint, 'id' | 'state'>) =>
    canStart.value && sprint.state !== 'planned' && retros.isSuccess.value && !retroFor(sprint.id)
  const linkTo = (retroId: string) =>
    retroPath(toValue(slug), toValue(projectKey), toValue(teamId), retroId)

  const choose = (sprint: Pick<Sprint, 'id' | 'name'>) => {
    choosing.value = sprint
  }

  async function start(sprint: Pick<Sprint, 'id'>, choice: RetroTemplateChoice) {
    if (starting.value) return
    starting.value = sprint.id
    try {
      const retro = await startRetro(toValue(slug), sprint.id, choice)
      choosing.value = null
      client.setQueryData(['retro', toValue(slug), retro.id], retro)
      void client.invalidateQueries({ queryKey: retrosKey(toValue(slug), toValue(teamId)) })
      await router.push(linkTo(retro.id))
    } catch (error) {
      toast.error(error, 'The retro could not be started.')
    } finally {
      starting.value = null
    }
  }

  return { retroFor, mayStart, linkTo, choose, choosing, start, starting }
}
