import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ref } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'

import {
  archiveDownloadHref,
  deleteArchiveImport,
  formatBytes,
  getArchiveImport,
  listArchiveExports,
  listArchiveImports,
  startArchiveExport,
  startArchiveImport,
  stepPercent,
  uploadArchive,
  type ArchiveExportView,
  type ArchiveImportView,
} from '@/api/archives'
import ArchiveExportsPanel from '@/components/settings/ArchiveExportsPanel.vue'
import { orgScopeKey, projectScopeKey } from '@/composables/useSettingsScope'
import { orgSettingsLinks } from '@/router/paths'
import { ValidationError } from '@/utils/api'
import OrgArchiveImportView from '@/views/settings/OrgArchiveImportView.vue'
import ProjectGeneralView from '@/views/settings/ProjectGeneralView.vue'

vi.mock('@/api/archives', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/api/archives')>()
  return {
    ...actual,
    startArchiveExport: vi.fn(),
    listArchiveExports: vi.fn(),
    getArchiveExport: vi.fn(),
    uploadArchive: vi.fn(),
    startArchiveImport: vi.fn(),
    listArchiveImports: vi.fn(),
    getArchiveImport: vi.fn(),
    deleteArchiveImport: vi.fn(),
  }
})
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), saved: vi.fn() }))
vi.mock('@/composables/useToast', () => ({ useToast: () => toast }))

const wrappers: ReturnType<typeof mount>[] = []

function exportView(overrides: Partial<ArchiveExportView> = {}): ArchiveExportView {
  return {
    id: 'exp-1',
    scope: 'project',
    projectKey: 'DSO',
    status: 'completed',
    totalSteps: 10,
    processedSteps: 10,
    items: 42,
    attachments: 5,
    missingAttachments: 0,
    fileName: 'DSO.zip',
    sizeBytes: 2 * 1024 * 1024,
    error: null,
    createdAt: '2026-12-01T10:00:00Z',
    startedAt: '2026-12-01T10:00:01Z',
    completedAt: '2026-12-01T10:00:05Z',
    expiresAt: '2026-12-08T10:00:05Z',
    downloadUrl: '/api/v1/orgs/acme/projects/DSO/archive-exports/exp-1/download',
    ...overrides,
  }
}

function importView(overrides: Partial<ArchiveImportView> = {}): ArchiveImportView {
  return {
    id: 'imp-1',
    fileName: 'acme.zip',
    sizeBytes: 4096,
    scope: 'organization',
    status: 'uploaded',
    sourceOrganization: 'Acme',
    exportedAt: '2026-12-01T10:00:00Z',
    projects: [
      {
        sourceKey: 'DSO',
        name: 'Design system',
        items: 12,
        attachments: 3,
        wikiPages: 2,
        keyTaken: true,
        suggestedKey: 'DSO2',
        targetKey: null,
        created: false,
      },
      {
        sourceKey: 'WEB',
        name: 'Website',
        items: 4,
        attachments: 0,
        wikiPages: 0,
        keyTaken: false,
        suggestedKey: 'WEB',
        targetKey: null,
        created: false,
      },
    ],
    totalSteps: 0,
    processedSteps: 0,
    failures: [],
    error: null,
    createdAt: '2026-12-02T10:00:00Z',
    startedAt: null,
    completedAt: null,
    ...overrides,
  }
}

beforeEach(() => {
  vi.clearAllMocks()
  vi.mocked(listArchiveExports).mockReset().mockResolvedValue([])
  vi.mocked(listArchiveImports).mockReset().mockResolvedValue([])
})

afterEach(() => {
  wrappers.splice(0).forEach((wrapper) => wrapper.unmount())
  vi.useRealTimers()
})

describe('archive helpers', () => {
  it('computes progress and sizes', () => {
    expect(stepPercent({ status: 'running', totalSteps: 4, processedSteps: 1 })).toBe(25)
    expect(stepPercent({ status: 'pending', totalSteps: 0, processedSteps: 0 })).toBe(0)
    expect(stepPercent({ status: 'completed', totalSteps: 0, processedSteps: 0 })).toBe(100)
    expect(formatBytes(512)).toBe('512 B')
    expect(formatBytes(1536)).toBe('1.5 KB')
  })

  it('keeps download links same-origin under /api/v1', () => {
    expect(archiveDownloadHref('/api/v1/orgs/acme/archive-exports/x/download')).toBe(
      '/api/v1/orgs/acme/archive-exports/x/download',
    )
    expect(archiveDownloadHref('/orgs/acme/archive-exports/x/download')).toBe(
      '/api/v1/orgs/acme/archive-exports/x/download',
    )
  })

  it('adds the archive import tab only when asked', () => {
    expect(orgSettingsLinks('acme').map((link) => link.label)).not.toContain('Import archive')
    expect(orgSettingsLinks('acme', { archiveImport: true })).toContainEqual({
      to: '/o/acme/settings/import',
      label: 'Import archive',
    })
  })
})

describe('ArchiveExportsPanel', () => {
  async function mountPanel(projectKey: string | null = 'DSO') {
    const wrapper = mount(ArchiveExportsPanel, {
      props: { slug: 'acme', projectKey, label: 'Export project data' },
    })
    wrappers.push(wrapper)
    await flushPromises()
    return wrapper
  }

  it('shows a completed export with its download link, counts and expiry', async () => {
    vi.mocked(listArchiveExports).mockResolvedValue([exportView({ missingAttachments: 2 })])
    const wrapper = await mountPanel()

    expect(listArchiveExports).toHaveBeenCalledWith('acme', 'DSO')
    const link = wrapper.get('a[href]')
    expect(link.attributes('href')).toBe(
      '/api/v1/orgs/acme/projects/DSO/archive-exports/exp-1/download',
    )
    expect(link.text()).toBe('Download')
    const text = wrapper.text()
    expect(text).toContain('2.0 MB')
    expect(text).toContain('42 items')
    expect(text).toContain('5 attachments')
    expect(text).toContain('Link expires')
    expect(wrapper.get('[data-testid="archive-missing"]').text()).toContain(
      '2 attachments were no longer stored and are listed in manifest.json',
    )
  })

  it('shows expired and failed exports without a download link', async () => {
    vi.mocked(listArchiveExports).mockResolvedValue([
      exportView({ id: 'a', status: 'expired', downloadUrl: null }),
      exportView({ id: 'b', status: 'failed', error: 'Disk full', downloadUrl: null }),
    ])
    const wrapper = await mountPanel()

    expect(wrapper.find('a[href]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Expired')
    expect(wrapper.text()).toContain('Disk full')
  })

  it('starts an export and polls every 2 seconds until it is done', async () => {
    vi.useFakeTimers()
    const running = exportView({
      status: 'running',
      processedSteps: 3,
      totalSteps: 10,
      downloadUrl: null,
    })
    vi.mocked(startArchiveExport).mockResolvedValue({ ...running, status: 'pending' })
    const wrapper = await mountPanel(null)
    expect(listArchiveExports).toHaveBeenCalledWith('acme', null)

    await wrapper.get('button').trigger('click')
    await flushPromises()
    expect(startArchiveExport).toHaveBeenCalledWith('acme', null)
    expect(wrapper.find('[role="progressbar"]').exists()).toBe(true)
    expect(wrapper.get('button').attributes('disabled')).toBeDefined()

    vi.mocked(listArchiveExports).mockResolvedValue([running])
    await vi.advanceTimersByTimeAsync(2000)
    expect(wrapper.text()).toContain('3 / 10')
    expect(wrapper.get('[role="progressbar"]').attributes('aria-valuenow')).toBe('30')

    vi.mocked(listArchiveExports).mockResolvedValue([exportView()])
    await vi.advanceTimersByTimeAsync(2000)
    expect(wrapper.find('[role="progressbar"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Download')

    const calls = vi.mocked(listArchiveExports).mock.calls.length
    await vi.advanceTimersByTimeAsync(6000)
    expect(vi.mocked(listArchiveExports).mock.calls.length).toBe(calls)
  })
})

describe('OrgArchiveImportView', () => {
  async function mountImport(role = 'admin') {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
    })
    await router.push('/o/acme/settings/import')
    const wrapper = mount(OrgArchiveImportView, {
      global: {
        plugins: [router],
        provide: {
          [orgScopeKey as symbol]: { slug: ref('acme'), record: ref({ role }) },
        },
      },
    })
    wrappers.push(wrapper)
    await flushPromises()
    return wrapper
  }

  async function uploadFile(wrapper: ReturnType<typeof mount>) {
    const input = wrapper.get('input[type="file"]')
    const file = new File(['zip'], 'acme.zip', { type: 'application/zip' })
    Object.defineProperty(input.element, 'files', { value: [file] })
    await input.trigger('change')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    return file
  }

  it('is refused to members', async () => {
    const wrapper = await mountImport('member')
    expect(wrapper.find('[data-testid="archive-import-disabled"]').exists()).toBe(true)
    expect(listArchiveImports).not.toHaveBeenCalled()
  })

  it('shows the file error when the archive is rejected', async () => {
    vi.mocked(uploadArchive).mockRejectedValue(
      new ValidationError(400, 'Invalid', {
        errors: { file: ['This is not an Aictiq archive.'] },
      }),
    )
    const wrapper = await mountImport()
    await uploadFile(wrapper)

    expect(wrapper.text()).toContain('This is not an Aictiq archive.')
    expect(wrapper.find('[data-testid="archive-preview"]').exists()).toBe(false)
  })

  it('uploads, previews with suggested keys, shows key errors inline and starts', async () => {
    vi.useFakeTimers()
    vi.mocked(uploadArchive).mockResolvedValue(importView())
    const wrapper = await mountImport()
    const file = await uploadFile(wrapper)

    expect(uploadArchive).toHaveBeenCalledWith('acme', file)
    const preview = wrapper.get('[data-testid="archive-preview"]')
    expect(preview.text()).toContain('Organization archive')
    expect(preview.text()).toContain('Acme')
    expect(preview.text()).toContain('Design system')
    const dsoInput = wrapper.get('input[aria-label="New key for DSO"]')
    expect((dsoInput.element as HTMLInputElement).value).toBe('DSO2')
    expect(wrapper.get('[data-testid="archive-project-DSO"]').text()).toContain(
      'DSO is already used here.',
    )

    // Going back to the taken key blocks the start.
    await dsoInput.setValue('DSO')
    const startButton = () =>
      wrapper.findAll('button').find((button) => button.text() === 'Start import')!
    expect(startButton().attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('Pick a different key.')

    await dsoInput.setValue('ds3')
    expect(startButton().attributes('disabled')).toBeUndefined()

    vi.mocked(startArchiveImport).mockRejectedValueOnce(
      new ValidationError(400, 'Invalid', {
        errors: { 'keys.DSO': ['DS3 is reserved.'] },
      }),
    )
    await startButton().trigger('click')
    await flushPromises()
    expect(startArchiveImport).toHaveBeenCalledWith('acme', 'imp-1', { DSO: 'DS3', WEB: 'WEB' })
    expect(wrapper.get('[data-testid="archive-project-DSO"]').text()).toContain('DS3 is reserved.')

    await dsoInput.setValue('DSN')
    const pending = importView({ status: 'pending', totalSteps: 8 })
    vi.mocked(startArchiveImport).mockResolvedValueOnce(pending)
    await startButton().trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="archive-job"]').exists()).toBe(true)

    vi.mocked(getArchiveImport).mockResolvedValueOnce({
      ...pending,
      status: 'running',
      processedSteps: 4,
    })
    await vi.advanceTimersByTimeAsync(2000)
    expect(wrapper.text()).toContain('4 / 8')

    const done = importView({
      status: 'completed',
      totalSteps: 8,
      processedSteps: 8,
      projects: pending.projects.map((project) => ({
        ...project,
        targetKey: project.sourceKey === 'DSO' ? 'DSN' : 'WEB',
        created: true,
      })),
      failures: [{ project: 'DSO', kind: 'attachment', reason: 'Missing file' }],
    })
    vi.mocked(getArchiveImport).mockResolvedValueOnce(done)
    await vi.advanceTimersByTimeAsync(2000)
    const created = wrapper.get('[data-testid="archive-created"]')
    expect(created.text()).toContain('2 projects created')
    expect(created.get('a').attributes('href')).toBe('/o/acme/p/DSN/dashboard')
    expect(wrapper.get('[data-testid="archive-failures"]').text()).toContain('Missing file')
    expect(getArchiveImport).toHaveBeenCalledTimes(2)
  })

  it('cancel deletes the uploaded archive', async () => {
    vi.mocked(uploadArchive).mockResolvedValue(importView())
    vi.mocked(deleteArchiveImport).mockResolvedValue(undefined)
    const wrapper = await mountImport()
    await uploadFile(wrapper)

    await wrapper
      .findAll('button')
      .find((button) => button.text() === 'Cancel')!
      .trigger('click')
    await flushPromises()

    expect(deleteArchiveImport).toHaveBeenCalledWith('acme', 'imp-1')
    expect(wrapper.find('[data-testid="archive-preview"]').exists()).toBe(false)
    expect(wrapper.find('input[type="file"]').exists()).toBe(true)
  })

  it('says nothing was kept when an import failed', async () => {
    vi.mocked(listArchiveImports).mockResolvedValue([
      importView({ status: 'failed', error: 'Archive is corrupt' }),
    ])
    const wrapper = await mountImport()
    await wrapper
      .findAll('button')
      .find((button) => button.text() === 'View')!
      .trigger('click')
    await flushPromises()

    const failed = wrapper.get('[data-testid="archive-import-failed"]')
    expect(failed.text()).toContain('Archive is corrupt')
    expect(failed.text()).toContain('Nothing was kept')
  })
})

describe('ProjectGeneralView export section', () => {
  async function mountGeneral(role: 'admin' | 'member' | 'guest') {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
    })
    await router.push('/o/acme/p/DSO/settings/general')
    const record = ref({
      key: 'DSO',
      name: 'Design system',
      description: null,
      visibility: 'organization',
      icon: null,
      color: null,
      role,
      isArchived: false,
      version: 1,
    })
    const wrapper = mount(ProjectGeneralView, {
      global: {
        plugins: [router, createPinia(), [VueQueryPlugin, { queryClient: new QueryClient() }]],
        provide: {
          [projectScopeKey as symbol]: {
            slug: ref('acme'),
            projectKey: ref('DSO'),
            record,
            reload: vi.fn(),
            set: vi.fn(),
          },
        },
        stubs: { DeleteConfirmDialog: true },
      },
    })
    wrappers.push(wrapper)
    await flushPromises()
    return wrapper
  }

  it('offers the export to members', async () => {
    const wrapper = await mountGeneral('member')
    expect(wrapper.find('[data-testid="archive-exports"]').exists()).toBe(true)
    expect(listArchiveExports).toHaveBeenCalledWith('acme', 'DSO')
  })

  it('hides the export from guests', async () => {
    const wrapper = await mountGeneral('guest')
    expect(wrapper.find('[data-testid="archive-exports"]').exists()).toBe(false)
    expect(listArchiveExports).not.toHaveBeenCalled()
  })
})
