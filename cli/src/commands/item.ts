import { Command, Option } from 'commander'
import type {
  CommentView,
  ItemLinkView,
  PagedResult,
  WorkItemView,
} from '../api/views.js'
import type { WorkItemPriority, WorkItemType } from '../api/views.js'
import { commitAttachments, reportAttachmentWarnings } from '../attachments.js'
import { createContext } from '../context.js'
import type { Context, GlobalOptions } from '../context.js'
import { CliError, ExitCode } from '../errors.js'
import { formatDate, formatNumber, print, printJson, renderFields, renderTable } from '../output.js'
import { resolveSprintTarget } from './sprint.js'
import {
  branchName,
  findState,
  getItem,
  getLabels,
  getTeams,
  getWorkflow,
  normalizeItemKey,
  projectKeyOf,
  readBody,
  resolveLabelIds,
} from '../resolve.js'

const types: WorkItemType[] = ['epic', 'feature', 'story', 'task', 'bug']
const priorities: WorkItemPriority[] = ['none', 'low', 'medium', 'high', 'urgent']

// Shared by `comment` and `comment-edit`, which commit uploads by the same rules.
const attachmentHelp =
  'Upload ids from `aictiq attachment upload` to attach to this comment; a failed attach is an error. Uploads the body links to are attached too, best-effort'

export function itemCommand(globals: () => GlobalOptions): Command {
  const item = new Command('item').description('Work items')

  item
    .command('list')
    .description('List work items in a project')
    .requiredOption('-p, --project <key>', 'Project key, e.g. ACME')
    .option(
      '-f, --filter <expression>',
      'Item filter, e.g. "state:active assignee:@me label:backend"',
    )
    .option('-q, --query <text>', 'Full-text search within the project')
    .option('-s, --sort <field>', 'Sort expression accepted by the API')
    .option('--page <n>', 'Page number', '1')
    .option('--page-size <n>', 'Items per page (max 100)', '25')
    .action(
      async (options: {
        project: string
        filter?: string
        query?: string
        sort?: string
        page: string
        pageSize: string
      }) => {
        const ctx = createContext(globals())
        const page = await ctx.client.request<
          PagedResult<WorkItemView>,
          '/api/v1/orgs/{orgSlug}/projects/{projectKey}/items',
          'get'
        >('get', '/api/v1/orgs/{orgSlug}/projects/{projectKey}/items', {
          path: { orgSlug: await ctx.org(), projectKey: options.project.toUpperCase() },
          query: {
            filter: options.filter,
            q: options.query,
            sort: options.sort,
            page: options.page,
            pageSize: options.pageSize,
          },
        })

        if (ctx.json) return printJson(page)
        if (page.items.length === 0) return print('No items match.')
        print(
          renderTable(page.items, [
            { header: 'KEY', value: (i) => i.key },
            { header: 'TYPE', value: (i) => i.type },
            { header: 'STATE', value: (i) => i.stateCategory },
            { header: 'PRIORITY', value: (i) => i.priority },
            { header: 'PTS', value: (i) => formatNumber(i.points), align: 'right' },
            { header: 'TITLE', value: (i) => i.title },
          ]),
        )
        print('')
        print(`Page ${page.page} of ${Math.max(1, page.totalPages)} · ${page.totalCount} items`)
      },
    )

  item
    .command('view')
    .description('Show one work item')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .option('--comments', 'Include the comment thread')
    .option('--links', 'Include external links')
    .action(async (key: string, options: { comments?: boolean; links?: boolean }) => {
      const ctx = createContext(globals())
      const orgSlug = await ctx.org()
      const itemKey = normalizeItemKey(key)
      const found = await getItem(ctx, itemKey)
      const comments = options.comments ? await listComments(ctx, orgSlug, itemKey) : undefined
      const links = options.links ? await listLinks(ctx, orgSlug, itemKey) : undefined

      if (ctx.json) {
        return printJson({
          ...found,
          ...(comments ? { comments } : {}),
          ...(links ? { links } : {}),
        })
      }

      const state = await stateName(ctx, found)
      print(`${found.key}  ${found.title}`)
      print('')
      print(
        renderFields([
          ['Type', found.type],
          ['State', `${state} (${found.stateCategory})`],
          ['Priority', found.priority],
          ['Assignee', found.assigneeId ?? '(unassigned)'],
          ['Claimed by', found.claimedBy ?? undefined],
          ['Points', formatNumber(found.points)],
          ['Remaining hours', formatNumber(found.remainingHours)],
          ['Labels', found.labels.map((l) => l.name).join(', ')],
          ['Blocked', found.blocked ? 'yes' : ''],
          ['Updated', formatDate(found.updatedAt)],
          ['Version', String(found.version)],
        ]),
      )
      if (found.descriptionMarkdown.trim().length > 0) {
        print('')
        print(found.descriptionMarkdown.trim())
      }
      if (links && links.length > 0) {
        print('')
        print(
          renderTable(links, [
            { header: 'KIND', value: (l) => l.kind },
            { header: 'URL', value: (l) => l.url },
            { header: 'TITLE', value: (l) => l.title ?? '' },
          ]),
        )
      }
      if (comments) {
        print('')
        for (const comment of comments) {
          if (comment.deletedAt) continue
          print(
            `--- ${comment.author.displayName}${comment.author.isAgent ? ' [agent]' : ''} · ${formatDate(comment.createdAt)}`,
          )
          print(comment.bodyMarkdown.trim())
          print('')
        }
      }
    })

  item
    .command('create')
    .description('Create a work item')
    .requiredOption('-p, --project <key>', 'Project key, e.g. ACME')
    .addOption(new Option('-t, --type <type>', 'Item type').choices(types).default('task'))
    .requiredOption('--title <title>', 'Item title')
    .option('-m, --body <markdown>', 'Description in Markdown')
    .option('--body-file <path>', 'Read the description from a file, or - for stdin')
    .addOption(new Option('--priority <priority>', 'Priority').choices(priorities))
    .option('--parent <key>', 'Parent item key, e.g. ACME-100')
    .option('--team <key>', 'Team key or name')
    .option('--labels <names>', 'Comma-separated label names')
    .option('--points <n>', 'Story points')
    .option('--estimate <hours>', 'Original estimate in hours')
    .action(
      async (options: {
        project: string
        type: WorkItemType
        title: string
        body?: string
        bodyFile?: string
        priority?: WorkItemPriority
        parent?: string
        team?: string
        labels?: string
        points?: string
        estimate?: string
      }) => {
        const ctx = createContext(globals())
        const projectKey = options.project.toUpperCase()
        const description = await readBody(options.body, options.bodyFile)
        const parent = options.parent ? await getItem(ctx, options.parent) : undefined
        const teamId = options.team ? await resolveTeamId(ctx, projectKey, options.team) : undefined
        const labelIds = options.labels
          ? resolveLabelIds(options.labels, await getLabels(ctx, projectKey), [])
          : undefined

        const created = await ctx.client.request<
          WorkItemView,
          '/api/v1/orgs/{orgSlug}/projects/{projectKey}/items',
          'post'
        >('post', '/api/v1/orgs/{orgSlug}/projects/{projectKey}/items', {
          path: { orgSlug: await ctx.org(), projectKey },
          body: {
            type: options.type,
            title: options.title,
            ...(description === undefined ? {} : { descriptionMarkdown: description }),
            ...(options.priority ? { priority: options.priority } : {}),
            ...(parent ? { parentId: parent.id } : {}),
            ...(teamId ? { teamId } : {}),
            ...(labelIds ? { labelIds } : {}),
            ...(options.points ? { points: number(options.points, 'points') } : {}),
            ...(options.estimate ? { estimateHours: number(options.estimate, 'estimate') } : {}),
          },
        })

        await commitAttachments(ctx, await ctx.org(), { itemId: created.id }, {
          body: description,
          saved: `${created.key} was created`,
        })
        reportAttachmentWarnings(created)
        if (ctx.json) return printJson(created)
        print(`${created.key}  ${created.title}`)
      },
    )

  item
    .command('update')
    .description('Update a work item')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .option('--title <title>', 'New title')
    .option('-m, --body <markdown>', 'New description in Markdown')
    .option('--body-file <path>', 'Read the description from a file, or - for stdin')
    .addOption(new Option('--priority <priority>', 'Priority').choices(priorities))
    .addOption(new Option('--type <type>', 'Item type').choices(types))
    .option('--assignee <userId>', 'Assignee user id, or "none" to unassign')
    .option('--labels <names>', 'Label names: a plain list replaces, +name/-name adjusts')
    .option('--points <n>', 'Story points')
    .option('--estimate <hours>', 'Original estimate in hours')
    .option('--remaining <hours>', 'Remaining hours')
    .option('--version <n>', 'Expected version; read from the item when omitted')
    .action(
      async (
        key: string,
        options: {
          title?: string
          body?: string
          bodyFile?: string
          priority?: WorkItemPriority
          type?: WorkItemType
          assignee?: string
          labels?: string
          points?: string
          estimate?: string
          remaining?: string
          version?: string
        },
      ) => {
        const ctx = createContext(globals())
        const itemKey = normalizeItemKey(key)
        const current = await getItem(ctx, itemKey)
        const description = await readBody(options.body, options.bodyFile)
        const labelIds = options.labels
          ? resolveLabelIds(
              options.labels,
              await getLabels(ctx, projectKeyOf(itemKey)),
              current.labels,
            )
          : undefined

        const updated = await ctx.client.request<
          WorkItemView,
          '/api/v1/orgs/{orgSlug}/items/{itemKey}',
          'patch'
        >('patch', '/api/v1/orgs/{orgSlug}/items/{itemKey}', {
          path: { orgSlug: await ctx.org(), itemKey },
          body: {
            // The body starts from what the item currently holds and the flags overwrite
            // it. PATCH is partial now, but an older server assigns every nullable field,
            // so there an omitted `parentId` would unparent the item and `--priority high`
            // would quietly detach a story from its feature.
            type: current.type,
            title: current.title,
            descriptionMarkdown: current.descriptionMarkdown,
            stateId: current.stateId,
            priority: current.priority,
            assigneeId: current.assigneeId,
            teamId: current.teamId,
            parentId: current.parentId,
            points: current.points,
            estimateHours: current.estimateHours,
            remainingHours: current.remainingHours,
            completedHours: current.completedHours,
            dueDate: current.dueDate,
            version: options.version ? number(options.version, 'version') : current.version,
            ...(options.title === undefined ? {} : { title: options.title }),
            ...(description === undefined ? {} : { descriptionMarkdown: description }),
            ...(options.priority ? { priority: options.priority } : {}),
            ...(options.type ? { type: options.type } : {}),
            ...(options.assignee === undefined
              ? {}
              : { assigneeId: options.assignee === 'none' ? null : options.assignee }),
            ...(labelIds ? { labelIds } : {}),
            ...(options.points ? { points: number(options.points, 'points') } : {}),
            ...(options.estimate ? { estimateHours: number(options.estimate, 'estimate') } : {}),
            ...(options.remaining
              ? { remainingHours: number(options.remaining, 'remaining') }
              : {}),
          },
        })

        await commitAttachments(ctx, await ctx.org(), { itemId: updated.id }, {
          body: description,
          saved: `${updated.key} was updated`,
        })
        reportAttachmentWarnings(updated)
        if (ctx.json) return printJson(updated)
        print(`${updated.key} updated (version ${updated.version}).`)
      },
    )

  item
    .command('move')
    .description(
      'Move an item: to another board column or workflow state, sprint, parent or backlog rank',
    )
    .argument('<key>', 'Item key, e.g. ACME-123')
    .option(
      '--column <name>',
      'Board column to move to, e.g. "In testing" (see `aictiq board view <key>`). Use this when several columns share a state',
    )
    .option('--force', 'With --column: exceed a WIP limit (team leads and project admins only)')
    .option('--state <name>', 'Workflow state to transition to, e.g. "In Review"')
    .option(
      '--sprint <sprint>',
      "current, next (the team's next planned sprint), backlog, or a sprint id",
    )
    .option('--parent <key>', 'New parent item key')
    .option('--after <key>', 'Rank it directly after this item')
    .option('--before <key>', 'Rank it directly before this item')
    .option('--version <n>', 'Expected version; read from the item when omitted')
    .action(
      async (
        key: string,
        options: {
          column?: string
          force?: boolean
          state?: string
          sprint?: string
          parent?: string
          after?: string
          before?: string
          version?: string
        },
      ) => {
        const ctx = createContext(globals())
        const orgSlug = await ctx.org()
        const itemKey = normalizeItemKey(key)
        const current = await getItem(ctx, itemKey)
        const version = options.version ? number(options.version, 'version') : current.version
        const ranking =
          options.sprint !== undefined ||
          options.parent !== undefined ||
          options.after !== undefined ||
          options.before !== undefined

        if (options.column !== undefined && options.state !== undefined) {
          throw new CliError(
            'Pass either --column or --state, not both. A column already decides the state.',
            ExitCode.Validation,
          )
        }
        if (options.column !== undefined && !options.column.trim()) {
          throw new CliError('--column needs a column name.', ExitCode.Validation)
        }
        if (options.force && options.column === undefined) {
          throw new CliError('--force only applies to --column moves.', ExitCode.Validation)
        }
        if (!options.column && !options.state && !ranking) {
          throw new CliError(
            'Pass --column or --state, or one of --sprint/--parent/--after/--before.',
            ExitCode.Validation,
          )
        }

        // Resolved before anything moves, so a team without a next sprint changes nothing.
        const sprintId =
          options.sprint === undefined
            ? undefined
            : await resolveSprintTarget(ctx, current.teamId, options.sprint)

        let result: WorkItemView = current
        if (options.column) {
          result = await moveToColumn(ctx, itemKey, options.column, version, options.force ?? false)
        }
        if (options.state) {
          const workflow = await getWorkflow(ctx, projectKeyOf(itemKey))
          const state = findState(workflow, options.state)
          result = await ctx.client.request<
            WorkItemView,
            '/api/v1/orgs/{orgSlug}/items/{itemKey}/transition',
            'post'
          >('post', '/api/v1/orgs/{orgSlug}/items/{itemKey}/transition', {
            path: { orgSlug, itemKey },
            body: { toStateId: state.id, version },
          })
        }
        if (ranking) {
          result = await ctx.client.request<
            WorkItemView,
            '/api/v1/orgs/{orgSlug}/items/{itemKey}/move',
            'post'
          >('post', '/api/v1/orgs/{orgSlug}/items/{itemKey}/move', {
            path: { orgSlug, itemKey },
            body: {
              // The column move or transition above already spent the version it read.
              version: options.column || options.state ? result.version : version,
              ...(sprintId === undefined
                ? {}
                : sprintId === null
                  ? { removeSprint: true }
                  : { sprintId }),
              ...(options.parent === undefined
                ? {}
                : { parentKey: normalizeItemKey(options.parent) }),
              ...(options.after === undefined ? {} : { afterKey: normalizeItemKey(options.after) }),
              ...(options.before === undefined
                ? {}
                : { beforeKey: normalizeItemKey(options.before) }),
            },
          })
        }

        if (ctx.json) return printJson(result)
        print(
          options.column
            ? `${result.key} moved to column "${options.column.trim()}" (version ${result.version}).`
            : `${result.key} moved (version ${result.version}).`,
        )
      },
    )

  // Claim is the compare-and-swap: it needs the version it expects to find, so that two
  // agents racing for the same item produce one claim and one 409 (exit code 3). Release
  // and heartbeat act on the claim that already exists and carry no version.
  item
    .command('claim')
    .description('Claim an item for the authenticated identity (compare-and-swap)')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .option('--version <n>', 'Expected version; read from the item when omitted')
    .action(async (key: string, options: { version?: string }) => {
      const ctx = createContext(globals())
      const itemKey = normalizeItemKey(key)
      const version = options.version
        ? number(options.version, 'version')
        : (await getItem(ctx, itemKey)).version
      const result = await ctx.client.request<
        WorkItemView,
        '/api/v1/orgs/{orgSlug}/items/{itemKey}/claim',
        'post'
      >('post', '/api/v1/orgs/{orgSlug}/items/{itemKey}/claim', {
        path: { orgSlug: await ctx.org(), itemKey },
        body: { version },
      })
      if (ctx.json) return printJson(result)
      print(`${itemKey} claimed.`)
    })

  item
    .command('release')
    .description('Release a claim you hold')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .action(async (key: string) => {
      const ctx = createContext(globals())
      const itemKey = normalizeItemKey(key)
      // Release and heartbeat answer 204: they act on a claim that already exists and
      // have nothing to return, so --json reports what happened rather than an empty body.
      await ctx.client.request<void, '/api/v1/orgs/{orgSlug}/items/{itemKey}/release', 'post'>(
        'post',
        '/api/v1/orgs/{orgSlug}/items/{itemKey}/release',
        { path: { orgSlug: await ctx.org(), itemKey } },
      )
      if (ctx.json) return printJson({ key: itemKey, released: true })
      print(`${itemKey} released.`)
    })

  item
    .command('heartbeat')
    .description('Refresh the claim heartbeat so the claim does not go stale')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .action(async (key: string) => {
      const ctx = createContext(globals())
      const itemKey = normalizeItemKey(key)
      await ctx.client.request<void, '/api/v1/orgs/{orgSlug}/items/{itemKey}/heartbeat', 'post'>(
        'post',
        '/api/v1/orgs/{orgSlug}/items/{itemKey}/heartbeat',
        { path: { orgSlug: await ctx.org(), itemKey } },
      )
      if (ctx.json) return printJson({ key: itemKey, heartbeat: new Date().toISOString() })
      print(`${itemKey} heartbeat sent.`)
    })

  item
    .command('comment')
    .description('Add a comment to an item')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .option('-m, --body <markdown>', 'Comment body in Markdown')
    .option('--body-file <path>', 'Read the body from a file, or - for stdin')
    .option('--attachment <id...>', attachmentHelp)
    .action(
      async (key: string, options: { body?: string; bodyFile?: string; attachment?: string[] }) => {
        const ctx = createContext(globals())
        const body = await readBody(options.body, options.bodyFile)
        if (!body || body.trim().length === 0) {
          throw new CliError('Pass -m "text" or --body-file <path>.', ExitCode.Validation)
        }
        const itemKey = normalizeItemKey(key)
        const comment = await postComment(ctx, await ctx.org(), itemKey, body, options.attachment)
        if (ctx.json) return printJson(comment)
        print(`Comment ${comment.id} added to ${itemKey}.`)
      },
    )

  item
    .command('comment-edit')
    .description('Replace the body of a comment you wrote')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .argument('<commentId>', 'Comment id, from `aictiq item view <key> --comments --json`')
    .option('-m, --body <markdown>', 'New comment body in Markdown')
    .option('--body-file <path>', 'Read the body from a file, or - for stdin')
    .option('--attachment <id...>', attachmentHelp)
    .action(
      async (
        key: string,
        commentId: string,
        options: { body?: string; bodyFile?: string; attachment?: string[] },
      ) => {
        const ctx = createContext(globals())
        const body = await readBody(options.body, options.bodyFile)
        if (!body || body.trim().length === 0) {
          throw new CliError('Pass -m "text" or --body-file <path>.', ExitCode.Validation)
        }
        const orgSlug = await ctx.org()
        const itemKey = normalizeItemKey(key)
        const comment = await ctx.client.request<
          CommentView,
          '/api/v1/orgs/{orgSlug}/items/{itemKey}/comments/{commentId}',
          'patch'
        >('patch', '/api/v1/orgs/{orgSlug}/items/{itemKey}/comments/{commentId}', {
          path: { orgSlug, itemKey, commentId },
          body: { bodyMarkdown: body },
        })
        await commitAttachments(ctx, orgSlug, { commentId: comment.id }, {
          explicit: options.attachment,
          body,
          saved: `Comment ${comment.id} on ${itemKey} was updated`,
        })
        reportAttachmentWarnings(comment)
        if (ctx.json) return printJson(comment)
        print(`Comment ${comment.id} on ${itemKey} updated.`)
      },
    )

  item
    .command('subtask')
    .description('Create a child item under an existing one')
    .argument('<key>', 'Parent item key, e.g. ACME-123')
    .requiredOption('--title <title>', 'Subtask title')
    .addOption(new Option('-t, --type <type>', 'Item type').choices(types).default('task'))
    .option('-m, --body <markdown>', 'Description in Markdown')
    .option('--body-file <path>', 'Read the description from a file, or - for stdin')
    .option('--estimate <hours>', 'Original estimate in hours')
    .action(
      async (
        key: string,
        options: {
          title: string
          type: WorkItemType
          body?: string
          bodyFile?: string
          estimate?: string
        },
      ) => {
        const ctx = createContext(globals())
        const parentKey = normalizeItemKey(key)
        const parent = await getItem(ctx, parentKey)
        const description = await readBody(options.body, options.bodyFile)

        const created = await ctx.client.request<
          WorkItemView,
          '/api/v1/orgs/{orgSlug}/projects/{projectKey}/items',
          'post'
        >('post', '/api/v1/orgs/{orgSlug}/projects/{projectKey}/items', {
          path: { orgSlug: await ctx.org(), projectKey: projectKeyOf(parentKey) },
          body: {
            type: options.type,
            title: options.title,
            parentId: parent.id,
            ...(parent.teamId ? { teamId: parent.teamId } : {}),
            ...(description === undefined ? {} : { descriptionMarkdown: description }),
            ...(options.estimate ? { estimateHours: number(options.estimate, 'estimate') } : {}),
          },
        })

        await commitAttachments(ctx, await ctx.org(), { itemId: created.id }, {
          body: description,
          saved: `${created.key} was created`,
        })
        reportAttachmentWarnings(created)
        if (ctx.json) return printJson(created)
        print(`${created.key}  ${created.title}`)
      },
    )

  item
    .command('link')
    .description('Attach an external link to an item')
    .argument('<key>', 'Item key, e.g. ACME-123')
    // The link is an argument, not --url: the root command's --url is the instance address,
    // and commander hands it to the root wherever it appears on the line.
    .argument('[url]', 'Any public URL')
    .option('--pr <url>', 'Pull request URL (the same as passing it as the argument)')
    .action(async (key: string, linkUrl: string | undefined, options: { pr?: string }) => {
      const url = linkUrl ?? options.pr
      if (!url)
        throw new CliError(
          'Pass the link: aictiq item link <key> <url>, or --pr <url>. (--url sets the Aictiq instance address.)',
          ExitCode.Validation,
        )
      if (linkUrl && options.pr && linkUrl !== options.pr)
        throw new CliError('Pass one link: the argument or --pr, not both.', ExitCode.Validation)
      const ctx = createContext(globals())
      const link = await ctx.client.request<
        ItemLinkView,
        '/api/v1/orgs/{orgSlug}/items/{itemKey}/links',
        'post'
      >('post', '/api/v1/orgs/{orgSlug}/items/{itemKey}/links', {
        path: { orgSlug: await ctx.org(), itemKey: normalizeItemKey(key) },
        body: { url },
      })

      if (ctx.json) return printJson(link)
      print(`Linked ${link.url} to ${normalizeItemKey(key)}.`)
    })

  item
    .command('branch')
    .description('Print the branch name convention for an item')
    .argument('<key>', 'Item key, e.g. ACME-123')
    .action(async (key: string) => {
      const ctx = createContext(globals())
      const found = await getItem(ctx, key)
      const branch = branchName(found)
      if (ctx.json) return printJson({ key: found.key, branch })
      print(branch)
    })

  return item
}

/**
 * Moves by column name through the board's move path, so the same transition and WIP rules
 * apply as when dragging the card. When the item's state is already shown in the target
 * column only the column changes; otherwise the first reachable state the column shows is
 * taken. This is how to pick between columns that share one workflow state.
 */
async function moveToColumn(
  ctx: Context,
  itemKey: string,
  column: string,
  version: number,
  force: boolean,
): Promise<WorkItemView> {
  try {
    return await ctx.client.request<
      WorkItemView,
      '/api/v1/orgs/{orgSlug}/items/{itemKey}/board-move',
      'post'
    >('post', '/api/v1/orgs/{orgSlug}/items/{itemKey}/board-move', {
      path: { orgSlug: await ctx.org(), itemKey },
      body: { column: column.trim(), toStateId: null, afterKey: null, version, force },
    })
  } catch (error) {
    if (error instanceof CliError && error.problem?.errors?.column) {
      throw new CliError(
        `${error.message}\nList the columns with: aictiq board view ${itemKey}`,
        error.exitCode,
        error.problem,
      )
    }
    // A full column is a 409, but retrying with a fresh version (what exit code 3 asks
    // for) cannot help: the card does not fit until the column empties or --force is used.
    if (error instanceof CliError && error.problem?.type?.endsWith('/problems/wip-limit')) {
      throw new CliError(
        `${error.message}\nWait for the column to free up, or pass --force if you lead the team or administer the project.`,
        ExitCode.Validation,
        error.problem,
      )
    }
    throw error
  }
}

/**
 * A comment has no id until it is posted, so its files are committed right after - the same
 * order the web app uses. Shared with `attachment upload --comment`.
 */
export async function postComment(
  ctx: Context,
  orgSlug: string,
  itemKey: string,
  body: string,
  attachmentIds: readonly string[] | undefined,
): Promise<CommentView> {
  const comment = await ctx.client.request<
    CommentView,
    '/api/v1/orgs/{orgSlug}/items/{itemKey}/comments',
    'post'
  >('post', '/api/v1/orgs/{orgSlug}/items/{itemKey}/comments', {
    path: { orgSlug, itemKey },
    body: { bodyMarkdown: body },
  })
  await commitAttachments(ctx, orgSlug, { commentId: comment.id }, {
    explicit: attachmentIds,
    body,
    saved: `Comment ${comment.id} was added to ${itemKey}`,
    repair: `aictiq item comment-edit ${itemKey} ${comment.id} -m '<body without the broken link>'`,
  })
  reportAttachmentWarnings(comment)
  return comment
}

async function listComments(ctx: Context, orgSlug: string, itemKey: string) {
  const page = await ctx.client.request<
    PagedResult<CommentView>,
    '/api/v1/orgs/{orgSlug}/items/{itemKey}/comments',
    'get'
  >('get', '/api/v1/orgs/{orgSlug}/items/{itemKey}/comments', {
    path: { orgSlug, itemKey },
    query: { pageSize: 100 },
  })
  return page.items
}

async function listLinks(ctx: Context, orgSlug: string, itemKey: string) {
  return ctx.client.request<ItemLinkView[], '/api/v1/orgs/{orgSlug}/items/{itemKey}/links', 'get'>(
    'get',
    '/api/v1/orgs/{orgSlug}/items/{itemKey}/links',
    { path: { orgSlug, itemKey } },
  )
}

async function stateName(ctx: Context, item: WorkItemView): Promise<string> {
  const workflow = await getWorkflow(ctx, projectKeyOf(item.key))
  return workflow.states.find((s) => s.id === item.stateId)?.name ?? item.stateCategory
}

async function resolveTeamId(ctx: Context, projectKey: string, wanted: string): Promise<string> {
  const teams = await getTeams(ctx, projectKey)
  const needle = wanted.trim().toLowerCase()
  const team = teams.find(
    (t) => t.key.toLowerCase() === needle || t.name.toLowerCase() === needle || t.id === wanted,
  )
  if (!team) {
    throw new CliError(
      `No team "${wanted}" in ${projectKey}. Teams: ${teams.map((t) => t.key).join(', ') || '(none)'}.`,
      ExitCode.Validation,
    )
  }
  return team.id
}

function number(raw: string, field: string): number {
  const parsed = Number(raw)
  if (!Number.isFinite(parsed)) {
    throw new CliError(`--${field} must be a number, got "${raw}".`, ExitCode.Validation)
  }
  return parsed
}
