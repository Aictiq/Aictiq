import { Command } from 'commander'
import type { SprintReportView, SprintView, TeamView } from '../api/views.js'
import { createContext } from '../context.js'
import type { Context, GlobalOptions } from '../context.js'
import { CliError, ExitCode } from '../errors.js'
import { formatNumber, print, printJson, renderFields, renderTable } from '../output.js'
import { getTeams } from '../resolve.js'

interface TaskboardCell {
  key: string
  name: string
  remainingHours: number
  tasks: { key: string; title: string; assigneeId: string | null }[]
}

interface TaskboardView {
  sprintId: string
  rows: { parentKey: string | null; name: string; remainingHours: number; cells: TaskboardCell[] }[]
  unparentedTasks: TaskboardCell[]
}

export function sprintCommand(globals: () => GlobalOptions): Command {
  const sprint = new Command('sprint').description('Sprints')

  sprint
    .command('list')
    .description("List a team's sprints, newest first")
    .requiredOption('-t, --team <key>', 'Team key, name or id')
    .option('-p, --project <key>', 'Project key; required when the team is named, not an id')
    .action(async (options: { team: string; project?: string }) => {
      const ctx = createContext(globals())
      const teamId = await resolveTeamId(ctx, options.team, options.project)
      const sprints = await ctx.client.request<
        SprintView[],
        '/api/v1/orgs/{orgSlug}/teams/{teamId}/sprints',
        'get'
      >('get', '/api/v1/orgs/{orgSlug}/teams/{teamId}/sprints', {
        path: { orgSlug: await ctx.org(), teamId },
      })

      if (ctx.json) return printJson(sprints)
      if (sprints.length === 0) return print('No sprints.')
      print(
        renderTable(sprints, [
          { header: 'ID', value: (s) => s.id },
          { header: 'NAME', value: (s) => s.name },
          { header: 'STATE', value: (s) => s.state },
          { header: 'STARTS', value: (s) => s.startsOn },
          { header: 'ENDS', value: (s) => s.endsOn },
          {
            header: 'DONE',
            value: (s) => `${s.progress.completedItems}/${s.progress.totalItems}`,
            align: 'right',
          },
        ]),
      )
    })

  sprint
    .command('view')
    .description('Show a sprint and its taskboard')
    .argument('<sprintId>', 'Sprint id')
    .option('--taskboard', 'Include the taskboard rows')
    .action(async (sprintId: string, options: { taskboard?: boolean }) => {
      const ctx = createContext(globals())
      const orgSlug = await ctx.org()
      const found = await ctx.client.request<
        SprintView,
        '/api/v1/orgs/{orgSlug}/sprints/{sprintId}',
        'get'
      >('get', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}', { path: { orgSlug, sprintId } })
      const taskboard = options.taskboard
        ? await ctx.client.request<
            TaskboardView,
            '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/taskboard',
            'get'
          >('get', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/taskboard', {
            path: { orgSlug, sprintId },
          })
        : undefined

      if (ctx.json) return printJson({ ...found, ...(taskboard ? { taskboard } : {}) })

      print(
        renderFields([
          ['Sprint', found.name],
          ['Goal', found.goal],
          ['State', found.state],
          ['Dates', `${found.startsOn} → ${found.endsOn}`],
          ['Days left', String(found.daysLeft)],
          ['Items', `${found.progress.completedItems}/${found.progress.totalItems}`],
          [
            'Points',
            `${formatNumber(found.progress.pointsDone)}/${formatNumber(found.progress.pointsTotal)}`,
          ],
          ['Remaining hours', formatNumber(found.progress.remainingHours)],
        ]),
      )
      if (taskboard) {
        for (const row of taskboard.rows) {
          print('')
          print(`${row.parentKey ?? '(no parent)'}  ${row.name}`)
          for (const cell of row.cells) {
            for (const task of cell.tasks) {
              print(`  [${cell.name}] ${task.key}  ${task.title}`)
            }
          }
        }
      }
    })

  sprint
    .command('create')
    .description('Plan a new sprint for a team')
    .requiredOption('-t, --team <key>', 'Team key, name or id')
    .option('-p, --project <key>', 'Project key; required when the team is named, not an id')
    .requiredOption('-n, --name <name>', 'Sprint name, e.g. "Sprint 8"')
    .requiredOption('--starts <date>', 'First day, yyyy-mm-dd')
    .requiredOption(
      '--ends <date>',
      'End date, yyyy-mm-dd, exclusive: the day after the last day (as `sprint list` shows it)',
    )
    .option('--goal <text>', 'Sprint goal')
    .option('--auto-next', 'On completion, carry unfinished work into the next sprint')
    .action(
      async (options: {
        team: string
        project?: string
        name: string
        starts: string
        ends: string
        goal?: string
        autoNext?: boolean
      }) => {
        const ctx = createContext(globals())
        const teamId = await resolveTeamId(ctx, options.team, options.project)
        const created = await ctx.client.request<
          SprintView,
          '/api/v1/orgs/{orgSlug}/teams/{teamId}/sprints',
          'post'
        >('post', '/api/v1/orgs/{orgSlug}/teams/{teamId}/sprints', {
          path: { orgSlug: await ctx.org(), teamId },
          body: {
            name: options.name,
            goal: options.goal ?? null,
            startsOn: date(options.starts, '--starts'),
            endsOn: date(options.ends, '--ends'),
            autoCreateNext: options.autoNext ?? false,
          },
        })
        if (ctx.json) return printJson(created)
        print(`Sprint "${created.name}" planned: ${created.id}`)
      },
    )

  sprint
    .command('start')
    .description('Start a planned sprint; a team has one active sprint at a time')
    .argument('<sprintId>', 'Sprint id')
    .action(async (sprintId: string) => {
      const ctx = createContext(globals())
      const started = await ctx.client.request<
        SprintView,
        '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/start',
        'post'
      >('post', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/start', {
        path: { orgSlug: await ctx.org(), sprintId },
      })
      if (ctx.json) return printJson(started)
      print(`Sprint "${started.name}" started.`)
    })

  sprint
    .command('complete')
    .description('Complete the active sprint and decide where unfinished work goes')
    .argument('<sprintId>', 'Sprint id')
    .option(
      '--to <target>',
      'Unfinished work goes to "next" (the next planned sprint, created if needed), "backlog" or a sprint id. Default: next if the sprint auto-creates the next one, else the backlog',
    )
    .action(async (sprintId: string, options: { to?: string }) => {
      const ctx = createContext(globals())
      const to = options.to?.trim().toLowerCase()
      const body =
        to === undefined
          ? { moveUnfinishedTo: null }
          : to === 'next'
            ? { moveUnfinishedTo: null, moveUnfinishedToNextSprint: true }
            : to === 'backlog'
              ? { moveUnfinishedTo: null, moveUnfinishedToBacklog: true }
              : { moveUnfinishedTo: guid(options.to!, '--to', 'next, backlog') }
      const completed = await ctx.client.request<
        SprintView,
        '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/complete',
        'post'
      >('post', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/complete', {
        path: { orgSlug: await ctx.org(), sprintId },
        body,
      })
      if (ctx.json) return printJson(completed)
      const outcome = completed.outcome
      print(
        `Sprint "${completed.name}" completed: ${outcome?.completedItems ?? 0} done, ${outcome?.carriedOverItems ?? 0} carried over.`,
      )
    })

  sprint
    .command('reopen')
    .description(
      'Reopen a sprint completed by mistake; the team must have no active sprint. Carried-over work stays where it went unless --pull-back',
    )
    .argument('<sprintId>', 'Sprint id')
    .option(
      '--pull-back',
      'Bring back the work the completion carried over that is still open and still where it went',
    )
    .action(async (sprintId: string, options: { pullBack?: boolean }) => {
      const ctx = createContext(globals())
      const reopened = await ctx.client.request<
        SprintView,
        '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/reopen',
        'post'
      >('post', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/reopen', {
        path: { orgSlug: await ctx.org(), sprintId },
        body: { pullBackCarriedOver: options.pullBack ?? false },
      })
      if (ctx.json) return printJson(reopened)
      print(
        `Sprint "${reopened.name}" reopened: ${reopened.progress.completedItems}/${reopened.progress.totalItems} items done.`,
      )
    })

  sprint
    .command('report')
    .description('What a sprint committed, completed and carried over, item by item')
    .argument('<sprintId>', 'Sprint id')
    .action(async (sprintId: string) => {
      const ctx = createContext(globals())
      const orgSlug = await ctx.org()
      const report = await ctx.client.request<
        SprintReportView,
        '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/report',
        'get'
      >('get', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/report', { path: { orgSlug, sprintId } })
      if (ctx.json) return printJson(report)

      const amount = (items: number | null, points: number | null) =>
        items === null ? undefined : `${items} items, ${formatNumber(points ?? 0)} points`
      const o = report.outcome
      print(
        renderFields([
          ['State', report.state],
          ['Committed', amount(o.committedItems, o.committedPoints)],
          ['Completed', amount(o.completedItems, o.completedPoints)],
          ['Carried over', amount(o.carriedOverItems, o.carriedOverPoints)],
          ['Added after start', amount(report.addedAfterStartItems, report.addedAfterStartPoints)],
          [
            'Removed after start',
            amount(report.removedAfterStartItems, report.removedAfterStartPoints),
          ],
          ['Cancelled', String(report.cancelledItems)],
        ]),
      )
      if (report.items.length === 0) return
      print('')
      print(
        renderTable(report.items, [
          { header: 'OUTCOME', value: (i) => i.outcome + (i.addedAfterStart ? ' (added)' : '') },
          { header: 'KEY', value: (i) => i.key },
          { header: 'POINTS', value: (i) => formatNumber(i.points), align: 'right' },
          { header: 'TITLE', value: (i) => i.title },
        ]),
      )
    })

  return sprint
}

/**
 * The sprint an item move names: an id passes through, "backlog" (or "none") is no sprint
 * (null), and "current" and "next" are the team's active and earliest planned sprint, the
 * same choice the MCP tools and the backlog's sections make.
 */
export async function resolveSprintTarget(
  ctx: Context,
  teamId: string | null,
  value: string,
): Promise<string | null> {
  const needle = value.trim().toLowerCase()
  if (needle === 'backlog' || needle === 'none') return null
  if (needle !== 'current' && needle !== 'next')
    return guid(value, '--sprint', 'current, next, backlog')
  if (!teamId) {
    throw new CliError(
      `The item has no team, so it has no ${needle} sprint. Pass a sprint id.`,
      ExitCode.Validation,
    )
  }
  const sprints = await ctx.client.request<
    SprintView[],
    '/api/v1/orgs/{orgSlug}/teams/{teamId}/sprints',
    'get'
  >('get', '/api/v1/orgs/{orgSlug}/teams/{teamId}/sprints', {
    path: { orgSlug: await ctx.org(), teamId },
  })
  const found =
    needle === 'current'
      ? sprints.find((s) => s.state === 'active')
      : sprints
          .filter((s) => s.state === 'planned')
          .sort((a, b) => a.startsOn.localeCompare(b.startsOn))[0]
  if (!found) {
    throw new CliError(
      needle === 'current'
        ? "The item's team has no active sprint."
        : "The item's team has no planned sprint. Create one with `aictiq sprint create`.",
      ExitCode.Validation,
    )
  }
  return found.id
}

const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function guid(value: string, option: string, choices: string): string {
  const trimmed = value.trim()
  if (guidPattern.test(trimmed)) return trimmed
  throw new CliError(
    `${option} takes ${choices} or a sprint id, not "${value}".`,
    ExitCode.Validation,
  )
}

function date(value: string, option: string): string {
  const trimmed = value.trim()
  if (!/^\d{4}-\d{2}-\d{2}$/.test(trimmed) || Number.isNaN(Date.parse(trimmed))) {
    throw new CliError(`${option} takes a date as yyyy-mm-dd, not "${value}".`, ExitCode.Validation)
  }
  return trimmed
}

/** A team id passes through; a key or name needs the project whose teams to search. */
export async function resolveTeamId(
  ctx: Context,
  team: string,
  projectKey?: string,
): Promise<string> {
  if (guidPattern.test(team)) return team
  if (!projectKey) {
    throw new CliError(
      'Pass -p <projectKey> alongside a team key or name, or give the team id.',
      ExitCode.Validation,
    )
  }
  const teams: TeamView[] = await getTeams(ctx, projectKey.toUpperCase())
  const needle = team.trim().toLowerCase()
  const found = teams.find((t) => t.key.toLowerCase() === needle || t.name.toLowerCase() === needle)
  if (!found) {
    throw new CliError(
      `No team "${team}" in ${projectKey}. Teams: ${teams.map((t) => t.key).join(', ') || '(none)'}.`,
      ExitCode.Validation,
    )
  }
  return found.id
}
