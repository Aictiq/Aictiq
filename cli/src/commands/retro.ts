import { Command } from 'commander'
import type {
  RetroActionView,
  RetroActionsView,
  RetroBoardView,
  RetroCardView,
  RetroSummaryView,
} from '../api/views.js'
import { createContext } from '../context.js'
import type { GlobalOptions } from '../context.js'
import { CliError, ExitCode } from '../errors.js'
import { formatDate, print, printJson, renderFields, renderTable } from '../output.js'
import { resolveTeamId } from './sprint.js'

const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/**
 * Reading a sprint retrospective's outcome: its board and its actions. Running a retro is
 * done in the web app; the server shows each caller only what the retro shows them, so an
 * anonymous retro names no author here either.
 */
export function retroCommand(globals: () => GlobalOptions): Command {
  const retro = new Command('retro').description('Sprint retrospectives')

  retro
    .command('list')
    .description("List a team's retros, newest sprint first")
    .requiredOption('-t, --team <key>', 'Team key, name or id')
    .option('-p, --project <key>', 'Project key; required when the team is named, not an id')
    .action(async (options: { team: string; project?: string }) => {
      const ctx = createContext(globals())
      const teamId = await resolveTeamId(ctx, options.team, options.project)
      const retros = await ctx.client.request<
        RetroSummaryView[],
        '/api/v1/orgs/{orgSlug}/teams/{teamId}/retros',
        'get'
      >('get', '/api/v1/orgs/{orgSlug}/teams/{teamId}/retros', {
        path: { orgSlug: await ctx.org(), teamId },
      })

      if (ctx.json) return printJson(retros)
      if (retros.length === 0) return print('No retros.')
      print(
        renderTable(retros, [
          { header: 'ID', value: (r) => r.id },
          { header: 'SPRINT', value: (r) => r.sprintName },
          { header: 'PHASE', value: (r) => r.phase },
          { header: 'CARDS', value: (r) => String(r.cardCount), align: 'right' },
          {
            header: 'OPEN ACTIONS',
            value: (r) => `${r.openActionCount}/${r.actionCount}`,
            align: 'right',
          },
          { header: 'FACILITATOR', value: (r) => r.facilitator.displayName },
        ]),
      )
    })

  retro
    .command('view')
    .description("Show a retro's columns, cards and, from Discuss on, its ranking")
    .argument('[retroId]', 'Retro id')
    .option('--sprint <sprintId>', "Show this sprint's retro instead")
    .action(async (retroId: string | undefined, options: { sprint?: string }) => {
      if ((retroId === undefined) === (options.sprint === undefined)) {
        throw new CliError('Give a retro id or --sprint <sprintId>, not both.', ExitCode.Validation)
      }
      const ctx = createContext(globals())
      const orgSlug = await ctx.org()
      let board: RetroBoardView
      if (retroId !== undefined) {
        board = await ctx.client.request<
          RetroBoardView,
          '/api/v1/orgs/{orgSlug}/retros/{retroId}',
          'get'
        >('get', '/api/v1/orgs/{orgSlug}/retros/{retroId}', {
          path: { orgSlug, retroId: id(retroId, 'The retro id') },
        })
      } else {
        const sprintId = id(options.sprint!, '--sprint')
        try {
          board = await ctx.client.request<
            RetroBoardView,
            '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/retro',
            'get'
          >('get', '/api/v1/orgs/{orgSlug}/sprints/{sprintId}/retro', {
            path: { orgSlug, sprintId },
          })
        } catch (error) {
          if (error instanceof CliError && error.exitCode === ExitCode.NotFound) {
            throw new CliError(
              `Sprint ${sprintId} has no retro, or you cannot see it.`,
              ExitCode.NotFound,
            )
          }
          throw error
        }
      }

      if (ctx.json) return printJson(withoutAuthorship(board))
      print(renderBoard(board))
    })

  retro
    .command('actions')
    .description(
      "List a retro's actions (work items) and what is still open from the team's previous retro",
    )
    .argument('<retroId>', 'Retro id')
    .option('--open', 'Only actions whose item is not completed or removed')
    .action(async (retroId: string, options: { open?: boolean }) => {
      const ctx = createContext(globals())
      const view = await ctx.client.request<
        RetroActionsView,
        '/api/v1/orgs/{orgSlug}/retros/{retroId}/actions',
        'get'
      >('get', '/api/v1/orgs/{orgSlug}/retros/{retroId}/actions', {
        path: { orgSlug: await ctx.org(), retroId: id(retroId, 'The retro id') },
      })
      const actions = options.open ? view.actions.filter(isOpen) : view.actions

      if (ctx.json) return printJson({ ...view, actions })
      print(actions.length === 0 ? 'No actions.' : actionTable(actions))
      if (view.previousRetro && view.previous.length > 0) {
        print('')
        print(`Still open from ${view.previousRetro.sprintName}:`)
        print(actionTable(view.previous))
      }
    })

  return retro
}

/**
 * The board without the fields that only the web app's editor needs. `mine`, `canEdit` and a
 * card's version all mark the caller's own cards, which in an anonymous retro is still saying
 * who wrote them; the MCP tools leave them out for the same reason.
 */
export function withoutAuthorship(board: RetroBoardView): RetroBoardView {
  return {
    ...board,
    columns: board.columns.map((column) => ({
      ...column,
      cards: column.cards.map((card): RetroCardView => ({
        id: card.id,
        columnId: card.columnId,
        groupId: card.groupId,
        text: card.text,
        author: card.author,
        votes: card.votes,
      })),
    })),
  }
}

export function isOpen(action: RetroActionView): boolean {
  return action.stateCategory !== 'completed' && action.stateCategory !== 'removed'
}

function actionTable(actions: readonly RetroActionView[]): string {
  return renderTable(actions, [
    { header: 'KEY', value: (a) => a.itemKey },
    { header: 'STATE', value: (a) => a.stateName },
    { header: 'ASSIGNEE', value: (a) => a.assignee?.displayName ?? '' },
    { header: 'DUE', value: (a) => formatDate(a.dueDate) },
    { header: 'TITLE', value: (a) => a.title },
  ])
}

/**
 * The board as text: each column with its groups (and their cards) and its ungrouped cards,
 * then the ranking once there is one. A card names its author only when the server sent one.
 */
export function renderBoard(board: RetroBoardView): string {
  const lines = [
    renderFields([
      ['Retro', `${board.sprintName} (${board.projectKey})`],
      ['Phase', board.phase],
      ['Facilitator', board.facilitator.displayName],
      ['Anonymous', board.isAnonymous ? 'yes' : 'no'],
    ]),
  ]
  const groups = new Map(board.groups.map((g) => [g.id, g]))
  const cards = new Map(board.columns.flatMap((c) => c.cards.map((card) => [card.id, card])))
  for (const column of board.columns) {
    lines.push('')
    const hidden = column.cardCount - column.cards.length
    lines.push(
      `${column.name} (${column.cardCount} ${column.cardCount === 1 ? 'card' : 'cards'}${hidden > 0 ? `, ${hidden} not shown yet` : ''})`,
    )
    for (const group of board.groups.filter((g) => g.columnId === column.id)) {
      lines.push(`  ${group.title.trim() || '(untitled group)'}${votes(group.votes)}`)
      for (const card of column.cards.filter((c) => c.groupId === group.id)) {
        lines.push(cardLine(card, '    '))
      }
    }
    for (const card of column.cards.filter((c) => !c.groupId || !groups.has(c.groupId))) {
      lines.push(cardLine(card, '  '))
    }
  }
  if (board.ranking && board.ranking.length > 0) {
    lines.push('', 'Ranking')
    board.ranking.forEach((rank, index) => {
      const text = rank.groupId
        ? groups.get(rank.groupId)?.title.trim() || '(untitled group)'
        : (cards.get(rank.cardId ?? '')?.text ?? '')
      lines.push(`  ${index + 1}. ${oneLine(text)}${votes(rank.votes)}`)
    })
  }
  return lines.join('\n')
}

function cardLine(card: RetroCardView, indent: string): string {
  const author = card.author ? ` - ${card.author.displayName}` : ''
  const text = card.text.replace(/\r?\n/g, `\n${indent}  `)
  return `${indent}- ${text}${votes(card.votes)}${author}`
}

function votes(count: number | null): string {
  return count === null ? '' : ` (${count} ${count === 1 ? 'vote' : 'votes'})`
}

function oneLine(text: string): string {
  return text.replace(/\s*\r?\n\s*/g, ' ')
}

function id(value: string, what: string): string {
  const trimmed = value.trim()
  if (guidPattern.test(trimmed)) return trimmed
  throw new CliError(`${what} must be an id, not "${value}".`, ExitCode.Validation)
}
