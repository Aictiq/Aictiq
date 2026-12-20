import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { RetroBoard } from '@/api/retros'
import {
  createRetroTemplate,
  deleteRetroTemplate,
  listTeamRetroTemplates,
  updateRetroTemplate,
  type RetroTemplate,
  type RetroTemplates,
} from '@/api/retroTemplates'
import DeleteConfirmDialog from '@/components/common/DeleteConfirmDialog.vue'
import RetroColumnsEditor from '@/components/retros/RetroColumnsEditor.vue'
import RetroStartDialog from '@/components/retros/RetroStartDialog.vue'
import RetroTemplatesPanel from '@/components/retros/RetroTemplatesPanel.vue'
import { getTeam, type Team } from '@/api/teams'
import { retroTemplateProblem } from '@/lib/retro'
import { ConflictError, ValidationError } from '@/utils/api'

vi.mock('@/api/retroTemplates', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retroTemplates')>()),
  listTeamRetroTemplates: vi.fn(),
  createRetroTemplate: vi.fn(),
  updateRetroTemplate: vi.fn(),
  deleteRetroTemplate: vi.fn(),
}))
vi.mock('@/api/teams', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/teams')>()),
  getTeam: vi.fn(),
}))

const builtIn = (key: string, name: string, columns: string[]): RetroTemplate => ({
  id: null,
  key,
  scope: 'builtIn',
  teamId: null,
  name,
  columns,
  votesPerPerson: 5,
  maxVotesPerTarget: 3,
  canManage: false,
  version: null,
})
const saved = (overrides: Partial<RetroTemplate>): RetroTemplate => ({
  id: 'tpl-team',
  key: null,
  scope: 'team',
  teamId: 't1',
  name: 'Sailboat',
  columns: ['Wind', 'Anchors', 'Rocks'],
  votesPerPerson: 8,
  maxVotesPerTarget: 2,
  canManage: true,
  version: 11,
  ...overrides,
})
const list = (overrides: Partial<RetroTemplates> = {}): RetroTemplates => ({
  templates: [
    builtIn('went-well', 'Went well / To improve / Actions', [
      'Went well',
      'To improve',
      'Actions',
    ]),
    builtIn('four-ls', '4Ls', ['Liked', 'Learned', 'Lacked', 'Longed for']),
    saved({}),
    saved({
      id: 'tpl-project',
      scope: 'project',
      teamId: null,
      name: 'Whole project',
      columns: ['Keep', 'Change'],
    }),
  ],
  canCreateTeamTemplate: true,
  canCreateProjectTemplate: true,
  ...overrides,
})

let client: QueryClient
const global = () => ({ plugins: [[VueQueryPlugin, { queryClient: client }]] as never })

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => {
  client.clear()
  vi.clearAllMocks()
})

describe('the start dialog', () => {
  it('groups the templates as built-in, this team and this project, and starts from the one picked', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(list())
    const wrapper = mount(RetroStartDialog, {
      props: { slug: 'acme', teamId: 't1', sprintName: 'Sprint 7', starting: false, open: true },
      global: global(),
    })
    await flushPromises()

    expect(listTeamRetroTemplates).toHaveBeenCalledWith('acme', 't1')
    expect(wrapper.findAll('legend').map((l) => l.text())).toEqual([
      'Built-in',
      'This team',
      'This project',
    ])
    const radios = wrapper.findAll('input[type="radio"]')
    expect(radios).toHaveLength(4)
    expect((radios[0]!.element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.text()).toContain('Wind · Anchors · Rocks · 8 votes, at most 2 on one card')

    await wrapper.find('form').trigger('submit')
    await radios[2]!.setValue()
    await wrapper.find('form').trigger('submit')
    await radios[1]!.setValue()
    await wrapper.find('form').trigger('submit')
    expect(wrapper.emitted('start')).toEqual([
      [{ template: 'went-well' }],
      [{ templateId: 'tpl-team' }],
      [{ template: 'four-ls' }],
    ])
    wrapper.unmount()
  })

  it('leaves out a group with nothing in it', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(
      list({ templates: [builtIn('went-well', 'Went well', ['A', 'B'])] }),
    )
    const wrapper = mount(RetroStartDialog, {
      props: { slug: 'acme', teamId: 't1', sprintName: 'Sprint 7', starting: false, open: true },
      global: global(),
    })
    await flushPromises()

    expect(wrapper.findAll('legend').map((l) => l.text())).toEqual(['Built-in'])
    wrapper.unmount()
  })
})

describe('the team settings templates panel', () => {
  const mountPanel = () =>
    mount(RetroTemplatesPanel, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1' },
      global: { ...global(), stubs: { DeleteConfirmDialog: true } },
    })

  it('lists the team and project templates and saves a new one for the team', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(list())
    vi.mocked(createRetroTemplate).mockResolvedValue(saved({ id: 'tpl-new', name: 'Starfish' }))
    const wrapper = mountPanel()
    await flushPromises()

    expect(
      wrapper.findAll('[data-testid="retro-template"]').map((t) => t.find('p').text()),
    ).toEqual(['Sailboat', 'Whole project'])
    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'New retro template')!
      .trigger('click')
    const save = () => wrapper.findAll('button').find((b) => b.text() === 'Save template')!
    // Blank to begin with: nothing is sent until it follows the rules, and no complaint yet.
    expect(save().attributes('disabled')).toBeDefined()
    expect(wrapper.find('[role="alert"]').exists()).toBe(false)

    await wrapper.find('#retro-template-name').setValue('  Starfish ')
    const columns = wrapper.findAll('input[aria-label^="Column"]')
    await columns[0]!.setValue('Keep')
    await columns[1]!.setValue('keep')
    expect(wrapper.find('[role="alert"]').text()).toBe('Two columns cannot have the same name.')
    await columns[1]!.setValue('Stop')
    await wrapper.find('form').trigger('submit')
    await flushPromises()

    expect(createRetroTemplate).toHaveBeenCalledWith('acme', 'WEB', 't1', {
      name: 'Starfish',
      columns: ['Keep', 'Stop'],
      votesPerPerson: 5,
      maxVotesPerTarget: 3,
    })
    expect(wrapper.find('form').exists()).toBe(false)
    wrapper.unmount()
  })

  it('lets a project admin share a new template with every team of the project', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(list())
    vi.mocked(createRetroTemplate).mockResolvedValue(saved({ scope: 'project', teamId: null }))
    const wrapper = mountPanel()
    await flushPromises()

    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'New retro template')!
      .trigger('click')
    await wrapper.find('#retro-template-name').setValue('Shared')
    const columns = wrapper.findAll('input[aria-label^="Column"]')
    await columns[0]!.setValue('Up')
    await columns[1]!.setValue('Down')
    await wrapper.find('input[type="checkbox"]').setValue(true)
    await wrapper.find('form').trigger('submit')
    await flushPromises()

    expect(createRetroTemplate).toHaveBeenCalledWith('acme', 'WEB', null, expect.anything())
    wrapper.unmount()
  })

  it('edits and deletes with the version it read', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(list())
    vi.mocked(updateRetroTemplate).mockResolvedValue(saved({ name: 'Sailboat 2', version: 12 }))
    vi.mocked(deleteRetroTemplate).mockResolvedValue(undefined)
    const wrapper = mountPanel()
    await flushPromises()

    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Edit')!
      .trigger('click')
    expect((wrapper.find('#retro-template-name').element as HTMLInputElement).value).toBe(
      'Sailboat',
    )
    // An edit keeps its scope: there is nothing to choose it with.
    expect(wrapper.find('input[type="checkbox"]').exists()).toBe(false)
    await wrapper.find('#retro-template-name').setValue('Sailboat 2')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(updateRetroTemplate).toHaveBeenCalledWith(
      'acme',
      'tpl-team',
      {
        name: 'Sailboat 2',
        columns: ['Wind', 'Anchors', 'Rocks'],
        votesPerPerson: 8,
        maxVotesPerTarget: 2,
      },
      11,
    )

    // Deleting asks first, naming the template.
    await wrapper.find('button[aria-label="Delete Whole project"]').trigger('click')
    expect(deleteRetroTemplate).not.toHaveBeenCalled()
    const confirm = wrapper.findComponent(DeleteConfirmDialog)
    expect(confirm.props('name')).toBe('Whole project')
    confirm.vm.$emit('confirm')
    await flushPromises()
    expect(deleteRetroTemplate).toHaveBeenCalledWith('acme', 'tpl-project', 11)
    expect(wrapper.findComponent(DeleteConfirmDialog).exists()).toBe(false)
    wrapper.unmount()
  })

  const editSailboat = async (wrapper: ReturnType<typeof mountPanel>, name: string) => {
    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Edit')!
      .trigger('click')
    await wrapper.find('#retro-template-name').setValue(name)
    await wrapper.find('form').trigger('submit')
    await flushPromises()
  }

  it('shows a taken name by the name field and keeps the edits', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(list())
    vi.mocked(updateRetroTemplate).mockRejectedValue(
      new ValidationError(422, 'Validation failed', {
        type: 'https://aictiq.com/problems/validation',
        errors: { name: ['Another template of this team or project already has this name.'] },
      }),
    )
    const wrapper = mountPanel()
    await flushPromises()

    await editSailboat(wrapper, 'Whole project')

    expect(wrapper.find('form').text()).toContain(
      'Another template of this team or project already has this name.',
    )
    expect((wrapper.find('#retro-template-name').element as HTMLInputElement).value).toBe(
      'Whole project',
    )
    wrapper.unmount()
  })

  it('shows the saved template when someone else changed it first', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(list())
    vi.mocked(updateRetroTemplate).mockRejectedValue(
      new ConflictError(409, 'Conflict', { type: 'https://aictiq.com/problems/conflict' }),
    )
    const wrapper = mountPanel()
    await flushPromises()

    await editSailboat(wrapper, 'Sailboat 2')

    // The form closes rather than offering to write over the newer version, which is refetched.
    expect(wrapper.find('form').exists()).toBe(false)
    expect(listTeamRetroTemplates).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })

  it('offers no changes to someone who may not manage the templates', async () => {
    vi.mocked(listTeamRetroTemplates).mockResolvedValue(
      list({
        templates: list().templates.map((t) => ({ ...t, canManage: false })),
        canCreateTeamTemplate: false,
        canCreateProjectTemplate: false,
      }),
    )
    const wrapper = mountPanel()
    await flushPromises()

    expect(wrapper.findAll('[data-testid="retro-template"]')).toHaveLength(2)
    expect(wrapper.findAll('button').map((b) => b.text())).toEqual([])
    expect(wrapper.text()).toContain(
      "Only a project admin or this team's lead can save retro templates.",
    )
    wrapper.unmount()
  })
})

describe('save as template', () => {
  const board = {
    id: 'r1',
    projectKey: 'WEB',
    teamId: 't1',
    phase: 'setup',
    voting: { votesPerPerson: 6, maxPerTarget: 2, remaining: 6, totalsVisible: false },
    columns: [
      { id: 'c1', name: 'Wind', position: 0, cardCount: 0, cards: [] },
      { id: 'c2', name: 'Rocks', position: 1, cardCount: 0, cards: [] },
    ],
    version: 3,
  } as unknown as RetroBoard

  const mountEditor = () =>
    mount(RetroColumnsEditor, { props: { slug: 'acme', retro: board }, global: global() })

  const team = (canManage: boolean) => vi.mocked(getTeam).mockResolvedValue({ canManage } as Team)

  it('saves the retro s saved columns and vote limits as a team template', async () => {
    team(true)
    vi.mocked(createRetroTemplate).mockResolvedValue(saved({ name: 'Ours' }))
    const wrapper = mountEditor()
    await flushPromises()

    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Save as template')!
      .trigger('click')
    await wrapper.find('input[aria-label="Template name"]').setValue('Ours')
    await wrapper.find('[data-testid="retro-save-as-template"] form').trigger('submit')
    await flushPromises()

    expect(createRetroTemplate).toHaveBeenCalledWith('acme', 'WEB', 't1', {
      name: 'Ours',
      columns: ['Wind', 'Rocks'],
      votesPerPerson: 6,
      maxVotesPerTarget: 2,
    })
    wrapper.unmount()
  })

  it('is not offered to someone who may not manage the team, nor over unsaved columns', async () => {
    team(false)
    const wrapper = mountEditor()
    await flushPromises()
    expect(wrapper.find('[data-testid="retro-save-as-template"]').exists()).toBe(false)
    expect(getTeam).toHaveBeenCalledWith('acme', 'WEB', 't1')
    wrapper.unmount()

    client.clear()
    team(true)
    const editing = mountEditor()
    await flushPromises()
    expect(editing.find('[data-testid="retro-save-as-template"]').exists()).toBe(true)
    await editing.find('input[aria-label="Column 1 name"]').setValue('Sun')
    expect(editing.find('[data-testid="retro-save-as-template"]').exists()).toBe(false)
    editing.unmount()
  })
})

describe('template rules', () => {
  it('match the server: a name, a retro s column rules and its vote limits', () => {
    const ok = {
      name: 'Sailboat',
      columns: ['Wind', 'Rocks'],
      votesPerPerson: 5,
      maxVotesPerTarget: 3,
    }
    expect(retroTemplateProblem(ok)).toBeNull()
    expect(retroTemplateProblem({ ...ok, name: '  ' })).toMatch(/name/)
    expect(retroTemplateProblem({ ...ok, name: 'n'.repeat(81) })).toMatch(/name/)
    expect(retroTemplateProblem({ ...ok, columns: ['Only'] })).toMatch(/2 to 6 columns/)
    expect(retroTemplateProblem({ ...ok, votesPerPerson: 21 })).toMatch(/1 to 20 votes/)
    expect(retroTemplateProblem({ ...ok, maxVotesPerTarget: 6 })).toMatch(/most votes/)
  })
})
