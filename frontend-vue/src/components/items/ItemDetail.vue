<script setup lang="ts">
import { useEventListener, useResizeObserver, useTimeoutFn } from '@vueuse/core'
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, watch, type ComponentPublicInstance } from 'vue'
import { useQueries, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useRoute, useRouter } from 'vue-router'
import {
  Bot,
  Check,
  Copy,
  CopyPlus,
  GitBranch,
  Link,
  Pencil,
  Plus,
  Reply,
  Save,
  SquareTerminal,
  Trash2,
  X,
} from '@lucide/vue'
import {
  attachmentAccept,
  attachmentUrl,
  commitAttachment,
  settleAttachments,
  uploadAttachment,
} from '@/api/attachments'
import {
  createComment,
  deleteComment,
  listComments,
  updateComment,
  type WorkItemComment,
} from '@/api/comments'
import { itemHistory } from '@/api/history'
import {
  createItem,
  deleteItem,
  duplicateItem,
  getItem,
  itemDeletePreview,
  listItemAncestors,
  listItemChildren,
  listWatchers,
  moveItem,
  releaseItem,
  reparentItem,
  transitionItem,
  unwatchItem,
  editItem,
  watchItem,
  type WorkItem,
  type WorkItemPriority,
  type WorkItemType,
} from '@/api/items'
import { boardMove, getBoard } from '@/api/boards'
import { listMembers } from '@/api/members'
import { listTeams } from '@/api/teams'
import { listSprints } from '@/api/sprints'
import { avatarUrl } from '@/api/profile'
import { addItemLabel, listLabels, removeItemLabel, type Label } from '@/api/labels'
import { listItemRuns, listRuns, type Run } from '@/api/runs'
import { getProject, hasProjectRole, listProjectMembers } from '@/api/projects'
import { createGitHubBranch, listGitHubBindings } from '@/api/github'
import { listLinks, listRelations } from '@/api/relations'
import { listWorkflows } from '@/api/workflows'
import ClaimBanner from '@/components/common/ClaimBanner.vue'
import DeleteConfirmDialog from '@/components/common/DeleteConfirmDialog.vue'
import LabelChip from '@/components/common/LabelChip.vue'
import LabelPicker from '@/components/common/LabelPicker.vue'
import Markdown from '@/components/common/Markdown.vue'
import MarkdownEditor from '@/components/common/MarkdownEditor.vue'
import PriorityIcon from '@/components/common/PriorityIcon.vue'
import TimeTrackingPopover from '@/components/common/TimeTrackingPopover.vue'
import ParentPickerDialog from '@/components/items/ParentPickerDialog.vue'
import ItemTypeIcon from '@/components/common/ItemTypeIcon.vue'
import UserAvatar from '@/components/common/UserAvatar.vue'
import RunStageBadges from '@/components/factory/RunStageBadges.vue'
import RunStatusBadge from '@/components/factory/RunStatusBadge.vue'
import RefinementPanel from '@/components/items/RefinementPanel.vue'
import CommentReactions from '@/components/items/CommentReactions.vue'
import StartRunDialog from '@/components/factory/StartRunDialog.vue'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { branchName } from '@/api/relations'
import type { TimeTrackingItem } from '@/api/time-tracking'
import { useItemModal } from '@/composables/useItemModal'
import { useCommands } from '@/composables/useCommands'
import { usePageTitle } from '@/composables/useDocumentTitle'
import { since } from '@/lib/claims'
import { type Mentionable, uniqueMentionToken } from '@/lib/mentions'
import { factoryRunPath } from '@/router/paths'
import { useProjectRealtime } from '@/composables/useProjectRealtime'
import { useToast } from '@/composables/useToast'
import { useOrganizationsStore } from '@/stores/organizations'
import { useSessionStore } from '@/stores/session'
import { useProjectsStore } from '@/stores/projects'
import { useTeamsStore } from '@/stores/teams'
import {
  isLiveRun,
  runDuration,
  runRequesterLabel,
  runScheduledLabel,
  runStatusLabel,
  startRunButton,
} from '@/lib/runs'
import { resumeCommand } from '@/lib/resumeCommand'
import { pullRequestLabel } from '@/lib/repositories'
import { toApiError } from '@/utils/api'

/**
 * One work item: its page when opened by URL (`ItemDetailView`) and the dialog when opened
 * from a list (`ItemDetailDialog`). `modal` only changes how it leaves and where child links go.
 */
const props = defineProps<{ slug: string; projectKey: string; itemKey: string; modal?: boolean }>()
const emit = defineEmits<{ close: [] }>()
const router = useRouter()
const route = useRoute()
const itemModal = useItemModal()
const client = useQueryClient()
const toast = useToast()
const tab = ref<'comments' | 'activity' | 'relations'>('comments')
const item = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey]),
  queryFn: () => getItem(props.slug, props.itemKey),
})
/** The comment a link names with `#comment-<id>`, as an email or a search result does. */
const linkedCommentId = computed(() => /^#comment-(.+)$/.exec(route.hash)?.[1] ?? null)
const comments = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'comments']),
  queryFn: () => loadComments(),
})
/** The newest page, and older ones only as far back as the comment the URL links to. */
async function loadComments() {
  const { slug, itemKey } = props
  const linked = linkedCommentId.value
  const newest = await listComments(slug, itemKey, { order: 'desc' })
  const loaded = new Map(newest.items.map((entry) => [entry.id, entry]))
  for (let page = 2; linked && !loaded.has(linked) && loaded.size < newest.totalCount; page++) {
    const older = await listComments(slug, itemKey, { page, order: 'desc' })
    if (older.items.length === 0) break
    // A comment added meanwhile shifts the pages, so one entry can arrive twice.
    for (const entry of older.items) loaded.set(entry.id, entry)
  }
  return { ...newest, items: [...loaded.values()] }
}
// Comments already in the cache were loaded without this link in mind.
watch(
  linkedCommentId,
  (id) => {
    const cached = comments.data.value
    if (id && cached && !cached.items.some((entry) => entry.id === id)) void comments.refetch()
  },
  { immediate: true },
)
const history = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'history']),
  queryFn: () => itemHistory(props.slug, props.itemKey),
})
const relations = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'relations']),
  queryFn: () => listRelations(props.slug, props.itemKey),
})
const links = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'links']),
  queryFn: () => listLinks(props.slug, props.itemKey),
})
const watchers = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'watchers']),
  queryFn: () => listWatchers(props.slug, props.itemKey),
})
const currentItem = computed(() => item.data.value ?? null)
usePageTitle(() =>
  currentItem.value ? `${currentItem.value.key} ${currentItem.value.title}` : null,
)
const children = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'children']),
  queryFn: () => listItemChildren(props.slug, props.itemKey),
  // Epics are portfolio containers. Their children belong in planning, not in the
  // execution-focused child-work list shown on an item.
  enabled: computed(
    () => currentItem.value?.type !== undefined && currentItem.value.type !== 'epic',
  ),
})
const childItems = computed(() => children.data.value ?? [])
const workflow = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'workflows']),
  queryFn: () => listWorkflows(props.slug, props.projectKey),
})
const board = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'item-board', currentItem.value?.teamId]),
  queryFn: () => getBoard(props.slug, currentItem.value!.teamId!, { take: 0 }),
  enabled: computed(() => currentItem.value?.teamId != null),
})
const workflowStates = computed(() => workflow.data.value?.flatMap((entry) => entry.states) ?? [])
const boardColumnForState = computed(() => {
  const columns = board.data.value?.columns ?? []
  return new Map(
    columns.flatMap((column) => column.stateIds.map((stateId) => [stateId, column.name])),
  )
})
const boardIsLoading = computed(() => currentItem.value?.teamId != null && board.isPending.value)
const statusOptions = computed(() =>
  workflowStates.value.map((state) => ({
    ...state,
    column: boardColumnForState.value.get(state.id),
  })),
)
const selectedStateId = ref('')
const changingStatus = ref(false)
const statusError = ref<string | null>(null)
const commentItems = computed(() => comments.data.value?.items ?? [])
/**
 * Jira-style threads, newest first: each top-level comment with its replies beneath it, which
 * read oldest first like a conversation. A reply whose first comment is not on this page
 * still shows, as a thread of its own.
 */
const threads = computed(() => {
  const entries = [...commentItems.value]
  // Keep a draft visible if a newly added comment pushes it off this page of results.
  const draft = editingComment.value?.entry
  if (draft && !entries.some((entry) => entry.id === draft.id)) entries.push(draft)
  const ids = new Set(entries.map((entry) => entry.id))
  const replies = new Map<string, WorkItemComment[]>()
  const roots: WorkItemComment[] = []
  for (const entry of entries) {
    if (entry.parentCommentId && ids.has(entry.parentCommentId))
      replies.set(entry.parentCommentId, [...(replies.get(entry.parentCommentId) ?? []), entry])
    else roots.push(entry)
  }
  return roots.map((root) => ({ root, replies: [...(replies.get(root.id) ?? [])].reverse() }))
})
const historyItems = computed(() => history.data.value?.items ?? [])
const relationItems = computed(() => relations.data.value ?? [])
const linkItems = computed(() => links.data.value ?? [])
const commitItems = computed(() => linkItems.value.filter((link) => link.kind === 'commit'))
const pullRequestItems = computed(() =>
  linkItems.value.filter((link) => link.kind === 'pullRequest'),
)
const branchItems = computed(() => linkItems.value.filter((link) => link.kind === 'branch'))
const watcherItems = computed(() => (Array.isArray(watchers.data.value) ? watchers.data.value : []))
const session = useSessionStore()
const organizations = useOrganizationsStore()
const projects = useProjectsStore()
const teams = useTeamsStore()
const usesSelectedProjectTeams = computed(
  () => organizations.currentSlug === props.slug && projects.currentKey === props.projectKey,
)
watch(
  () => usesSelectedProjectTeams.value && teams.status === 'unknown',
  (load) => {
    if (load) void teams.load()
  },
  { immediate: true },
)
// A dialog can open an item from another project without changing the sidebar's scope.
const otherProjectTeams = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'item-teams']),
  queryFn: () => listTeams(props.slug, props.projectKey),
  enabled: computed(() => !usesSelectedProjectTeams.value),
})
const teamOptions = computed(() =>
  usesSelectedProjectTeams.value ? teams.teams : (otherProjectTeams.data.value ?? []),
)
const currentTeamMissing = computed(() => {
  const teamId = currentItem.value?.teamId
  return teamId && !teamOptions.value.some((team) => team.id === teamId)
})
const teamsLoading = computed(() =>
  usesSelectedProjectTeams.value
    ? teams.status === 'unknown' || teams.status === 'loading'
    : otherProjectTeams.isPending.value,
)
const teamsFailed = computed(() =>
  usesSelectedProjectTeams.value ? teams.status === 'error' : otherProjectTeams.isError.value,
)
// Only fetched while something is actually claimed: the banner is the one place on this
// screen that needs a name for an id, and most items are not claimed.
const claimedBy = computed(() => currentItem.value?.claimedBy ?? null)
const people = useQuery({
  queryKey: computed(() => [props.slug, 'members', 'claimant']),
  queryFn: () => listMembers(props.slug, { pageSize: 100 }),
  enabled: computed(() => claimedBy.value !== null),
})
const project = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'project']),
  queryFn: () => getProject(props.slug, props.projectKey),
})
const mayComment = computed(
  () => hasProjectRole(project.data.value?.role, 'guest') && !project.data.value?.isArchived,
)
const mayAddSubtask = computed(
  () =>
    hasProjectRole(project.data.value?.role, 'member') &&
    !project.data.value?.isArchived &&
    (currentItem.value?.type === 'story' || currentItem.value?.type === 'bug'),
)
const subtaskTitle = ref('')
const subtaskOpen = ref(false)
const creatingSubtask = ref(false)
const subtaskInput = ref<HTMLInputElement | null>(null)
watch(
  () => [props.slug, props.itemKey],
  () => {
    subtaskOpen.value = false
    subtaskTitle.value = ''
  },
)
async function startSubtask() {
  subtaskOpen.value = true
  await nextTick()
  subtaskInput.value?.focus()
}
function cancelSubtask() {
  if (creatingSubtask.value) return
  subtaskOpen.value = false
  subtaskTitle.value = ''
}
async function createSubtask() {
  const current = currentItem.value
  const title = subtaskTitle.value.trim()
  if (!current || !mayAddSubtask.value || !title || creatingSubtask.value) return
  const slug = props.slug
  const projectKey = props.projectKey
  creatingSubtask.value = true
  try {
    const created = await createItem(slug, projectKey, {
      type: 'task',
      title,
      parentId: current.id,
      teamId: current.teamId,
    })
    client.setQueryData<WorkItem[]>([slug, current.key, 'children'], (items = []) =>
      items.some((entry) => entry.id === created.id) ? items : [...items, created],
    )
    if (props.itemKey === current.key && props.slug === slug) subtaskTitle.value = ''
    await Promise.all([
      client.invalidateQueries({ queryKey: [slug, current.key] }),
      client.invalidateQueries({ queryKey: [slug, projectKey, 'items'] }),
      ...(current.teamId
        ? [
            client.invalidateQueries({ queryKey: ['board', slug, projectKey, current.teamId] }),
            client.invalidateQueries({ queryKey: [slug, current.teamId, 'items', 'backlog'] }),
          ]
        : []),
    ])
  } catch (error) {
    toast.error(error, 'The subtask could not be created.')
  } finally {
    creatingSubtask.value = false
    await nextTick()
    if (props.itemKey === current.key && props.slug === slug) subtaskInput.value?.focus()
  }
}
const projectMembers = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'project-members']),
  queryFn: () => listProjectMembers(props.slug, props.projectKey),
})
// Everyone who can see the project can be tagged; the API resolves tags against the same set.
// Agents only by someone who may operate the factory: the API drops anyone else's agent tag.
const mentionables = computed<Mentionable[]>(() =>
  (projectMembers.data.value ?? [])
    .filter((member) => member.userId !== session.user?.id)
    .filter((member) => !member.isAgent || canOperateFactory.value)
    .map((member) => ({
      id: member.userId,
      name: member.displayName,
      avatarSrc: avatarUrl(member.userId, member.avatarKey),
      isAgent: member.isAgent,
      detail: member.email,
    })),
)
// A tag that fits two people reaches neither; the API says which, and the author hears it.
function warnAmbiguousMentions(saved: WorkItemComment) {
  const tokens = saved.ambiguousMentions ?? []
  if (tokens.length === 0) return
  const tags = tokens.map((token) => `@${token}`).join(', ')
  toast.warning(
    tokens.length === 1
      ? `${tags} matches more than one person.`
      : `${tags} each match more than one person.`,
    'Nobody was notified for it. Edit the comment and pick the person from the @ list.',
  )
}
const membersById = computed(
  () => new Map((projectMembers.data.value ?? []).map((member) => [member.userId, member])),
)
const githubBindings = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'github-bindings']),
  queryFn: () => listGitHubBindings(props.slug, props.projectKey),
})
const branchRepoId = ref<number | null>(null)
const creatingBranch = ref(false)
const holder = computed(() => {
  const member = people.data.value?.items.find((x) => x.userId === claimedBy.value)
  return member
    ? {
        id: member.userId,
        displayName: member.displayName,
        avatarKey: member.avatarKey,
        isAgent: member.isAgent,
      }
    : null
})
const releasing = ref(false)

// ── Agent runs ──────────────────────────────────────────────────────────────────────
// Factory details belong to operators, including the history shown on the item.
const canOperateFactory = computed(() => organizations.current?.canOperateFactory === true)
const runsQuery = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'runs']),
  queryFn: () => listItemRuns(props.slug, props.itemKey),
  enabled: canOperateFactory,
})
const itemRuns = computed(() =>
  canOperateFactory.value ? (runsQuery.data.value?.items ?? []) : [],
)
const liveRun = computed(() => itemRuns.value.find((entry) => isLiveRun(entry.status)) ?? null)
// Each subtask's newest implement run (retries and continuations are implement runs too),
// so a parent shows its children's progress; refine, chat and stage runs never replace it.
// Keyed under the child's 'runs' so anything that refreshes a child's runs refreshes this.
const childRunQueries = useQueries({
  queries: computed(() =>
    childItems.value.map((child) => ({
      queryKey: [props.slug, child.key, 'runs', 'latest-implement'],
      queryFn: () => listRuns(props.slug, { item: child.key, kind: 'implement', pageSize: 1 }),
      enabled: canOperateFactory.value,
      refetchInterval: (query: { state: { data?: { items: Run[] } } }) =>
        isLiveRun(query.state.data?.items[0]?.status) ? 30_000 : false,
    })),
  ),
})
// Only a loaded answer counts: a child still loading or whose runs failed to load shows nothing.
const childLatestRun = computed(() => {
  const latest = new Map<string, Run>()
  if (!canOperateFactory.value) return latest
  childItems.value.forEach((child, index) => {
    const run = childRunQueries.value[index]?.data?.items[0]
    if (run) latest.set(child.key, run)
  })
  return latest
})
const startRun = computed(() =>
  startRunButton({
    canOperateFactory: canOperateFactory.value,
    projectRole: project.data.value?.role ?? null,
    projectArchived: project.data.value?.isArchived ?? false,
    claimedBy: claimedBy.value,
    claimedByName: holder.value?.displayName ?? null,
    hasLiveRun: liveRun.value !== null,
  }),
)
// A mention continues the agent's implement run when there is one; before that it starts a
// chat run that only answers, so the hint offers a question rather than a follow-up.
const showAgentHint = computed(
  () => startRun.value.visible && !session.user?.isAgent && !runsQuery.isPending.value,
)
const hasImplementRun = computed(() =>
  itemRuns.value.some((entry) => (entry.kind ?? 'implement') === 'implement'),
)
const startRunOpen = ref(false)
const claimRun = computed(() =>
  liveRun.value && liveRun.value.agentId === claimedBy.value ? liveRun.value : null,
)
const claimRunLogTo = computed(() =>
  canOperateFactory.value && claimRun.value ? factoryRunPath(props.slug, claimRun.value.id) : null,
)

const commands = useCommands(() => [
  {
    id: 'items.start-run',
    group: 'Item',
    label: 'Hand this item to an agent',
    icon: '▶',
    keywords: 'start run agent factory dispatch ai playbook develop',
    when: () => startRun.value.visible,
    run: () => {
      startRunOpen.value = true
    },
  },
])
onBeforeUnmount(() => commands.dispose())

async function onDispatched() {
  // The dispatch claimed the item and may have moved it; the server is the truth.
  await Promise.all([
    client.invalidateQueries({ queryKey: [props.slug, props.itemKey, 'runs'] }),
    client.invalidateQueries({ queryKey: [props.slug, props.itemKey] }),
    runsQuery.refetch(),
  ])
}

const description = ref('')
const title = ref('')
const comment = ref('')
const saving = ref(false)
const conflict = ref(false)
const changingAssignee = ref(false)
const assigneeError = ref<string | null>(null)
const changingTeam = ref(false)
const teamError = ref<string | null>(null)
// ── Sprint ──────────────────────────────────────────────────────────────────────────
// Any open sprint of the item's team, not only the current and next one the backlog shows,
// so work can be planned several sprints ahead from the item itself.
const changingSprint = ref(false)
const sprintError = ref<string | null>(null)
const teamSprints = useQuery({
  queryKey: computed(() => [props.slug, currentItem.value?.teamId, 'sprint', 'sprints']),
  queryFn: () => listSprints(props.slug, currentItem.value!.teamId!),
  enabled: computed(() => currentItem.value?.teamId != null),
})
const currentSprint = computed(() =>
  (teamSprints.data.value ?? []).find((sprint) => sprint.id === currentItem.value?.sprintId),
)
const sprintOptions = computed(() =>
  (teamSprints.data.value ?? [])
    .filter((sprint) => sprint.state !== 'completed')
    .sort((a, b) => a.startsOn.localeCompare(b.startsOn)),
)
// Finished work of a completed sprint is that sprint's history and stays in it.
const sprintLocked = computed(
  () =>
    currentSprint.value?.state === 'completed' &&
    (currentItem.value?.stateCategory === 'completed' || currentItem.value?.stateCategory === 'removed'),
)
// ── Labels ──────────────────────────────────────────────────────────────────────────
// Applied one at a time through the item-scoped endpoints, which leave the item's version
// alone, so labelling never races a pending title or description edit into a 409.
const mayLabel = computed(
  () =>
    hasProjectRole(project.data.value?.role ?? 'guest', 'member') &&
    !project.data.value?.isArchived,
)
const projectLabels = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'labels']),
  queryFn: () => listLabels(props.slug, props.projectKey),
  enabled: mayLabel,
})
const itemLabelIds = computed(() => currentItem.value?.labels.map((label) => label.id) ?? [])
const savingLabels = ref(false)
const labelsError = ref<string | null>(null)
const priorities: { value: WorkItemPriority; label: string }[] = [
  { value: 'none', label: 'No priority' },
  { value: 'low', label: 'Low' },
  { value: 'medium', label: 'Medium' },
  { value: 'high', label: 'High' },
  { value: 'urgent', label: 'Urgent' },
]
// The server's estimation rules: stories carry points, tasks carry hours, bugs may carry
// both, and epics and features are estimated only by their children's rollup.
const usesPoints = computed(
  () => currentItem.value?.type === 'story' || currentItem.value?.type === 'bug',
)
const usesHours = computed(
  () => currentItem.value?.type === 'task' || currentItem.value?.type === 'bug',
)
type NumberField = 'points' | 'estimateHours' | 'remainingHours' | 'completedHours'
const drafts = ref<Record<NumberField, string>>({
  points: '',
  estimateHours: '',
  remainingHours: '',
  completedHours: '',
})
const savingPlanning = ref(false)
const planningError = ref<string | null>(null)
// ── Type ────────────────────────────────────────────────────────────────────────────
// The server owns the parent/child and estimation rules for a conversion; a refused change
// keeps the old type and every other field as they were, and says why.
const itemTypes: { value: WorkItemType; label: string }[] = [
  { value: 'epic', label: 'Epic' },
  { value: 'feature', label: 'Feature' },
  { value: 'story', label: 'Story' },
  { value: 'task', label: 'Task' },
  { value: 'bug', label: 'Bug' },
]
const mayChangeType = computed(
  () =>
    hasProjectRole(project.data.value?.role ?? 'guest', 'member') &&
    !project.data.value?.isArchived,
)
const changingType = ref(false)
const typeError = ref<string | null>(null)
watch(
  () => props.itemKey,
  () => (typeError.value = null),
)
useProjectRealtime(
  () => props.slug,
  () => props.projectKey,
  () => props.itemKey,
  undefined,
  (actorId) =>
    (projectMembers.data.value ?? []).find((member) => member.userId === actorId)?.displayName ??
    people.data.value?.items.find((member) => member.userId === actorId)?.displayName,
)
watch(
  item.data,
  (value, previous) => {
    if (value) {
      // A refetch (a save elsewhere, a realtime event) must not wipe what someone is typing:
      // the server's text only replaces the local copy while the two still agree.
      if (!previous || title.value === previous.title) title.value = value.title
      if (!previous || description.value === (previous.descriptionMarkdown ?? ''))
        description.value = value.descriptionMarkdown ?? ''
      selectedStateId.value = value.stateId
      for (const field of Object.keys(drafts.value) as NumberField[])
        drafts.value[field] = value[field] === null ? '' : String(value[field])
    }
  },
  { immediate: true },
)
const isDirty = computed(() => {
  const current = currentItem.value
  if (!current) return false
  return (
    title.value.trim() !== current.title ||
    description.value !== (current.descriptionMarkdown ?? '') ||
    comment.value.trim() !== '' ||
    reply.value.trim() !== '' ||
    commentEditDirty.value
  )
})
// The modal closes by changing `?item=` on the same route, which is a route *update* rather
// than a leave, so a global guard covers both it and the page's own navigation away.
const removeGuard = router.beforeEach((to, from) => {
  if (!isDirty.value) return true
  if (to.path === from.path && to.query.item === from.query.item) return true
  return askToLeave()
})
function warnBeforeUnload(event: BeforeUnloadEvent) {
  if (isDirty.value) event.preventDefault()
}
window.addEventListener('beforeunload', warnBeforeUnload)
onBeforeUnmount(() => {
  removeGuard()
  window.removeEventListener('beforeunload', warnBeforeUnload)
})
/** The open "save your changes?" question, answered by one of its three buttons. */
const leavePrompt = ref<{ resolve: (leave: boolean) => void } | null>(null)
const leaveError = ref<string | null>(null)
function askToLeave() {
  leaveError.value = null
  return new Promise<boolean>((resolve) => (leavePrompt.value = { resolve }))
}
function answerLeave(leave: boolean) {
  leavePrompt.value?.resolve(leave)
  leavePrompt.value = null
}
async function saveAndLeave() {
  if (saving.value || savingComment.value) return
  if (commentEditDirty.value && !(await saveCommentEdit())) {
    leaveError.value = editCommentError.value ?? 'Your comment could not be saved.'
    return
  }
  const current = currentItem.value
  const itemChanged =
    current &&
    (title.value.trim() !== current.title ||
      description.value !== (current.descriptionMarkdown ?? ''))
  if (!itemChanged || (await save())) answerLeave(true)
  else leaveError.value = conflict.value ? 'Someone changed this item first.' : 'Saving failed.'
}
function discardAndLeave() {
  const current = currentItem.value
  if (current) {
    title.value = current.title
    description.value = current.descriptionMarkdown ?? ''
  }
  comment.value = ''
  closeReply()
  closeCommentEdit()
  answerLeave(true)
}
const titleInput = ref<HTMLTextAreaElement | null>(null)
// Editor toolbars stick just below whichever header is sticky at this width: the phone bar
// below lg, the desktop header from lg up. Their height changes as the title wraps.
const mobileBar = ref<HTMLElement | null>(null)
const desktopHeader = ref<HTMLElement | null>(null)
const stickyTop = ref(0)
function measureStickyTop() {
  stickyTop.value = [mobileBar.value, desktopHeader.value].reduce(
    (total, element) =>
      element && getComputedStyle(element).position === 'sticky' ? total + element.offsetHeight : total,
    0,
  )
}
const stickyObserver = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measureStickyTop)
watch([mobileBar, desktopHeader], (elements, _old, cleanup) => {
  for (const element of elements) if (element) stickyObserver?.observe(element)
  measureStickyTop()
  cleanup(() => stickyObserver?.disconnect())
})
onBeforeUnmount(() => stickyObserver?.disconnect())
/** The title wraps instead of scrolling out of sight, so the box grows with it. */
function fitTitle() {
  const element = titleInput.value
  if (!element) return
  element.style.height = 'auto'
  element.style.height = `${element.scrollHeight}px`
}
watch([title, titleInput], () => void nextTick(fitTitle), { flush: 'post' })
function onTitleInput() {
  // A title is one line; pasted line breaks become spaces.
  if (/[\r\n]/.test(title.value)) title.value = title.value.replace(/[\r\n]+/g, ' ')
}
// Stories carry points; their hours live on the tasks under them.
const childHours = computed(() => {
  const sum = (field: 'estimateHours' | 'remainingHours' | 'completedHours') =>
    childItems.value.reduce((total, child) => total + (child[field] ?? 0), 0)
  return {
    estimate: sum('estimateHours'),
    remaining: sum('remainingHours'),
    completed: sum('completedHours'),
  }
})
/** The lists and the board show priority, points and hours, so they go stale with the item. */
function invalidateLists(current: WorkItem) {
  return Promise.all([
    client.invalidateQueries({ queryKey: [props.slug, props.itemKey, 'history'] }),
    client.invalidateQueries({ queryKey: [props.slug, props.projectKey, 'items'] }),
    ...(current.teamId
      ? [
          client.invalidateQueries({
            queryKey: ['board', props.slug, props.projectKey, current.teamId],
          }),
          client.invalidateQueries({ queryKey: [props.slug, current.teamId, 'items', 'backlog'] }),
        ]
      : []),
  ])
}
// ── Delete ──────────────────────────────────────────────────────────────────────────
// For good, with every item below it. The Removed state is how an item is set aside; this is
// how it stops existing, so the dialog first asks the server what would go with it.
const mayDelete = computed(
  () =>
    hasProjectRole(project.data.value?.role ?? 'guest', 'member') &&
    !project.data.value?.isArchived,
)
const deleteOpen = ref(false)
const deleting = ref(false)
const deleteError = ref<string | null>(null)
const deletePreview = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'delete-preview']),
  queryFn: () => itemDeletePreview(props.slug, props.itemKey),
  enabled: deleteOpen,
  gcTime: 0,
})
const doomedChildren = computed(() => deletePreview.data.value?.descendants ?? [])
function plural(count: number, one: string, many: string) {
  return `${count} ${count === 1 ? one : many}`
}
const deleteConsequences = computed(() => {
  const preview = deletePreview.data.value
  const counted = (count: number | undefined, one: string, many: string, fallback: string) =>
    count === undefined ? fallback : plural(count, one, many)
  return [
    counted(preview?.comments, 'comment', 'comments', 'comments'),
    `${counted(preview?.attachments, 'attached file', 'attached files', 'attached files')}, removed from storage`,
    `history, labels, watchers and ${counted(preview?.links, 'commit/PR link', 'commit/PR links', 'linked commits and PRs')}`,
    `${counted(preview?.relations, 'relation', 'relations', 'relations')} to other items`,
    'notifications, metrics and wiki references',
  ]
})
function openDelete() {
  deleteError.value = null
  deleteOpen.value = true
}
async function destroy() {
  const current = currentItem.value
  if (!current) return
  deleting.value = true
  deleteError.value = null
  try {
    const doomed = [current.key, ...doomedChildren.value.map((child) => child.key)]
    await deleteItem(props.slug, current.key)
    deleteOpen.value = false
    // Nothing is left to save, so leaving must not ask about unsaved edits.
    title.value = current.title
    description.value = current.descriptionMarkdown ?? ''
    comment.value = ''
    closeReply()
    for (const key of doomed) client.removeQueries({ queryKey: [props.slug, key] })
    await invalidateLists(current)
    await client.invalidateQueries({ queryKey: [props.slug, props.projectKey] })
    emit('close')
  } catch (error) {
    const problem = toApiError(error)
    deleteError.value = problem.problem?.detail ?? problem.title
  } finally {
    deleting.value = false
  }
}
async function editPlanning(changes: Partial<WorkItem>) {
  const current = item.data.value
  if (!current || savingPlanning.value) return
  savingPlanning.value = true
  planningError.value = null
  try {
    const updated = await editItem(props.slug, current, changes)
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    await invalidateLists(current)
  } catch (error) {
    const problem = toApiError(error)
    planningError.value = Object.values(problem.fieldErrors).flat()[0] ?? problem.title
    // Put the inputs back to what the server holds rather than leaving a value it refused.
    for (const field of Object.keys(drafts.value) as NumberField[])
      drafts.value[field] = current[field] === null ? '' : String(current[field])
  } finally {
    savingPlanning.value = false
  }
}
async function changeType(event: Event) {
  const select = event.target as HTMLSelectElement
  const current = item.data.value
  const type = select.value as WorkItemType
  if (!current || type === current.type || changingType.value) return
  const label = itemTypes.find((entry) => entry.value === type)?.label
  changingType.value = true
  typeError.value = null
  try {
    const updated = await editItem(props.slug, current, { type })
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    await Promise.all([
      invalidateLists(current),
      // The parent lists its children with their types.
      client.invalidateQueries({
        predicate: (query) => query.queryKey[0] === props.slug && query.queryKey[2] === 'children',
      }),
    ])
    toast.saved(`${current.key} changed to ${label}.`)
  } catch (error) {
    select.value = current.type
    const problem = toApiError(error)
    const reasons = Object.values(problem.fieldErrors).flat()
    typeError.value = `Could not change to ${label}: ${
      reasons.length ? reasons.join(' ') : (problem.problem?.detail ?? problem.title)
    }`
  } finally {
    changingType.value = false
  }
}
function changePriority(event: Event) {
  const priority = (event.target as HTMLSelectElement).value as WorkItemPriority
  if (priority !== currentItem.value?.priority) void editPlanning({ priority })
}
function commitNumber(field: NumberField) {
  const current = item.data.value
  if (!current) return
  const raw = String(drafts.value[field]).trim()
  const value = raw === '' ? null : Number(raw)
  if (value === current[field]) return
  if (
    value !== null &&
    (!Number.isFinite(value) || value < 0 || value > 9999.99 || !/^\d+(?:\.\d{1,2})?$/.test(raw))
  ) {
    planningError.value = 'Enter a number from 0 to 9999.99 with at most two decimals.'
    drafts.value[field] = current[field] === null ? '' : String(current[field])
    return
  }
  const changes: Partial<WorkItem> = { [field]: value }
  // A first estimate is also the first remaining figure; after that they move independently.
  if (
    field === 'estimateHours' &&
    current.estimateHours === null &&
    current.remainingHours === null
  )
    changes.remainingHours = value
  void editPlanning(changes)
}
async function changeStatus() {
  const current = item.data.value
  const toStateId = selectedStateId.value
  if (!current || !toStateId || current.stateId === toStateId) return

  changingStatus.value = true
  statusError.value = null
  try {
    // A board move also assigns a rank and enforces the destination's WIP limit. States
    // outside the board remain valid workflow transitions, including for unteamed items.
    const isBoardState = boardColumnForState.value.has(toStateId)
    const updated = isBoardState
      ? await boardMove(props.slug, current.key, { toStateId, version: current.version })
      : await transitionItem(props.slug, current.key, { toStateId, version: current.version })
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    // These screens use separate query keys and are often unmounted while the detail is
    // open. Marking them stale here guarantees they refetch when the user returns,
    // rather than waiting for a realtime event that may not arrive before navigation.
    await invalidateLists(current)
  } catch (error) {
    selectedStateId.value = current.stateId
    statusError.value = toApiError(error).title
  } finally {
    changingStatus.value = false
  }
}
async function save() {
  const current = item.data.value
  if (!current) return false
  saving.value = true
  conflict.value = false
  try {
    await editItem(props.slug, current, {
      title: title.value,
      descriptionMarkdown: description.value,
    })
    await Promise.all([
      client.invalidateQueries({ queryKey: [props.slug, props.itemKey] }),
      invalidateLists(current),
    ])
    toast.saved(`${current.key} saved.`)
    return true
  } catch (error) {
    conflict.value = (error as { status?: number }).status === 409
    // A conflict keeps its standing note below the description as well: the toast says what
    // happened, that line says what to do about it.
    toast.saveFailed(error, `${current.key} could not be saved.`)
    return false
  } finally {
    saving.value = false
  }
}
async function saveAndClose() {
  if (await save()) emit('close')
}
// The copy opens straight away so its "Copy of" title can be edited; the original stays as
// it was. Shown to whoever may delete, which is everyone who may create items here.
const duplicating = ref(false)
async function duplicate() {
  const current = item.data.value
  if (!current || duplicating.value) return
  duplicating.value = true
  try {
    const created = await duplicateItem(props.slug, current.key)
    toast.success(`${created.key} created.`, `A copy of ${current.key}.`)
    await invalidateLists(current)
    openChild(created.key)
  } catch (error) {
    toast.error(error, `${current.key} could not be duplicated.`)
  } finally {
    duplicating.value = false
  }
}
function openChild(key: string) {
  if (props.modal) itemModal.open(key)
  else void router.push(`/o/${props.slug}/p/${props.projectKey}/items/${key}`)
}
// ── Parent ──────────────────────────────────────────────────────────────────────────
// Re-parenting goes through /reparent, which checks the hierarchy and leaves every other
// field alone; the picker only offers types that may hold this one.
const parent = useQuery({
  queryKey: computed(() => [props.slug, props.itemKey, 'ancestors', currentItem.value?.parentId]),
  queryFn: async () => (await listItemAncestors(props.slug, props.itemKey))[0] ?? null,
  enabled: computed(() => currentItem.value?.parentId != null),
})
const parentPickerOpen = ref(false)
const changingParent = ref(false)
const parentError = ref<string | null>(null)
watch(
  () => props.itemKey,
  () => (parentError.value = null),
)
async function changeParent(next: WorkItem | null) {
  const current = currentItem.value
  if (!current || changingParent.value || (next?.id ?? null) === current.parentId) return
  changingParent.value = true
  parentError.value = null
  try {
    const updated = await reparentItem(props.slug, current.key, next?.key ?? null, current.version)
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    parentPickerOpen.value = false
    await Promise.all([
      invalidateLists(current),
      // Both the old and the new parent list their children.
      client.invalidateQueries({
        predicate: (query) => query.queryKey[0] === props.slug && query.queryKey[2] === 'children',
      }),
    ])
    toast.saved(next ? `${current.key} moved under ${next.key}.` : `${current.key} has no parent now.`)
  } catch (error) {
    const problem = toApiError(error)
    parentError.value =
      Object.values(problem.fieldErrors).flat()[0] ?? problem.problem?.detail ?? problem.title
    if (problem.status === 409) await item.refetch()
  } finally {
    changingParent.value = false
  }
}
async function changeTeam(event: Event) {
  const select = event.target as HTMLSelectElement
  const current = currentItem.value
  const teamId = select.value || null
  if (!current || current.teamId === teamId || changingTeam.value || !mayLabel.value) return
  changingTeam.value = true
  teamError.value = null
  try {
    const updated = await editItem(props.slug, current, { teamId })
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    await Promise.all([
      invalidateLists(current),
      invalidateLists(updated),
      // A team change clears the sprint server-side; refresh its cached capacity too.
      ...(current.sprintId
        ? [client.invalidateQueries({ queryKey: ['capacity', props.slug, current.sprintId, 'sprint'] })]
        : []),
      client.invalidateQueries({
        predicate: (query) => query.queryKey[0] === props.slug && query.queryKey[2] === 'children',
      }),
    ])
  } catch (error) {
    const problem = toApiError(error)
    teamError.value =
      Object.values(problem.fieldErrors).flat()[0] ?? problem.problem?.detail ?? problem.title
    if (problem.status === 409) await item.refetch()
    select.value = currentItem.value?.teamId ?? ''
  } finally {
    changingTeam.value = false
  }
}
async function changeSprint(event: Event) {
  const select = event.target as HTMLSelectElement
  const current = currentItem.value
  const sprintId = select.value || null
  if (!current || current.sprintId === sprintId || changingSprint.value || !mayLabel.value) return
  changingSprint.value = true
  sprintError.value = null
  try {
    const updated = await moveItem(
      props.slug,
      current.key,
      sprintId ? { sprintId, version: current.version } : { removeSprint: true, version: current.version },
    )
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    await Promise.all([
      invalidateLists(current),
      client.invalidateQueries({ queryKey: [props.slug, current.teamId, 'sprint'] }),
      client.invalidateQueries({ queryKey: ['taskboard', props.slug] }),
      client.invalidateQueries({
        predicate: (query) => query.queryKey[0] === props.slug && query.queryKey[2] === 'children',
      }),
    ])
  } catch (error) {
    const problem = toApiError(error)
    sprintError.value =
      Object.values(problem.fieldErrors).flat()[0] ?? problem.problem?.detail ?? problem.title
    if (problem.status === 409) await item.refetch()
    select.value = currentItem.value?.sprintId ?? ''
  } finally {
    changingSprint.value = false
  }
}
async function changeAssignee(event: Event) {
  const current = item.data.value
  const assigneeId = (event.target as HTMLSelectElement).value || null
  if (!current || current.assigneeId === assigneeId || changingAssignee.value) return
  changingAssignee.value = true
  assigneeError.value = null
  try {
    const updated = await editItem(props.slug, current, { assigneeId })
    client.setQueryData<WorkItem>([props.slug, props.itemKey], updated)
    await Promise.all([
      client.invalidateQueries({ queryKey: [props.slug, props.projectKey, 'items'] }),
      ...(current.teamId
        ? [
            client.invalidateQueries({
              queryKey: ['board', props.slug, props.projectKey, current.teamId],
            }),
          ]
        : []),
    ])
  } catch (error) {
    assigneeError.value = toApiError(error).title
  } finally {
    changingAssignee.value = false
  }
}
function onLabelCreated(label: Label) {
  client.setQueryData<Label[]>([props.slug, props.projectKey, 'labels'], (labels) =>
    labels ? [...labels, label] : [label],
  )
}
/**
 * The picker stays open for several picks in a row, so the item is updated optimistically
 * and the writes are chained: a quick add-then-remove of one label must reach the server
 * in that order. Any failure drops the optimistic copy and refetches the real one.
 */
let labelWrites = Promise.resolve()
function changeLabels(next: string[]) {
  const current = item.data.value
  if (!current) return
  const before = current.labels.map((label) => label.id)
  const added = next.filter((id) => !before.includes(id))
  const removed = before.filter((id) => !next.includes(id))
  if (!added.length && !removed.length) return
  const known = new Map(
    [...current.labels, ...(projectLabels.data.value ?? [])].map((label) => [label.id, label]),
  )
  client.setQueryData<WorkItem>([props.slug, props.itemKey], {
    ...current,
    labels: next.flatMap((id) => {
      const label = known.get(id)
      return label
        ? [{ id: label.id, name: label.name, color: label.color, group: label.group }]
        : []
    }),
  })
  labelsError.value = null
  savingLabels.value = true
  const write = labelWrites.then(async () => {
    try {
      await Promise.all([
        ...added.map((id) => addItemLabel(props.slug, current.key, id)),
        ...removed.map((id) => removeItemLabel(props.slug, current.key, id)),
      ])
    } catch (error) {
      labelsError.value = toApiError(error).title
      await client.invalidateQueries({ queryKey: [props.slug, props.itemKey], exact: true })
    }
  })
  labelWrites = write
  void write.then(async () => {
    if (labelWrites !== write) return
    savingLabels.value = false
    await Promise.all([
      invalidateLists(current),
      client.invalidateQueries({ queryKey: [props.slug, props.projectKey, 'labels'] }),
    ])
  })
}
const acceptedFiles = attachmentAccept
// The item exists, so a description's file is committed to it straight away.
async function uploadToDescription(file: File) {
  const current = item.data.value
  if (!current) throw new Error('The item is still loading.')
  const id = await uploadAttachment(props.slug, props.projectKey, file)
  await commitAttachment(props.slug, id, { itemId: current.id })
  return attachmentUrl(props.slug, id)
}
// A comment has no id until it is posted: its files stay pending (visible to their uploader)
// and are committed to the comment once it exists.
const pendingCommentFiles = new Set<string>()
const commentEditor = ref<{ uploading: boolean } | null>(null)
const sending = ref(false)
async function uploadToComment(file: File) {
  const id = await uploadAttachment(props.slug, props.projectKey, file)
  pendingCommentFiles.add(id)
  return attachmentUrl(props.slug, id)
}
async function addComment() {
  const body = comment.value.trim()
  if (!body || sending.value || commentEditor.value?.uploading) return
  sending.value = true
  try {
    const created = await createComment(props.slug, props.itemKey, body)
    warnAmbiguousMentions(created)
    const pending = [...pendingCommentFiles]
    pendingCommentFiles.clear()
    comment.value = ''
    await settleAttachments(props.slug, pending, body, { commentId: created.id })
    await client.invalidateQueries({ queryKey: [props.slug, props.itemKey, 'comments'] })
  } finally {
    sending.value = false
  }
}
// ── Edit and delete own comments ────────────────────────────────────────────────
const editingComment = ref<{ id: string; original: string; entry: WorkItemComment } | null>(null)
const commentDraft = ref('')
const editCommentError = ref<string | null>(null)
const savingComment = ref(false)
const editCommentEditor = ref<{ uploading: boolean } | null>(null)
function setEditCommentEditor(editor: Element | ComponentPublicInstance | null) {
  editCommentEditor.value = editor as { uploading: boolean } | null
}
const pendingEditFiles = new Set<string>()
const commentEditDirty = computed(
  () =>
    editingComment.value !== null &&
    (commentDraft.value !== editingComment.value.original || !!editCommentEditor.value?.uploading),
)
const commentValidation = computed(() =>
  !commentDraft.value.trim() || commentDraft.value.trim().length > 20_000
    ? 'Comment text of 1–20,000 characters is required.'
    : null,
)
const deletingComment = ref<WorkItemComment | null>(null)
const removingComment = ref(false)
const deleteCommentError = ref<string | null>(null)
function mayChangeComment(entry: WorkItemComment) {
  return mayComment.value && !entry.deletedAt && entry.author.id === session.user?.id
}
function startCommentEdit(entry: WorkItemComment) {
  if (!mayChangeComment(entry) || editingComment.value || savingComment.value) return
  editingComment.value = { id: entry.id, original: entry.bodyMarkdown, entry }
  commentDraft.value = entry.bodyMarkdown
  editCommentError.value = null
}
function closeCommentEdit() {
  editingComment.value = null
  commentDraft.value = ''
  editCommentError.value = null
  pendingEditFiles.clear()
}
async function uploadToCommentEdit(file: File) {
  const target = editingComment.value
  const slug = props.slug
  const id = await uploadAttachment(slug, props.projectKey, file)
  if (editingComment.value === target) pendingEditFiles.add(id)
  return attachmentUrl(slug, id)
}
async function saveCommentEdit() {
  const target = editingComment.value
  const entry = commentItems.value.find((entry) => entry.id === target?.id) ?? target?.entry
  if (
    !target ||
    !entry ||
    !mayChangeComment(entry) ||
    savingComment.value ||
    editCommentEditor.value?.uploading
  )
    return false
  if (commentValidation.value) {
    editCommentError.value = commentValidation.value
    return false
  }
  const slug = props.slug
  const key = props.itemKey
  const body = commentDraft.value.trim()
  const pending = [...pendingEditFiles]
  savingComment.value = true
  editCommentError.value = null
  try {
    warnAmbiguousMentions(await updateComment(slug, key, target.id, body))
    await settleAttachments(slug, pending, body, { commentId: target.id })
    if (editingComment.value === target) closeCommentEdit()
    await client.invalidateQueries({ queryKey: [slug, key, 'comments'] })
    return true
  } catch (error) {
    if (editingComment.value === target) {
      const problem = toApiError(error)
      editCommentError.value =
        problem.fieldErrors.bodyMarkdown?.join(' ') ?? problem.problem?.detail ?? problem.title
    }
    return false
  } finally {
    savingComment.value = false
  }
}
function askToDeleteComment(entry: WorkItemComment) {
  if (!mayChangeComment(entry)) return
  deleteCommentError.value = null
  deletingComment.value = entry
}
async function confirmDeleteComment() {
  const target = deletingComment.value
  if (!target || !mayChangeComment(target) || removingComment.value) return
  const slug = props.slug
  const key = props.itemKey
  removingComment.value = true
  deleteCommentError.value = null
  try {
    await deleteComment(slug, key, target.id)
    if (deletingComment.value === target) deletingComment.value = null
    await client.invalidateQueries({ queryKey: [slug, key, 'comments'] })
  } catch (error) {
    if (deletingComment.value === target) {
      const problem = toApiError(error)
      deleteCommentError.value = problem.problem?.detail ?? problem.title
    }
  } finally {
    removingComment.value = false
  }
}
watch(
  () => [props.slug, props.itemKey],
  () => {
    closeCommentEdit()
    deletingComment.value = null
  },
)
// A remote deletion or archive removes the editor along with its actions.
watch([commentItems, mayComment], () => {
  const editing = commentItems.value.find((entry) => entry.id === editingComment.value?.id)
  if (editingComment.value && (!mayComment.value || (editing && !mayChangeComment(editing))))
    closeCommentEdit()
  if (
    deletingComment.value &&
    !commentItems.value.some(
      (entry) => entry.id === deletingComment.value?.id && mayChangeComment(entry),
    )
  )
    deletingComment.value = null
})

// ── Replies ───────────────────────────────────────────────────────────────────────
// One reply box at a time, under the thread it answers. Replying to a reply tags that
// reply's author, since the thread's first author is the only one told otherwise.
const replyTo = ref<{ threadId: string; commentId: string } | null>(null)
const reply = ref('')
const replyEditor = ref<{ uploading: boolean; focus: () => void } | null>(null)
const replySending = ref(false)
const replyError = ref<string | null>(null)
const pendingReplyFiles = new Set<string>()
async function uploadToReply(file: File) {
  const id = await uploadAttachment(props.slug, props.projectKey, file)
  pendingReplyFiles.add(id)
  return attachmentUrl(props.slug, id)
}
function startReply(entry: WorkItemComment) {
  const threadId = entry.parentCommentId ?? entry.id
  if (replyTo.value?.commentId === entry.id) return void replyEditor.value?.focus()
  // A draft already under way is kept when the same thread is answered again.
  const keepDraft = replyTo.value?.threadId === threadId && reply.value.trim() !== ''
  const reopen = replyTo.value !== null
  replyTo.value = { threadId, commentId: entry.id }
  replyError.value = null
  if (!keepDraft)
    reply.value =
      entry.parentCommentId && entry.author.id !== session.user?.id
        ? `@${uniqueMentionToken({ id: entry.author.id, name: entry.author.displayName }, mentionables.value)} `
        : ''
  // A box that is already open keeps its editor, which the autofocus will not move again.
  if (reopen) void nextTick(() => replyEditor.value?.focus())
}
function closeReply() {
  replyTo.value = null
  reply.value = ''
  replyError.value = null
  pendingReplyFiles.clear()
}
async function sendReply() {
  const target = replyTo.value
  const body = reply.value.trim()
  if (!target || !body || replySending.value || replyEditor.value?.uploading) return
  replySending.value = true
  replyError.value = null
  try {
    const created = await createComment(props.slug, props.itemKey, body, target.threadId)
    warnAmbiguousMentions(created)
    const pending = [...pendingReplyFiles]
    closeReply()
    await settleAttachments(props.slug, pending, body, { commentId: created.id })
    await client.invalidateQueries({ queryKey: [props.slug, props.itemKey, 'comments'] })
  } catch (error) {
    const problem = toApiError(error)
    replyError.value = problem.problem?.detail ?? problem.title
  } finally {
    replySending.value = false
  }
}

// Once the item and its comments are both in, bring the comment the URL links to into view.
const root = ref<HTMLElement | null>(null)
const highlighted = ref<string | null>(null)
const linkedComment = shallowRef<Element | null>(null)
const settle = useTimeoutFn(() => { linkedComment.value = null }, 3000, { immediate: false })
function showLinkedComment() {
  linkedComment.value?.scrollIntoView({ block: 'center', behavior: 'smooth' })
}
watch(
  [commentItems, linkedCommentId, () => currentItem.value !== null],
  ([items, id, shown]) => {
    if (!id || !shown || highlighted.value === id || !items.some((entry) => entry.id === id)) return
    tab.value = 'comments'
    highlighted.value = id
    void nextTick(() => {
      // Searched within this item: its dialog can be open over its own page, same ids and all.
      linkedComment.value = root.value?.querySelector(`[id="comment-${id}"]`) ?? null
      showLinkedComment()
      settle.start()
    })
  },
  { immediate: true },
)
// Subtasks, runs and images above the comments load after them and push the comment away, so
// it is followed for a moment - unless the reader starts scrolling or typing.
useResizeObserver(root, showLinkedComment)
useEventListener(window, ['wheel', 'touchstart', 'pointerdown', 'keydown'], () => {
  linkedComment.value = null
}, { passive: true, capture: true })

async function copy(value: string) {
  await navigator.clipboard.writeText(value)
}
async function copyWithToast(value: string, message: string) {
  try {
    await copy(value)
    toast.success(message)
  } catch (error) {
    toast.error(error, 'Could not copy to the clipboard.')
  }
}
// The item's own page is its shareable address: it opens the same item from anywhere, a
// signed-out visitor is sent through login and back, and the API still decides access.
// Built from the route, not the current URL, so a link copied from the board dialog
// lands on the item rather than on the board.
function itemUrl() {
  const { href } = router.resolve({
    name: 'item-detail',
    params: { slug: props.slug, projectKey: props.projectKey, itemKey: props.itemKey },
  })
  return new URL(href, window.location.origin).toString()
}
const copyLink = () => copyWithToast(itemUrl(), 'Link copied')
// Nothing stops Aictiq continuing the same run meanwhile; the warning travels with the command.
const resumeConflictWarning =
  'Continuing by hand while Aictiq continues this run (Continue or an automatic continue) writes to the same session and checkout.'
async function copyResumeCommand(command: string, runnerName: string | null) {
  try {
    await copy(command)
    toast.success(
      `Resume command copied. Run it on ${runnerName ?? 'the run’s runner'}.`,
      resumeConflictWarning,
    )
  } catch (error) {
    toast.error(error, 'Could not copy to the clipboard.')
  }
}
// The key's own copy button answers with a check for a moment, so a click that put the
// key on the clipboard looks different from one that missed.
const keyCopied = ref(false)
let keyCopiedTimer: ReturnType<typeof setTimeout> | undefined
async function copyKey(key: string) {
  await copy(key)
  keyCopied.value = true
  clearTimeout(keyCopiedTimer)
  keyCopiedTimer = setTimeout(() => (keyCopied.value = false), 1500)
}
onBeforeUnmount(() => clearTimeout(keyCopiedTimer))
async function toggleWatch() {
  const current = item.data.value
  if (!current) return
  if (current.isWatching) await unwatchItem(props.slug, props.itemKey)
  else await watchItem(props.slug, props.itemKey)
  await Promise.all([item.refetch(), watchers.refetch()])
}
async function release() {
  releasing.value = true
  // Refetch rather than patching the cache: releasing can also change the assignee, and
  // the server is the one that knows what the item looks like afterwards.
  try {
    await releaseItem(props.slug, props.itemKey)
    await item.refetch()
  } finally {
    releasing.value = false
  }
}
watch(
  githubBindings.data,
  (bindings) => {
    if (branchRepoId.value === null && bindings?.length) branchRepoId.value = bindings[0]!.repoId
  },
  { immediate: true },
)
async function createBranch() {
  if (branchRepoId.value === null) return
  creatingBranch.value = true
  try {
    await createGitHubBranch(props.slug, props.itemKey, branchRepoId.value)
    await client.invalidateQueries({ queryKey: [props.slug, props.itemKey, 'links'] })
  } finally {
    creatingBranch.value = false
  }
}
function logged(updated: TimeTrackingItem) {
  const current = currentItem.value
  if (!current) return
  client.setQueryData<WorkItem>([props.slug, props.itemKey], { ...current, ...updated })
  void invalidateLists(current)
}
</script>
<template>
  <div
    v-if="currentItem"
    ref="root"
    class="grid min-w-0 w-full grid-cols-1 gap-0 [overflow-wrap:anywhere] lg:grid-cols-[minmax(0,1fr)_18rem] lg:gap-x-8"
    :class="modal ? 'p-5' : 'px-5 py-8'"
    :style="{ '--editor-toolbar-top': `${stickyTop}px` }"
    @keydown.meta.s.prevent="save"
    @keydown.ctrl.s.prevent="save"
  >
    <!-- On a phone the metadata rail follows the long description and activity stream,
         so its actions need a compact copy at the top where they remain discoverable. -->
    <div
      ref="mobileBar"
      class="bg-background sticky top-0 z-20 mb-5 flex min-h-13 min-w-0 shrink-0 flex-wrap items-center gap-2 py-2 lg:hidden"
    >
      <button
        class="border-input rounded border px-3"
        data-testid="item-save"
        :disabled="saving || !isDirty"
        aria-label="Save item"
        title="Save"
        @click="save"
      >
        <Save class="size-4" /></button
      ><button
        class="bg-primary text-primary-foreground inline-flex items-center gap-1.5 rounded px-3 text-sm whitespace-nowrap disabled:opacity-50"
        data-testid="item-save-close"
        :disabled="saving || !isDirty"
        @click="saveAndClose"
      >
        <Save class="size-4" /> Save &amp; close
      </button>
      <span
        v-if="isDirty"
        class="text-muted-foreground order-last w-full self-center text-xs sm:order-none sm:w-auto"
        title="There are unsaved changes"
        >Unsaved</span
      >
      <button
        v-if="modal"
        type="button"
        class="text-muted-foreground hover:text-foreground hover:bg-muted mr-1 ml-auto inline-flex shrink-0 items-center justify-center rounded px-1.5"
        aria-label="Close item"
        title="Close (Esc)"
        @click="emit('close')"
      >
        <X class="size-5" />
      </button>
    </div>

    <!-- On desktop the key, title and save actions stay at the top while the body scrolls,
         like the phone bar above. It spans both columns and bleeds into the side padding so
         nothing scrolling underneath shows at its edges. -->
    <header
      ref="desktopHeader"
      class="bg-background min-w-0 lg:sticky lg:top-0 lg:z-20 lg:col-span-full lg:-mx-5 lg:-mt-2 lg:mb-3 lg:flex lg:items-start lg:gap-x-8 lg:border-b lg:px-5 lg:py-2"
      data-testid="item-header"
    >
      <div class="min-w-0 lg:flex-1">
        <p class="text-muted-foreground hidden font-mono text-xs font-semibold lg:block">
          {{ currentItem.key }}
        </p>
        <label class="sr-only" for="item-title">Title</label>
        <textarea
          id="item-title"
          ref="titleInput"
          v-model="title"
          rows="1"
          maxlength="500"
          class="hover:border-input focus:border-input -mx-2 block w-[calc(100%+1rem)] resize-none overflow-hidden rounded border border-transparent bg-transparent px-2 py-0.5 text-2xl font-semibold leading-tight outline-none"
          @input="onTitleInput"
          @keydown.enter.prevent="save"
        />
      </div>
      <div class="hidden h-9 w-72 shrink-0 gap-2 lg:flex">
        <button
          class="border-input rounded border px-3"
          data-testid="item-save"
          :disabled="saving || !isDirty"
          aria-label="Save item"
          title="Save"
          @click="save"
        >
          <Save class="size-4" /></button
        ><button
          class="bg-primary text-primary-foreground inline-flex items-center gap-1.5 rounded px-3 text-sm disabled:opacity-50"
          data-testid="item-save-close"
          :disabled="saving || !isDirty"
          @click="saveAndClose"
        >
          <Save class="size-4" /> Save &amp; close
        </button>
        <span
          v-if="isDirty"
          class="text-muted-foreground self-center text-xs"
          title="There are unsaved changes"
          >Unsaved</span
        >
        <button
          v-if="modal"
          type="button"
          class="text-muted-foreground hover:text-foreground hover:bg-muted -mr-1 ml-auto inline-flex items-center justify-center rounded px-1.5"
          aria-label="Close item"
          title="Close (Esc)"
          @click="emit('close')"
        >
          <X class="size-5" />
        </button>
      </div>
    </header>

    <!-- Keep wide code and logs inside their own scroll boxes rather than sizing the grid. -->
    <section class="min-w-0">
      <ClaimBanner
        v-if="currentItem.claimedBy"
        class="mt-4"
        :claimed-by="currentItem.claimedBy"
        :claimed-at="currentItem.claimedAt"
        :claim-heartbeat-at="currentItem.claimHeartbeatAt"
        :holder="holder"
        :current-user-id="session.user?.id ?? null"
        :project-role="project.data.value?.role ?? null"
        :releasing="releasing"
        :live-run="claimRun"
        :run-log-to="claimRunLogTo"
        @release="release"
      />
      <RefinementPanel
        :slug="slug"
        :project-key="projectKey"
        :item="currentItem"
        :dirty="isDirty"
        :busy="liveRun !== null"
      />
      <div class="mt-3">
        <label class="font-label">Description</label
        ><MarkdownEditor
          v-model="description"
          :slug="slug"
          :project-key="projectKey"
          link-tickets
          class="mt-2"
          :upload="uploadToDescription"
          :accept="acceptedFiles"
        />
      </div>
      <p v-if="conflict" class="text-destructive mt-3 text-sm">
        Someone changed this item. Reload to compare before overwriting.
      </p>
      <section
        v-if="currentItem.type !== 'epic'"
        class="border-border mt-8 rounded-md border p-3"
        data-testid="item-subtasks"
      >
        <div class="flex items-center justify-between gap-3">
          <div>
            <p class="font-label">Subtasks</p>
            <p class="text-muted-foreground mt-1 text-xs">
              Tasks and other work directly under this item.
            </p>
          </div>
          <div class="flex items-center gap-2">
            <span v-if="!children.isPending.value" class="text-muted-foreground text-xs">{{
              childItems.length
            }}</span>
            <Button
              v-if="mayAddSubtask && !subtaskOpen"
              type="button"
              variant="outline"
              size="sm"
              :aria-label="`Add subtask to ${currentItem.key}`"
              @click="startSubtask"
            >
              <Plus class="size-3.5" /> Add subtask
            </Button>
          </div>
        </div>
        <p v-if="children.isPending.value" class="text-muted-foreground mt-3 text-sm">
          Loading subtasks…
        </p>
        <p v-else-if="children.isError.value" class="text-destructive mt-3 text-sm">
          Subtasks could not be loaded.
        </p>
        <p v-else-if="childItems.length === 0" class="text-muted-foreground mt-3 text-sm">
          No subtasks yet.
        </p>
        <div v-else class="mt-3 space-y-1">
          <button
            v-for="child in childItems"
            :key="child.id"
            type="button"
            class="hover:bg-muted flex w-full items-center gap-2 rounded px-2 py-1.5 text-left text-sm"
            @click="openChild(child.key)"
          >
            <span class="text-muted-foreground font-mono text-xs">{{ child.key }}</span
            ><span class="capitalize">{{ child.type }}</span
            ><span class="truncate font-medium">{{ child.title }}</span
            ><span
              v-if="child.estimateHours !== null || child.remainingHours !== null"
              class="text-muted-foreground ml-auto shrink-0 text-xs"
              :title="`Remaining ${child.remainingHours ?? 0}h of ${child.estimateHours ?? '-'}h estimated`"
              >{{ child.remainingHours ?? 0 }}h / {{ child.estimateHours ?? '-' }}h</span
            ><span
              v-if="childLatestRun.get(child.key)"
              class="shrink-0"
              :class="child.estimateHours === null && child.remainingHours === null && 'ml-auto'"
              :title="`Latest implementation run: ${runStatusLabel[childLatestRun.get(child.key)!.status]}`"
              data-testid="subtask-run-status"
              ><RunStatusBadge :status="childLatestRun.get(child.key)!.status" /></span
            ><span
              class="text-muted-foreground shrink-0 capitalize text-xs"
              :class="
                child.estimateHours === null &&
                child.remainingHours === null &&
                !childLatestRun.get(child.key) &&
                'ml-auto'
              "
              title="Workflow state"
              >{{ child.stateCategory }}</span
            >
          </button>
        </div>
        <form
          v-if="mayAddSubtask && subtaskOpen"
          class="mt-3 flex gap-2"
          @submit.stop.prevent="createSubtask"
        >
          <label class="sr-only" for="subtask-title">Subtask title</label>
          <input
            id="subtask-title"
            ref="subtaskInput"
            v-model="subtaskTitle"
            maxlength="500"
            class="border-input bg-background min-w-0 flex-1 rounded-md border px-3 py-1.5 text-sm"
            placeholder="Subtask title"
            :disabled="creatingSubtask"
            @keydown.stop
            @keydown.esc.prevent="cancelSubtask"
          />
          <Button type="submit" size="sm" :disabled="creatingSubtask || !subtaskTitle.trim()">
            {{ creatingSubtask ? 'Adding…' : 'Add' }}
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="sm"
            aria-label="Cancel subtask"
            :disabled="creatingSubtask"
            @click="cancelSubtask"
          >
            <X class="size-4" />
          </Button>
        </form>
      </section>
      <section
        v-if="canOperateFactory"
        class="border-border mt-8 rounded-md border p-3"
        data-testid="item-runs"
      >
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div class="min-w-0">
            <p class="font-label">
              Agent runs<span
                v-if="!runsQuery.isPending.value && itemRuns.length"
                class="text-muted-foreground ml-1.5"
                >{{ itemRuns.length }}</span
              >
            </p>
            <p class="text-muted-foreground mt-1 text-xs">
              An AI agent takes the item, follows a playbook on a runner, and reports back here with
              its pull request.
            </p>
          </div>
          <Button
            v-if="startRun.visible"
            size="sm"
            :disabled="startRun.disabledReason !== null"
            :title="startRun.disabledReason ?? undefined"
            data-testid="start-run-button"
            data-tour="start-run-button"
            @click="startRunOpen = true"
          >
            <Bot aria-hidden="true" />
            Hand to agent
          </Button>
        </div>
        <p
          v-if="startRun.visible && startRun.disabledReason"
          class="text-muted-foreground mt-2 text-right text-xs"
        >
          {{ startRun.disabledReason }}
        </p>
        <p v-if="runsQuery.isPending.value" class="text-muted-foreground mt-3 text-sm">
          Loading runs…
        </p>
        <p v-else-if="itemRuns.length === 0" class="text-muted-foreground mt-3 text-sm">
          No agent has worked on this item yet.
        </p>
        <div v-else class="mt-3 space-y-1">
          <div
            v-for="entry in itemRuns"
            :key="entry.id"
            class="hover:bg-muted flex w-full flex-wrap items-center gap-x-2.5 gap-y-0.5 rounded px-2 py-1.5 text-left text-sm"
          >
            <RunStatusBadge :status="entry.status" />
            <span>{{ entry.agentName ?? 'Agent' }}</span>
            <span
              v-if="runScheduledLabel(entry)"
              class="text-muted-foreground max-w-full text-xs"
              data-testid="run-scheduled"
              >{{ runScheduledLabel(entry) }}</span
            >
            <span v-if="entry.kind !== 'stage'" class="text-muted-foreground truncate text-xs">
              {{ entry.playbookName ?? '' }}
            </span>
            <RunStageBadges :run="entry" />
            <span
              v-if="runRequesterLabel(entry)"
              class="text-muted-foreground max-w-full text-xs italic"
            >
              {{ runRequesterLabel(entry) }}
            </span>
            <RouterLink
              v-if="entry.triggerCommentId"
              :to="{ hash: `#comment-${entry.triggerCommentId}` }"
              class="text-muted-foreground hover:text-foreground shrink-0 text-xs underline underline-offset-2"
              data-testid="run-trigger-comment"
              >{{
                entry.kind === 'chat'
                  ? 'Chat from a comment'
                  : entry.followsUpRunId
                    ? 'Follow-up from a comment'
                    : 'From a comment'
              }}</RouterLink
            >
            <span class="ml-auto flex min-w-0 max-w-full flex-wrap items-center gap-x-3 gap-y-2">
              <a
                v-if="entry.pullRequestUrl && (entry.pullRequestUrls?.length ?? 0) <= 1"
                :href="entry.pullRequestUrl"
                target="_blank"
                rel="noreferrer"
                class="text-muted-foreground hover:text-foreground text-xs underline underline-offset-2"
                >Pull request</a
              >
              <template v-else>
                <a
                  v-for="url in entry.pullRequestUrls ?? []"
                  :key="url"
                  :href="url"
                  target="_blank"
                  rel="noreferrer"
                  class="text-muted-foreground hover:text-foreground text-xs underline underline-offset-2"
                  data-testid="item-run-pr-link"
                  >{{ pullRequestLabel(url) }}</a
                >
              </template>
              <span v-if="runDuration(entry)" class="text-muted-foreground text-xs">{{
                runDuration(entry)
              }}</span>
              <template v-if="resumeCommand(entry)">
                <span
                  v-if="entry.runnerName"
                  class="text-muted-foreground text-xs"
                  data-testid="run-resume-runner"
                  >on {{ entry.runnerName }}</span
                >
                <button
                  type="button"
                  class="text-primary inline-flex items-center gap-1 text-xs underline underline-offset-2"
                  :title="`Copy a terminal command that resumes this run's session on its runner. ${resumeConflictWarning}`"
                  data-testid="run-resume-command"
                  @click="copyResumeCommand(resumeCommand(entry)!, entry.runnerName)"
                >
                  <SquareTerminal class="size-3.5 shrink-0" aria-hidden="true" />
                  Copy resume command
                </button>
              </template>
              <RouterLink
                :to="factoryRunPath(props.slug, entry.id)"
                class="text-primary text-xs underline underline-offset-2"
                >Open log</RouterLink
              >
            </span>
          </div>
        </div>
      </section>
      <nav class="mt-8 flex gap-2 border-b">
        <button
          v-for="entry in ['comments', 'activity', 'relations']"
          :key="entry"
          class="px-3 py-2 text-sm capitalize"
          :class="tab === entry && 'border-primary border-b-2'"
          @click="tab = entry as typeof tab"
        >
          {{ entry }}
        </button>
      </nav>
      <section v-if="tab === 'comments'" class="mt-4 space-y-4" data-image-gallery>
        <form v-if="mayComment" class="space-y-2" @submit.prevent="addComment">
          <p
            v-if="showAgentHint"
            class="border-border bg-muted/50 text-muted-foreground flex items-start gap-2 rounded-md border px-3 py-2 text-xs"
            :data-testid="hasImplementRun ? 'agent-feedback-hint' : 'agent-chat-hint'"
          >
            <Bot class="text-primary mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
            <span v-if="hasImplementRun">
              <strong class="text-foreground font-medium">Want changes?</strong>
              Tag the agent with <span class="text-foreground font-mono">@</span> in a comment and
              describe what to improve to request a follow-up.
            </span>
            <span v-else>
              <strong class="text-foreground font-medium">Have a question?</strong>
              Tag the agent with <span class="text-foreground font-mono">@</span> in a comment to
              chat about this item or the codebase. It answers in the thread and changes nothing;
              use Hand to agent to start the work.
            </span>
          </p>
          <MarkdownEditor
            ref="commentEditor"
            v-model="comment"
            :slug="slug"
            :project-key="projectKey"
            link-tickets
            compact
            placeholder="Add a comment - @ to tag someone, paste or drop images"
            :upload="uploadToComment"
            :accept="acceptedFiles"
            :mentionables="mentionables"
          />
          <div class="flex justify-end">
            <button
              class="bg-primary text-primary-foreground rounded px-3 py-1.5 text-sm disabled:opacity-50"
              :disabled="sending || commentEditor?.uploading || !comment.trim()"
            >
              {{ commentEditor?.uploading ? 'Uploading…' : 'Send' }}
            </button>
          </div>
        </form>
        <div
          v-for="thread in threads"
          :key="thread.root.id"
          class="border-border border-b py-3"
          data-testid="comment-thread"
        >
          <article
            v-for="entry in [thread.root, ...thread.replies]"
            :id="`comment-${entry.id}`"
            :key="entry.id"
            class="rounded-md px-2 py-2 transition-colors"
            :class="[
              entry.id !== thread.root.id && 'border-border ml-6 mt-1 border-l-2 pl-3',
              highlighted === entry.id && 'bg-primary/10',
            ]"
            data-testid="comment"
          >
            <div class="flex items-center gap-2">
              <UserAvatar
                :name="entry.author.displayName"
                :is-agent="entry.author.isAgent"
                :src="avatarUrl(entry.author.id, entry.author.avatarKey)"
                size="sm"
              />
              <strong class="text-sm">{{ entry.author.displayName }}</strong>
              <time
                class="text-muted-foreground text-xs"
                :datetime="entry.createdAt"
                :title="new Date(entry.createdAt).toLocaleString()"
                >{{ since(entry.createdAt) }}</time
              >
              <span
                v-if="entry.editedAt"
                class="text-muted-foreground text-xs"
                :title="`Edited ${new Date(entry.editedAt).toLocaleString()}`"
                >(edited)</span
              >
            </div>
            <p v-if="entry.deletedAt" class="text-muted-foreground mt-1 text-sm italic">
              This comment was deleted.
            </p>
            <template v-else>
              <form
                v-if="editingComment?.id === entry.id && mayChangeComment(entry)"
                class="mt-2 space-y-2"
                data-testid="edit-comment-form"
                @submit.prevent="saveCommentEdit"
                @keydown.meta.enter.prevent="saveCommentEdit"
                @keydown.ctrl.enter.prevent="saveCommentEdit"
              >
                <MarkdownEditor
                  :ref="setEditCommentEditor"
                  v-model="commentDraft"
                  :slug="slug"
                  :project-key="projectKey"
                  link-tickets
                  compact
                  autofocus
                  :disabled="savingComment"
                  :upload="uploadToCommentEdit"
                  :accept="acceptedFiles"
                  :mentionables="mentionables"
                />
                <p
                  v-if="commentValidation || editCommentError"
                  class="text-destructive text-xs"
                  role="alert"
                >
                  {{ commentValidation || editCommentError }}
                </p>
                <div class="flex justify-end gap-2">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    :disabled="savingComment || editCommentEditor?.uploading"
                    @click="closeCommentEdit"
                  >
                    Cancel
                  </Button>
                  <Button
                    size="sm"
                    :disabled="savingComment || editCommentEditor?.uploading || !!commentValidation"
                  >
                    {{ savingComment ? 'Saving…' : 'Save' }}
                  </Button>
                </div>
              </form>
              <Markdown
                v-else
                :slug="slug"
                :project-key="projectKey"
                :source="entry.bodyMarkdown"
                class="mt-1"
              />
              <CommentReactions
                :slug="slug"
                :item-key="itemKey"
                :comment="entry"
                :can-react="mayComment && entry.canReact !== false"
              >
                <button
                  v-if="!thread.root.deletedAt && mayComment"
                  type="button"
                  class="text-muted-foreground hover:text-foreground inline-flex items-center gap-1 text-xs"
                  :aria-label="`Reply to ${entry.author.displayName}`"
                  @click="startReply(entry)"
                >
                  <Reply class="size-3.5" aria-hidden="true" /> Reply
                </button>
                <template v-if="mayChangeComment(entry)">
                  <button
                    type="button"
                    class="text-muted-foreground hover:text-foreground inline-flex items-center gap-1 text-xs disabled:opacity-50"
                    :disabled="editingComment !== null || savingComment || removingComment"
                    @click="startCommentEdit(entry)"
                  >
                    <Pencil class="size-3.5" aria-hidden="true" /> Edit
                  </button>
                  <button
                    type="button"
                    class="text-muted-foreground hover:text-destructive inline-flex items-center gap-1 text-xs disabled:opacity-50"
                    :disabled="editingComment !== null || savingComment || removingComment"
                    @click="askToDeleteComment(entry)"
                  >
                    <Trash2 class="size-3.5" aria-hidden="true" /> Delete
                  </button>
                </template>
              </CommentReactions>
            </template>
          </article>
          <form
            v-if="replyTo?.threadId === thread.root.id"
            class="mt-2 ml-6 space-y-2 pl-3"
            data-testid="reply-form"
            @submit.prevent="sendReply"
            @keydown.meta.enter.prevent="sendReply"
            @keydown.ctrl.enter.prevent="sendReply"
          >
            <MarkdownEditor
              ref="replyEditor"
              v-model="reply"
              :slug="slug"
              :project-key="projectKey"
              link-tickets
              compact
              autofocus
              :placeholder="`Reply to ${thread.root.author.displayName}`"
              :upload="uploadToReply"
              :accept="acceptedFiles"
              :mentionables="mentionables"
            />
            <p v-if="replyError" class="text-destructive text-xs">{{ replyError }}</p>
            <div class="flex justify-end gap-2">
              <button type="button" class="rounded border px-3 py-1.5 text-sm" @click="closeReply">
                Cancel
              </button>
              <button
                class="bg-primary text-primary-foreground rounded px-3 py-1.5 text-sm disabled:opacity-50"
                :disabled="replySending || replyEditor?.uploading || !reply.trim()"
              >
                {{ replyEditor?.uploading ? 'Uploading…' : 'Reply' }}
              </button>
            </div>
          </form>
        </div>
      </section>
      <section v-else-if="tab === 'activity'" class="mt-4 space-y-3">
        <div v-for="entry in historyItems" :key="entry.eventId" class="text-sm">
          <strong>{{ entry.actor?.displayName ?? 'Unknown' }}</strong> changed
          {{ entry.changes.map((change) => change.field).join(', ') }}
          <time
            class="text-muted-foreground ml-1 text-xs"
            :datetime="entry.at"
            :title="new Date(entry.at).toLocaleString()"
            >{{ since(entry.at) }}</time
          >
        </div>
      </section>
      <section v-else class="mt-4 space-y-4">
        <div
          v-for="relation in relationItems"
          :key="`${relation.kind}-${relation.targetKey}`"
          class="text-sm"
        >
          {{ relation.direction }} <strong>{{ relation.targetKey }}</strong> -
          {{ relation.targetTitle }}
        </div>
        <a
          v-for="link in linkItems"
          :key="link.id"
          :href="link.url"
          class="block text-sm underline"
          >{{ link.title ?? link.url }}</a
        >
      </section>
    </section>
    <aside class="mt-8 min-w-0 space-y-5 lg:mt-0">
      <div class="flex items-start gap-2 rounded-md border p-3">
        <div class="min-w-0 flex-1">
          <div class="flex items-center gap-1.5">
            <p class="font-mono text-sm font-semibold">{{ currentItem.key }}</p>
            <button
              type="button"
              class="text-muted-foreground hover:text-foreground rounded p-1"
              :aria-label="`Copy ${currentItem.key}`"
              :title="keyCopied ? 'Copied' : 'Copy'"
              @click="copyKey(currentItem.key)"
            >
              <Check v-if="keyCopied" class="size-3.5" />
              <Copy v-else class="size-3.5" />
            </button>
          </div>
          <p class="mt-1 text-sm capitalize">
            {{ currentItem.type }} · {{ currentItem.stateCategory }}
          </p>
        </div>
        <div class="flex shrink-0 gap-1">
          <button
            type="button"
            class="text-muted-foreground hover:text-foreground hover:bg-muted rounded border p-1.5"
            aria-label="Copy link"
            title="Copy a link to this item"
            @click="copyLink"
          >
            <Link class="size-4" aria-hidden="true" /></button
          ><button
            type="button"
            class="text-muted-foreground hover:text-foreground hover:bg-muted rounded border p-1.5"
            aria-label="Copy branch name"
            title="Copy a git branch name for this item"
            @click="
              copyWithToast(branchName(currentItem.key, currentItem.title), 'Branch name copied')
            "
          >
            <GitBranch class="size-4" aria-hidden="true" /></button
          ><button
            type="button"
            class="text-muted-foreground hover:text-foreground hover:bg-muted rounded border p-1.5"
            aria-label="Copy commit prefix"
            :title="`Copy a commit message prefix (${currentItem.key}: )`"
            @click="copyWithToast(`${currentItem.key}: `, 'Commit prefix copied')"
          >
            <Check class="size-4" aria-hidden="true" />
          </button>
        </div>
      </div>
      <div v-if="mayChangeType" class="rounded-md border p-3">
        <label for="item-type" class="font-label">Type</label>
        <select
          id="item-type"
          :value="currentItem.type"
          class="border-input bg-background mt-2 w-full rounded border px-2 py-1.5 text-sm disabled:opacity-50"
          :disabled="changingType"
          @change="changeType"
        >
          <option v-for="entry in itemTypes" :key="entry.value" :value="entry.value">
            {{ entry.label }}
          </option>
        </select>
        <p v-if="changingType" class="text-muted-foreground mt-1 text-xs">Saving…</p>
        <p v-else-if="typeError" class="text-destructive mt-1 text-xs" role="alert">
          {{ typeError }}
        </p>
      </div>
      <div v-if="currentItem.type !== 'epic' || currentItem.parentId" class="rounded-md border p-3">
        <div class="flex items-center justify-between gap-2">
          <p id="item-parent-label" class="font-label">Parent</p>
          <button
            v-if="mayChangeType"
            type="button"
            class="text-muted-foreground hover:text-foreground text-xs underline-offset-2 hover:underline disabled:opacity-50"
            :disabled="changingParent"
            data-testid="item-parent-change"
            aria-describedby="item-parent-label"
            @click="((parentError = null), (parentPickerOpen = true))"
          >
            {{ currentItem.parentId ? 'Change' : 'Set parent' }}
          </button>
        </div>
        <button
          v-if="currentItem.parentId && parent.data.value"
          type="button"
          class="hover:bg-muted -mx-1 mt-2 flex w-[calc(100%+0.5rem)] min-w-0 items-center gap-2 rounded px-1 py-0.5 text-left text-sm"
          data-testid="item-parent"
          @click="openChild(parent.data.value.key)"
        >
          <ItemTypeIcon :type="parent.data.value.type" />
          <span class="text-muted-foreground flex-none font-mono text-xs">
            {{ parent.data.value.key }}
          </span>
          <span class="min-w-0 truncate">{{ parent.data.value.title }}</span>
        </button>
        <p v-else-if="currentItem.parentId" class="text-muted-foreground mt-2 text-sm">Loading…</p>
        <p v-else class="text-muted-foreground mt-2 text-sm" data-testid="item-parent">No parent</p>
        <p v-if="parentError && !parentPickerOpen" class="text-destructive mt-1 text-xs" role="alert">
          {{ parentError }}
        </p>
        <ParentPickerDialog
          v-model:open="parentPickerOpen"
          :slug="slug"
          :project-key="projectKey"
          :items="[currentItem]"
          :busy="changingParent"
          :error="parentError"
          @pick="changeParent"
        />
      </div>
      <div class="rounded-md border p-3">
        <label for="item-status" class="font-label">
          {{ board.data.value ? 'Board column / status' : 'Status' }}
        </label>
        <select
          id="item-status"
          v-model="selectedStateId"
          class="border-input bg-background mt-2 w-full rounded border px-2 py-1.5 text-sm disabled:opacity-50"
          :disabled="changingStatus || boardIsLoading || !statusOptions.length"
          @change="changeStatus"
        >
          <option v-for="state in statusOptions" :key="state.id" :value="state.id">
            {{ state.column ? `${state.column} - ${state.name}` : state.name }}
          </option>
        </select>
        <p v-if="changingStatus" class="text-muted-foreground mt-1 text-xs">Moving…</p>
        <p v-else-if="statusError" class="text-destructive mt-1 text-xs">{{ statusError }}</p>
      </div>
      <div class="rounded-md border p-3">
        <label for="item-team" class="font-label">Team</label>
        <select
          id="item-team"
          :value="currentItem.teamId ?? ''"
          class="border-input bg-background mt-2 w-full rounded border px-2 py-1.5 text-sm disabled:opacity-50"
          :disabled="!mayLabel || changingTeam || teamsLoading || teamsFailed"
          :aria-describedby="currentItem.sprintId ? 'item-team-sprint-note' : undefined"
          @change="changeTeam"
        >
          <option value="">No team</option>
          <option v-if="currentTeamMissing" :value="currentItem.teamId">Current team</option>
          <option v-for="team in teamOptions" :key="team.id" :value="team.id">
            {{ team.name }}
          </option>
        </select>
        <p
          v-if="currentItem.sprintId"
          id="item-team-sprint-note"
          class="text-muted-foreground mt-1 text-xs"
        >
          Changing the team removes this item from its sprint.
        </p>
        <p v-if="changingTeam" class="text-muted-foreground mt-1 text-xs">Updating team…</p>
        <p v-else-if="teamError || teamsFailed" role="alert" class="text-destructive mt-1 text-xs">
          {{ teamError ?? 'Teams could not be loaded.' }}
        </p>
      </div>
      <div v-if="currentItem.teamId" class="rounded-md border p-3">
        <label for="item-sprint" class="font-label">Sprint</label>
        <select
          id="item-sprint"
          :value="currentItem.sprintId ?? ''"
          class="border-input bg-background mt-2 w-full rounded border px-2 py-1.5 text-sm disabled:opacity-50"
          :disabled="!mayLabel || changingSprint || teamSprints.isPending.value || sprintLocked"
          @change="changeSprint"
        >
          <option value="">Backlog (no sprint)</option>
          <option v-if="currentSprint?.state === 'completed'" :value="currentSprint.id">
            {{ currentSprint.name }} (completed)
          </option>
          <option v-for="sprint in sprintOptions" :key="sprint.id" :value="sprint.id">
            {{ sprint.name }}{{ sprint.state === 'active' ? ' (active)' : '' }}
          </option>
        </select>
        <p v-if="sprintLocked" class="text-muted-foreground mt-1 text-xs">
          Finished in a completed sprint; it stays in that sprint's history.
        </p>
        <p v-if="changingSprint" class="text-muted-foreground mt-1 text-xs">Moving…</p>
        <p v-else-if="sprintError" role="alert" class="text-destructive mt-1 text-xs">
          {{ sprintError }}
        </p>
      </div>
      <div class="rounded-md border p-3">
        <p class="font-label">Assigned to</p>
        <div class="mt-2 flex min-w-0 items-center gap-2">
          <UserAvatar
            v-if="currentItem.assigneeId"
            :name="membersById.get(currentItem.assigneeId)?.displayName ?? currentItem.assigneeId"
            :is-agent="membersById.get(currentItem.assigneeId)?.isAgent"
            :src="
              avatarUrl(currentItem.assigneeId, membersById.get(currentItem.assigneeId)?.avatarKey)
            "
            size="sm"
          />
          <label class="sr-only" for="item-assignee">Assignee</label>
          <select
            id="item-assignee"
            :value="currentItem.assigneeId ?? ''"
            class="border-input bg-background min-w-0 flex-1 rounded border px-2 py-1.5 text-sm disabled:opacity-50"
            :disabled="changingAssignee || projectMembers.isPending.value"
            @change="changeAssignee"
          >
            <option value="">Unassigned</option>
            <option
              v-for="member in projectMembers.data.value ?? []"
              :key="member.userId"
              :value="member.userId"
            >
              {{ member.displayName }}
            </option>
          </select>
        </div>
        <p v-if="changingAssignee" class="text-muted-foreground mt-1 text-xs">
          Updating assignment…
        </p>
        <p v-else-if="assigneeError" class="text-destructive mt-1 text-xs">{{ assigneeError }}</p>
      </div>
      <div class="rounded-md border p-3">
        <p class="font-label">Labels</p>
        <LabelPicker
          v-if="mayLabel"
          class="mt-2"
          :model-value="itemLabelIds"
          :labels="projectLabels.data.value ?? []"
          :slug="slug"
          :project-key="projectKey"
          can-create
          :disabled="projectLabels.isPending.value"
          @update:model-value="changeLabels"
          @created="onLabelCreated"
        />
        <div v-else-if="currentItem.labels.length" class="mt-2 flex flex-wrap gap-1.5">
          <LabelChip
            v-for="label in currentItem.labels"
            :key="label.id"
            :name="label.name"
            :color="label.color"
            :group="label.group"
          />
        </div>
        <p v-else class="text-muted-foreground mt-2 text-sm">None</p>
        <p v-if="savingLabels" class="text-muted-foreground mt-1 text-xs">Saving labels…</p>
        <p v-else-if="labelsError" class="text-destructive mt-1 text-xs">{{ labelsError }}</p>
      </div>
      <div
        v-if="
          commitItems.length ||
          pullRequestItems.length ||
          branchItems.length ||
          githubBindings.data.value?.length
        "
        class="rounded-md border p-3"
      >
        <p class="font-label">Development</p>
        <div v-if="githubBindings.data.value?.length" class="mt-2 flex gap-1">
          <select
            v-model="branchRepoId"
            class="border-input bg-background min-w-0 flex-1 rounded border px-1 text-xs"
            aria-label="Repository for new branch"
          >
            <option
              v-for="binding in githubBindings.data.value"
              :key="binding.repoId"
              :value="binding.repoId"
            >
              {{ binding.fullName }}
            </option></select
          ><button
            class="border rounded px-2 text-xs"
            :disabled="creatingBranch || branchRepoId === null"
            @click="createBranch"
          >
            {{ creatingBranch ? 'Creating…' : 'Create branch' }}
          </button>
        </div>
        <a
          v-for="branch in branchItems"
          :key="branch.id"
          :href="branch.url"
          target="_blank"
          rel="noreferrer"
          class="mt-2 block text-sm"
          ><GitBranch class="mr-1 inline size-3" />{{ branch.title ?? branch.externalId }}</a
        ><a
          v-for="pullRequest in pullRequestItems"
          :key="pullRequest.id"
          :href="pullRequest.url"
          target="_blank"
          rel="noreferrer"
          class="mt-2 block text-sm"
          ><span
            class="rounded px-1 text-xs"
            :class="
              pullRequest.state === 'merged'
                ? 'bg-violet-100 text-violet-800'
                : pullRequest.state === 'closed'
                  ? 'bg-muted text-muted-foreground'
                  : pullRequest.state === 'draft'
                    ? 'bg-amber-100 text-amber-800'
                    : 'bg-emerald-100 text-emerald-800'
            "
            >{{ pullRequest.state ?? 'open' }}</span
          >
          {{ pullRequest.title ?? pullRequest.url }}</a
        ><a
          v-for="commit in commitItems"
          :key="commit.id"
          :href="commit.url"
          target="_blank"
          rel="noreferrer"
          class="mt-2 block text-sm"
          ><code>{{ commit.externalId.slice(0, 7) }}</code> {{ commit.title
          }}<span class="block text-muted-foreground text-xs"
            >{{ commit.authorName ?? 'GitHub'
            }}<template v-if="commit.branch"> · {{ commit.branch }}</template> ·
            {{ new Date(commit.createdAt).toLocaleString() }}</span
          ></a
        >
      </div>
      <div class="rounded-md border p-3">
        <div class="flex items-center justify-between">
          <p class="font-label">Watchers ({{ currentItem.watcherCount }})</p>
          <button class="text-xs underline" @click="toggleWatch">
            {{ currentItem.isWatching ? 'Unwatch' : 'Watch' }}
          </button>
        </div>
        <p v-for="watcher in watcherItems" :key="watcher.user.id" class="mt-1 text-sm">
          {{ watcher.user.displayName }}
        </p>
      </div>
      <div class="rounded-md border p-3">
        <p class="font-label">Planning</p>
        <label for="item-priority" class="text-muted-foreground mt-2 block text-xs">Priority</label>
        <div class="mt-1 flex items-center gap-2">
          <PriorityIcon :priority="currentItem.priority" />
          <select
            id="item-priority"
            :value="currentItem.priority"
            class="border-input bg-background min-w-0 flex-1 rounded border px-2 py-1.5 text-sm disabled:opacity-50"
            :disabled="savingPlanning"
            @change="changePriority"
          >
            <option v-for="entry in priorities" :key="entry.value" :value="entry.value">
              {{ entry.label }}
            </option>
          </select>
        </div>
        <template v-if="usesPoints">
          <label for="item-points" class="text-muted-foreground mt-3 block text-xs">
            Story points
          </label>
          <input
            id="item-points"
            v-model="drafts.points"
            type="number"
            min="0"
            step="0.5"
            inputmode="decimal"
            placeholder="-"
            class="border-input bg-background mt-1 w-full rounded border px-2 py-1.5 text-sm disabled:opacity-50"
            :disabled="savingPlanning"
            @change="commitNumber('points')"
            @keydown.enter="($event.target as HTMLInputElement).blur()"
          />
        </template>
        <template v-if="usesHours">
          <div class="mt-3 grid grid-cols-3 gap-2">
            <div
              v-for="field in [
                { key: 'estimateHours', label: 'Estimate (h)' },
                { key: 'remainingHours', label: 'Remaining (h)' },
                { key: 'completedHours', label: 'Completed (h)' },
              ] as const"
              :key="field.key"
            >
              <label :for="`item-${field.key}`" class="text-muted-foreground block text-xs">
                {{ field.label }}
              </label>
              <input
                :id="`item-${field.key}`"
                v-model="drafts[field.key]"
                type="number"
                min="0"
                max="9999.99"
                step="0.25"
                inputmode="decimal"
                placeholder="-"
                class="border-input bg-background mt-1 w-full rounded border px-2 py-1.5 text-sm disabled:opacity-50"
                :disabled="savingPlanning"
                @change="commitNumber(field.key)"
                @keydown.enter="($event.target as HTMLInputElement).blur()"
              />
            </div>
          </div>
          <TimeTrackingPopover
            class="mt-3"
            :slug="slug"
            :item-key="currentItem.key"
            :version="currentItem.version"
            :remaining-hours="currentItem.remainingHours"
            :completed-hours="currentItem.completedHours"
            :disabled="savingPlanning"
            @logged="logged"
          />
        </template>
        <div v-if="currentItem.type === 'story'" class="text-muted-foreground mt-3 text-xs">
          <p>Hours from child tasks</p>
          <div class="mt-1 grid grid-cols-3 gap-2">
            <p>
              Estimate<strong class="text-foreground block text-sm"
                >{{ childHours.estimate }}h</strong
              >
            </p>
            <p>
              Remaining<strong class="text-foreground block text-sm"
                >{{ childHours.remaining }}h</strong
              >
            </p>
            <p>
              Completed<strong class="text-foreground block text-sm"
                >{{ childHours.completed }}h</strong
              >
            </p>
          </div>
        </div>
        <div
          v-if="currentItem.type === 'epic' || currentItem.type === 'feature'"
          class="text-muted-foreground mt-3 space-y-0.5 text-xs"
        >
          <p>Estimated from child work</p>
          <p>
            Points
            <strong class="text-foreground"
              >{{ currentItem.rollup.pointsCompleted }} /
              {{ currentItem.rollup.pointsTotal }}</strong
            >
          </p>
          <p>
            Remaining
            <strong class="text-foreground">{{ currentItem.rollup.remainingHours }}h</strong>
          </p>
        </div>
        <p v-if="savingPlanning" class="text-muted-foreground mt-2 text-xs">Saving…</p>
        <p v-else-if="planningError" class="text-destructive mt-2 text-xs">{{ planningError }}</p>
      </div>
      <div v-if="mayDelete" class="rounded-md border p-3">
        <button
          type="button"
          class="hover:bg-accent inline-flex w-full items-center gap-2 rounded px-1.5 py-1 text-sm disabled:opacity-50"
          title="Create a copy of this item and its subtasks in the first workflow state"
          :disabled="duplicating"
          @click="duplicate"
        >
          <CopyPlus class="size-4" aria-hidden="true" />
          {{ duplicating ? 'Duplicating…' : 'Duplicate item' }}
        </button>
      </div>
      <div v-if="mayDelete" class="border-destructive/30 rounded-md border p-3">
        <button
          type="button"
          class="text-destructive hover:bg-destructive/10 inline-flex w-full items-center gap-2 rounded px-1.5 py-1 text-sm"
          @click="openDelete"
        >
          <Trash2 class="size-4" aria-hidden="true" /> Delete item
        </button>
      </div>
    </aside>
    <StartRunDialog
      v-if="canOperateFactory"
      v-model:open="startRunOpen"
      :slug="slug"
      :project-key="projectKey"
      :item-key="itemKey"
      @dispatched="onDispatched"
    />
    <DeleteConfirmDialog
      v-model:open="deleteOpen"
      :name="currentItem.key"
      :summary="
        doomedChildren.length === 0
          ? `Deleting removes ${currentItem.key}, along with:`
          : `Deleting removes ${currentItem.key} and the ${plural(doomedChildren.length, 'item', 'items')} below it, along with their:`
      "
      :consequences="deleteConsequences"
      :confirm-label="
        doomedChildren.length === 0 ? 'Delete item' : `Delete ${doomedChildren.length + 1} items`
      "
      :pending="deleting || deletePreview.isPending.value"
      :error="deleteError"
      @confirm="destroy"
    >
      <template v-if="doomedChildren.length > 0" #details>
        <div>
          <p class="mb-1.5 text-sm font-medium">Items below it that will be deleted</p>
          <ul class="max-h-48 overflow-auto rounded-md border py-1 text-sm">
            <li class="text-muted-foreground truncate px-3 py-0.5">
              {{ currentItem.key }} · {{ currentItem.title }}
            </li>
            <li
              v-for="child in doomedChildren"
              :key="child.key"
              class="truncate py-0.5 pr-3"
              :style="{ paddingLeft: `${0.75 + child.depth * 1}rem` }"
            >
              <span class="text-muted-foreground font-mono text-xs">{{ child.key }}</span>
              {{ child.title }}
            </li>
          </ul>
        </div>
      </template>
    </DeleteConfirmDialog>
    <Dialog
      :open="deletingComment !== null"
      @update:open="(open) => !open && !removingComment && (deletingComment = null)"
    >
      <DialogContent
        class="sm:max-w-md"
        @interact-outside="(event) => removingComment && event.preventDefault()"
        @escape-key-down="(event) => removingComment && event.preventDefault()"
      >
        <DialogHeader>
          <DialogTitle>Delete your comment?</DialogTitle>
          <DialogDescription>
            Your comment will be replaced with “This comment was deleted.” Replies in the thread
            will stay. This cannot be undone.
          </DialogDescription>
        </DialogHeader>
        <p v-if="deleteCommentError" class="text-destructive text-sm" role="alert">
          {{ deleteCommentError }}
        </p>
        <DialogFooter>
          <Button variant="ghost" :disabled="removingComment" @click="deletingComment = null"
            >Cancel</Button
          >
          <Button variant="destructive" :disabled="removingComment" @click="confirmDeleteComment">
            {{ removingComment ? 'Deleting…' : 'Delete comment' }}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
    <Dialog
      :open="leavePrompt !== null"
      @update:open="(open) => !open && !saving && !savingComment && answerLeave(false)"
    >
      <DialogContent
        class="sm:max-w-md"
        @interact-outside="(event) => (saving || savingComment) && event.preventDefault()"
        @escape-key-down="(event) => (saving || savingComment) && event.preventDefault()"
      >
        <DialogHeader>
          <DialogTitle>Save changes to {{ currentItem.key }}?</DialogTitle>
          <DialogDescription>
            {{
              (comment.trim() || reply.trim() || commentEditDirty) &&
              title.trim() === currentItem.title
                ? 'Your comment has unsaved changes. Discarding throws them away.'
                : 'The title or description has changes that are not saved yet.'
            }}
          </DialogDescription>
        </DialogHeader>
        <p v-if="leaveError" class="text-destructive text-sm">{{ leaveError }}</p>
        <DialogFooter>
          <Button
            type="button"
            variant="ghost"
            :disabled="saving || savingComment"
            @click="answerLeave(false)"
          >
            Keep editing
          </Button>
          <Button
            type="button"
            variant="outline"
            :disabled="saving || savingComment"
            @click="discardAndLeave"
          >
            Discard
          </Button>
          <Button
            type="button"
            :disabled="saving || savingComment || editCommentEditor?.uploading"
            @click="saveAndLeave"
          >
            {{ saving || savingComment ? 'Saving…' : 'Save' }}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
  <!-- A shared link can reach someone the item is hidden from: the API answers 404 either
       way, so the page says so instead of loading forever. -->
  <div v-else-if="item.isError.value" class="p-8" role="alert">
    <p class="font-medium">{{ itemKey }} could not be opened.</p>
    <p class="text-muted-foreground mt-1 text-sm">
      {{
        toApiError(item.error.value).status === 404
          ? 'It does not exist, or you do not have access to it.'
          : toApiError(item.error.value).title
      }}
    </p>
  </div>
  <p v-else class="p-8">Loading item…</p>
</template>
