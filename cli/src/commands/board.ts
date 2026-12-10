import { Command } from 'commander'
import type { BoardColumnView, BoardView, WorkflowView, WorkItemView } from '../api/views.js'
import { createContext } from '../context.js'
import type { Context, GlobalOptions } from '../context.js'
import { CliError, ExitCode } from '../errors.js'
import { formatNumber, print, printJson, renderTable } from '../output.js'
import { getItem, normalizeItemKey, projectKeyOf } from '../resolve.js'

/**
 * The column a card shows in, as the board renders it: the column it was dropped in while
 * that column still shows its state, otherwise the first column that shows the state.
 */
export function columnOf(
  item: Pick<WorkItemView, 'stateId' | 'boardColumnId'>,
  columns: readonly BoardColumnView[],
): BoardColumnView | undefined {
  const assigned = columns.find((c) => c.id === item.boardColumnId)
  return assigned?.stateIds.includes(item.stateId)
    ? assigned
    : columns.find((c) => c.stateIds.includes(item.stateId))
}

export function boardCommand(globals: () => GlobalOptions): Command {
  const board = new Command('board').description('Team boards')

  board
    .command('view')
    .description(
      "Show the columns of an item's team board, the workflow states each one shows, and where the item is",
    )
    .argument('<key>', 'Item key, e.g. ACME-123')
    .action(async (key: string) => {
      const ctx = createContext(globals())
      const itemKey = normalizeItemKey(key)
      const item = await getItem(ctx, itemKey)
      if (!item.teamId) {
        throw new CliError(`${itemKey} has no team, so it is on no board.`, ExitCode.NotFound)
      }
      const [view, workflows] = await Promise.all([
        getBoard(ctx, item.teamId),
        getWorkflows(ctx, projectKeyOf(itemKey)),
      ])
      const stateNames = new Map(workflows.flatMap((w) => w.states.map((s) => [s.id, s.name])))
      const current = columnOf(item, view.columns)
      const columns = view.columns.map((c) => ({
        id: c.id,
        name: c.name,
        states: c.stateIds
          .filter((id) => stateNames.has(id))
          .map((id) => ({ id, name: stateNames.get(id)! })),
        wipLimit: c.wipLimit,
        count: c.count,
      }))

      if (ctx.json) {
        return printJson({
          teamId: view.teamId,
          item: { key: item.key, column: current?.name ?? null },
          columns,
        })
      }
      print(
        renderTable(columns, [
          { header: '', value: (c) => (c.id === current?.id ? '*' : '') },
          { header: 'COLUMN', value: (c) => c.name },
          { header: 'STATES', value: (c) => c.states.map((s) => s.name).join(', ') },
          { header: 'WIP', value: (c) => formatNumber(c.wipLimit), align: 'right' },
          { header: 'CARDS', value: (c) => String(c.count), align: 'right' },
        ]),
      )
      print('')
      print(
        current
          ? `* ${item.key} is in "${current.name}". Move it with: aictiq item move ${item.key} --column "<name>"`
          : `${item.key} is not shown on this board (its type or state has no column).`,
      )
    })

  return board
}

async function getBoard(ctx: Context, teamId: string): Promise<BoardView> {
  // take=0: the column configuration and counts, without building any cards.
  return ctx.client.request<BoardView, '/api/v1/orgs/{orgSlug}/teams/{teamId}/board', 'get'>(
    'get',
    '/api/v1/orgs/{orgSlug}/teams/{teamId}/board',
    { path: { orgSlug: await ctx.org(), teamId }, query: { take: 0 } },
  )
}

async function getWorkflows(ctx: Context, projectKey: string): Promise<WorkflowView[]> {
  return ctx.client.request<
    WorkflowView[],
    '/api/v1/orgs/{orgSlug}/projects/{projectKey}/workflows',
    'get'
  >('get', '/api/v1/orgs/{orgSlug}/projects/{projectKey}/workflows', {
    path: { orgSlug: await ctx.org(), projectKey },
  })
}
