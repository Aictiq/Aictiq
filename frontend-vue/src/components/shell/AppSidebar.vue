<script setup lang="ts">
import {
  Bot,
  CalendarRange,
  ChevronsLeft,
  CircleArrowUp,
  CirclePlay,
  Factory,
  FolderOpen,
  Info,
  Inbox,
  Layers,
  LayoutDashboard,
  ListChecks,
  LogOut,
  MessagesSquare,
  NotebookText,
  Play,
  Settings,
  SquareKanban,
  TableProperties,
  UserRound,
  UserRoundCheck,
  Users,
} from '@lucide/vue'
import { computed, nextTick, onMounted } from 'vue'
import { RouterLink, useRouter } from 'vue-router'

import ProjectBadge from '@/components/common/ProjectBadge.vue'
import UserAvatar from '@/components/common/UserAvatar.vue'
import OrgSwitcher from '@/components/shell/OrgSwitcher.vue'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { avatarUrl } from '@/api/profile'
import { useLogout } from '@/composables/useLogout'
import { useRelease } from '@/composables/useRelease'
import {
  factoryPath,
  orgSettingsPath,
  projectDashboardPath,
  projectItemsPath,
  projectSettingsPath,
  teamPath,
  wikiPath,
} from '@/router/paths'
import { projectSwitchLocation, projectSwitchNeedsTeam } from '@/router/projectSwitch'
import { useOnboardingStore } from '@/stores/onboarding'
import { useOrganizationsStore } from '@/stores/organizations'
import { useProjectsStore } from '@/stores/projects'
import { useSessionStore } from '@/stores/session'
import { useTeamsStore } from '@/stores/teams'
import { useUiStore } from '@/stores/ui'

/**
 * The left rail. Three sections, matching the design: what is mine, what is in this
 * project, what is in the organization.
 *
 * The project list chooses the scope of the project and team links below it. A project
 * with one team shows that team's backlog, board and sprints among its own links: a second
 * heading naming the same thing twice reads as a rendering bug, and the split between
 * project and team gives nothing back until there is a second team to tell apart.
 */
const ui = useUiStore()
const session = useSessionStore()
const organizations = useOrganizationsStore()
const onboarding = useOnboardingStore()
const router = useRouter()
const logout = useLogout()

const avatar = computed(() =>
  session.user ? avatarUrl(session.user.id, session.user.avatarKey) : null,
)
const projects = useProjectsStore()
const teams = useTeamsStore()

const props = withDefaults(defineProps<{ mobile?: boolean }>(), { mobile: false })
const collapsed = computed(() => !props.mobile && ui.sidebarCollapsed)

onMounted(async () => {
  await projects.load()
  // The team list depends on which project is selected, so it follows rather than races.
  await teams.load()
})

/** Archived projects stay out of the rail; the projects page is where they are found. */
const visibleProjects = computed(() => projects.projects.filter((p) => !p.isArchived))

/** One rail link. `tour` names the product-tour anchor the link carries. */
interface NavItem {
  label: string
  icon: typeof Layers
  to: string
  shortcut?: string
  count?: number | string
  tour?: string
}

// The inbox counts what the notification bell counts, and like the bell says nothing at zero.
const workspace = computed<NavItem[]>(() => {
  const unread = session.user?.unreadCount ?? 0
  return [
    { label: 'My work', icon: UserRoundCheck, to: '/', shortcut: 'g then m' },
    {
      label: 'Inbox',
      icon: Inbox,
      to: '/inbox',
      count: unread > 0 ? (unread > 99 ? '99+' : unread) : undefined,
    },
  ]
})

/** Until a project has a second team, its team links sit in the project's own block. */
const singleTeam = computed(() => teams.teams.length <= 1)

// Project screens name their scope in the URL. That makes a browser reload and a pasted
// link show the same project as the rail, rather than relying on a remembered selection.
const project = computed<NavItem[]>(() => {
  const slug = organizations.currentSlug
  const projectKey = projects.currentKey
  const hasProject = Boolean(slug && projectKey)

  return [
    {
      label: 'Overview',
      icon: LayoutDashboard,
      to: hasProject ? projectDashboardPath(slug!, projectKey!) : '/',
    },
    ...(singleTeam.value && teams.current ? teamNav.value : []),
    {
      label: 'Items',
      icon: TableProperties,
      to: hasProject ? projectItemsPath(slug!, projectKey!) : '/items',
      shortcut: 'g then i',
      tour: 'items-link',
    },
    {
      label: 'Wiki',
      icon: NotebookText,
      to: hasProject ? wikiPath(slug!, projectKey!) : '/',
      tour: 'wiki-link',
    },
    // Admins open the whole settings hub; a member's only tab there is the Jira import, so
    // their link goes straight to it. Guests get neither.
    ...(hasProject && (projects.current?.role === 'admin' || projects.current?.role === 'member')
      ? [
          {
            label: 'Project settings',
            icon: Settings,
            to:
              projects.current.role === 'admin'
                ? projectSettingsPath(slug!, projectKey!)
                : projectSettingsPath(slug!, projectKey!, 'import'),
          },
        ]
      : []),
  ]
})

/** Selecting a project must also move the content pane into that project's work. */
async function selectProject(projectKey: string) {
  const route = router.currentRoute.value
  const slug = organizations.currentSlug
  if (projectKey === projects.currentKey) {
    closeMobileNavigation()
    return
  }
  projects.select(projectKey)
  // Let the team store reset its scope before awaiting the destination project's teams.
  if (projectSwitchNeedsTeam(route)) {
    await nextTick()
    await teams.load()
  }
  // A later click or an organization switch owns the navigation if it happened meanwhile.
  if (
    slug &&
    organizations.currentSlug === slug &&
    projects.currentKey === projectKey &&
    router.currentRoute.value === route
  ) {
    await router.push(
      projectSwitchLocation(
        route,
        slug,
        projectKey,
        projects.current?.role,
        teams.current?.id ?? null,
      ),
    )
  }
  closeMobileNavigation()
}

function closeMobileNavigation() {
  if (props.mobile) ui.setMobileSidebarOpen(false)
}

function openAccountSettings() {
  closeMobileNavigation()
  void router.push('/settings/profile')
}

function openAbout() {
  closeMobileNavigation()
  void router.push('/about')
}

// The About page carries the version and any pending update now that the frame has no
// footer, so the menu entry is where an update gets noticed.
const release = useRelease()

// A backlog, a board, sprints and retros belong to a *team*, not to a project - which is what
// teams are for. These act on the selected team the same way the project links act on the
// selected project, and all of them name it in their URL.
const teamNav = computed<NavItem[]>(() => {
  const slug = organizations.currentSlug
  const projectKey = projects.currentKey
  const teamId = teams.currentId
  const scoped = (view: 'backlog' | 'board' | 'sprints' | 'retros') =>
    slug && projectKey && teamId ? teamPath(slug, projectKey, teamId, view) : `/${view}`
  return [
    { label: 'Backlog', icon: Layers, to: scoped('backlog') },
    { label: 'Board', icon: SquareKanban, to: scoped('board'), shortcut: 'g then b' },
    { label: 'Sprints', icon: CalendarRange, to: scoped('sprints') },
    { label: 'Retros', icon: MessagesSquare, to: scoped('retros') },
  ]
})

/**
 * These name the organization in their URLs rather than acting on the selected one, unlike
 * the project and team links above. Settings are what people paste to each other - "look at
 * the role you gave me" has to open in the organization it was written about, not in
 * whichever one the reader happens to have selected.
 */
const organization = computed<NavItem[]>(() => {
  const slug = organizations.currentSlug
  // Hidden from stakeholders and guests, the whole group: a link to a place they cannot
  // work is noise, and OrgSettingsLayout refuses them as FactoryLayout does.
  if (!organizations.current?.canOperateFactory) return []
  return [
    {
      label: 'Factory',
      icon: Factory,
      to: slug ? factoryPath(slug) : '/factory',
      shortcut: 'g then f',
      tour: 'factory-link',
    },
    { label: 'Agents', icon: Bot, to: slug ? orgSettingsPath(slug, 'agents') : '/agents' },
    { label: 'Members', icon: UserRound, to: slug ? orgSettingsPath(slug, 'members') : '/members' },
    {
      label: 'Org settings',
      icon: Settings,
      to: slug ? orgSettingsPath(slug) : '/settings/organization',
    },
  ]
})

/** One block of the rail. `icon` marks a heading that has to say what kind of thing it names. */
interface NavSection {
  key: 'workspace' | 'project' | 'team' | 'organization'
  label: string
  icon?: typeof Layers
  items: NavItem[]
}

/**
 * A section whose links act on a selection is hidden until there is one - links that
 * silently do nothing are worse than links that are not there.
 */
const sections = computed<NavSection[]>(() => [
  { key: 'workspace', label: 'Workspace', items: workspace.value },
  {
    key: 'project',
    label: projects.current?.name ?? 'Project',
    items: projects.current ? project.value : [],
  },
  {
    key: 'team',
    label: `Team · ${teams.current?.name ?? ''}`,
    icon: Users,
    items: teams.current && !singleTeam.value ? teamNav.value : [],
  },
  { key: 'organization', label: 'Organization', items: organization.value },
])
</script>

<template>
  <aside
    :id="mobile ? 'mobile-navigation' : undefined"
    class="bg-sidebar border-sidebar-border flex h-full flex-none flex-col border-r transition-[width] duration-150"
    :style="{
      width: mobile
        ? '100%'
        : collapsed
          ? 'var(--spacing-sidebar-collapsed)'
          : 'var(--spacing-sidebar)',
    }"
    :class="mobile && 'mobile-navigation'"
    aria-label="Primary"
  >
    <OrgSwitcher :collapsed="collapsed" :mobile="mobile" />

    <nav data-tour="sidebar-nav" class="flex-1 overflow-y-auto p-2">
      <template v-for="section in sections" :key="section.key">
        <template v-if="section.key === 'project'">
          <div data-tour="project-list">
            <div v-if="!collapsed" class="font-label px-2 pt-3 pb-1">Projects</div>
            <button
              v-for="entry in visibleProjects"
              :key="entry.id"
              type="button"
              class="text-sidebar-foreground/80 hover:bg-sidebar-accent hover:text-sidebar-foreground flex min-h-11 w-full items-center gap-2 rounded px-2 py-2 text-sm md:min-h-0 md:px-1.5 md:py-1 md:text-[12.5px]"
              :class="
                entry.key === projects.currentKey &&
                'bg-sidebar-accent text-sidebar-foreground font-medium'
              "
              :title="collapsed ? entry.name : undefined"
              @click="selectProject(entry.key)"
            >
              <ProjectBadge :project="entry" />
              <span v-if="!collapsed" class="flex-1 truncate text-left">
                {{ entry.name }}
              </span>
            </button>
            <RouterLink
              to="/projects"
              class="text-sidebar-foreground/80 hover:bg-sidebar-accent hover:text-sidebar-foreground flex min-h-11 items-center gap-2 rounded px-2 py-2 text-sm md:min-h-0 md:px-1.5 md:py-1 md:text-[12.5px]"
              active-class="bg-sidebar-accent text-sidebar-foreground font-medium"
              :title="collapsed ? 'All projects' : undefined"
              @click="closeMobileNavigation"
            >
              <FolderOpen class="size-3.5 flex-none opacity-85" aria-hidden="true" />
              <span v-if="!collapsed" class="flex-1 truncate text-left">
                {{ visibleProjects.length === 0 ? 'New project' : 'All projects' }}
              </span>
            </RouterLink>
          </div>
        </template>

        <template v-if="section.key === 'team' && projects.current && !singleTeam">
          <div v-if="!collapsed" class="font-label px-2 pt-3 pb-1">Teams</div>
          <button
            v-for="entry in teams.teams"
            :key="entry.id"
            type="button"
            class="text-sidebar-foreground/80 hover:bg-sidebar-accent hover:text-sidebar-foreground flex min-h-11 w-full items-center gap-2 rounded px-2 py-2 text-sm md:min-h-0 md:px-1.5 md:py-1 md:text-[12.5px]"
            :class="
              entry.id === teams.currentId &&
              'bg-sidebar-accent text-sidebar-foreground font-medium'
            "
            :title="collapsed ? entry.name : undefined"
            @click="teams.select(entry.id)"
          >
            <Users class="size-3.5 flex-none opacity-85" aria-hidden="true" />
            <span v-if="!collapsed" class="flex-1 truncate text-left">
              {{ entry.name }}
            </span>
          </button>
        </template>

        <div
          v-if="!collapsed && section.items.length > 0"
          class="font-label flex items-center gap-1.5 px-2 pt-3 pb-1 first:pt-1.5"
          :data-section="section.key"
        >
          <component
            :is="section.icon"
            v-if="section.icon"
            class="size-3 flex-none"
            aria-hidden="true"
          />
          <span class="truncate">{{ section.label }}</span>
        </div>
        <RouterLink
          v-for="item in section.items"
          :key="item.label"
          :to="item.to"
          :data-tour="item.tour"
          class="text-sidebar-foreground/80 hover:bg-sidebar-accent hover:text-sidebar-foreground flex min-h-11 items-center gap-2 rounded px-2 py-2 text-sm md:min-h-0 md:px-1.5 md:py-1 md:text-[12.5px]"
          active-class="bg-sidebar-accent text-sidebar-foreground font-medium"
          :title="collapsed ? item.label : undefined"
          @click="closeMobileNavigation"
        >
          <component :is="item.icon" class="size-3.5 flex-none opacity-85" aria-hidden="true" />
          <span v-if="!collapsed" class="flex-1 truncate text-left">{{ item.label }}</span>
          <span
            v-if="!collapsed && 'count' in item && item.count !== undefined"
            class="text-muted-foreground font-mono text-[10px]"
            >{{ item.count }}</span
          >
        </RouterLink>
      </template>
    </nav>

    <div class="border-sidebar-border flex items-center gap-2 border-t p-2">
      <!-- The whole block is the way to one's own account: a person looking for their
           profile - or for the way out - looks at their own name, not at a gear icon
           shared with the org. Signing out lives here rather than only in the palette,
           because someone who wants to leave should not have to know a shortcut. -->
      <DropdownMenu>
        <DropdownMenuTrigger
          data-tour="account-menu"
          class="hover:bg-sidebar-accent focus-visible:ring-ring -m-1 flex min-w-0 flex-1 items-center gap-2 rounded p-1 text-left focus-visible:ring-2 focus-visible:outline-none"
          :aria-label="`Account: ${session.user?.fullName ?? 'signed out'}`"
        >
          <UserAvatar
            :name="session.user?.fullName ?? 'Signed out'"
            :is-agent="session.user?.isAgent ?? false"
            :src="avatar"
          />
          <div v-if="!collapsed" class="min-w-0 flex-1">
            <div class="truncate text-xs font-medium">{{ session.user?.fullName }}</div>
            <div class="text-muted-foreground truncate text-[10.5px]">
              {{ session.user?.email }}
            </div>
          </div>
        </DropdownMenuTrigger>

        <DropdownMenuContent
          align="start"
          side="top"
          class="w-56"
          :class="mobile && 'mobile-navigation-menu'"
        >
          <DropdownMenuLabel class="min-w-0">
            <div class="truncate text-xs font-medium">{{ session.user?.fullName }}</div>
            <div class="text-muted-foreground truncate text-[10.5px] font-normal">
              {{ session.user?.email }}
            </div>
          </DropdownMenuLabel>
          <DropdownMenuSeparator />
          <DropdownMenuItem @select="openAccountSettings">
            <Settings class="size-3.5" aria-hidden="true" />
            Account settings
          </DropdownMenuItem>
          <DropdownMenuItem @select="onboarding.openChecklist()">
            <ListChecks class="size-3.5" aria-hidden="true" />
            Get started
          </DropdownMenuItem>
          <DropdownMenuItem
            v-if="onboarding.resumeEligible"
            @select="onboarding.startTour(onboarding.lastStepId)"
          >
            <Play class="size-3.5" aria-hidden="true" />
            Resume tour
          </DropdownMenuItem>
          <DropdownMenuItem @select="onboarding.startTour()">
            <CirclePlay class="size-3.5" aria-hidden="true" />
            Replay product tour
          </DropdownMenuItem>
          <DropdownMenuItem @select="openAbout">
            <Info class="size-3.5" aria-hidden="true" />
            About
            <span
              v-if="release.update.value"
              class="text-primary ml-auto inline-flex items-center gap-1 text-[10.5px]"
            >
              <CircleArrowUp class="size-3" aria-hidden="true" />
              Update
            </span>
          </DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem @select="logout()">
            <LogOut class="size-3.5" aria-hidden="true" />
            Log out
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
      <button
        v-if="!mobile"
        type="button"
        class="text-muted-foreground hover:text-foreground rounded p-1"
        :aria-label="collapsed ? 'Expand sidebar' : 'Collapse sidebar'"
        :aria-expanded="!collapsed"
        @click="ui.toggleSidebar()"
      >
        <ChevronsLeft class="size-3.5 transition-transform" :class="collapsed && 'rotate-180'" />
      </button>
    </div>
  </aside>
</template>

<style scoped>
/* Phone navigation stays readable in either content density. */
.mobile-navigation {
  min-height: 0;
}

.mobile-navigation nav {
  min-height: 0;
  overflow-x: hidden;
  padding: 4px 6px;
}

.mobile-navigation nav :is(a, button) {
  min-height: 44px;
  gap: 8px;
  padding: 4px 6px;
  font-size: 16px;
  line-height: 22px;
}

.mobile-navigation nav .font-label {
  overflow: hidden;
  padding: 6px 6px 2px;
  font-size: 12px;
  line-height: 18px;
  letter-spacing: 0.08em;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.mobile-navigation nav .font-mono {
  font-size: 12px;
}

.mobile-navigation > .border-t {
  flex-shrink: 0;
  padding: 6px;
}

.mobile-navigation [data-tour='account-menu'] {
  min-height: 44px;
  margin: 0;
  padding: 4px 6px;
}

.mobile-navigation [data-tour='account-menu'] .truncate.font-medium {
  font-size: 16px;
  line-height: 22px;
}

.mobile-navigation [data-tour='account-menu'] .text-muted-foreground {
  font-size: 13px;
  line-height: 18px;
}
</style>
