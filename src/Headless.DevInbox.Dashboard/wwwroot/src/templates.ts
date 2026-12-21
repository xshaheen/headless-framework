import type { DashboardApi } from '@headless/dashboard-sdk/data'

export type TextDirection = 'ltr' | 'rtl'

export type PlainTextSource = 'custom' | 'derived'

export interface TemplateRow {
  id: string
  name: string
  category?: string | null
  description?: string | null
  sampleCount: number
  cultureCount: number
  plainTextSource: PlainTextSource
}

export interface TemplateListResponse {
  configured: boolean
  items: TemplateRow[]
}

export interface TemplateSample {
  key: string
  label: string
}

export interface TemplateCulture {
  key: string
  label: string
  culture: string
  uiCulture: string
  direction: TextDirection
}

export interface TemplateDetail {
  id: string
  name: string
  category?: string | null
  description?: string | null
  plainTextSource: PlainTextSource
  samples: TemplateSample[]
  cultures: TemplateCulture[]
}

export interface TemplateRenderError {
  type: string
  message: string
  stackTrace?: string | null
}

export interface TemplatePreview {
  id: string
  sample: string
  sampleLabel: string
  culture: string
  cultureLabel: string
  formatCulture: string
  uiCulture: string
  direction: TextDirection
  subject?: string | null
  hasHtml: boolean
  textBody?: string | null
  plainTextSource?: PlainTextSource | null
  renderError?: TemplateRenderError | null
}

export function fetchTemplates(api: DashboardApi, search: string): Promise<TemplateListResponse> {
  return api.request<TemplateListResponse>({
    method: 'GET',
    path: 'dev-inbox/templates',
    query: search ? { search } : undefined,
  })
}

export function fetchTemplateDetail(api: DashboardApi, id: string): Promise<TemplateDetail> {
  return api.request<TemplateDetail>({
    method: 'GET',
    path: `dev-inbox/templates/${encodeURIComponent(id)}`,
  })
}

export function fetchTemplatePreview(
  api: DashboardApi,
  id: string,
  sample: string,
  culture: string,
): Promise<TemplatePreview> {
  return api.request<TemplatePreview>({
    method: 'GET',
    path: `dev-inbox/templates/${encodeURIComponent(id)}/preview`,
    query: { sample, culture },
  })
}
