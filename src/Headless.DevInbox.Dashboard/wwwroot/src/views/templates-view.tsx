import { useDashboard } from '@headless/dashboard-sdk'
import {
  Banner,
  DetailPanel,
  EmptyState,
  ExceptionBlock,
  FieldGrid,
  FilterSelect,
  FilterToolbar,
  GridField,
  LoadError,
  Mono,
  PageFrame,
  PageHeader,
  PayloadView,
  QueryState,
  SegmentedControl,
  Skeleton,
  Tag,
  usePageFrame,
} from '@headless/dashboard-sdk/components'
import { DashboardApiError } from '@headless/dashboard-sdk/data'
import { FunctionIcon } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { SandboxedHtmlFrame } from '@headless/dashboard-sdk/preview'
import { useQuery } from '@headless/dashboard-sdk/query'
import { useSearchParams } from '@headless/dashboard-sdk/router'
import { DataTable, SearchField } from '@headless/dashboard-sdk/table'
import { useState } from 'react'
import { captureTabs } from '../parts.tsx'
import {
  fetchTemplateDetail,
  fetchTemplatePreview,
  fetchTemplates,
  type TemplateDetail,
  type TemplatePreview,
  type TemplateRow,
} from '../templates.ts'

function TemplatesBanner() {
  return (
    <Banner tone="warn">Development only. Previewing developer-registered Razor templates with sample models.</Banner>
  )
}

export default function TemplatesView() {
  const { api } = useDashboard()
  const format = useFormat()
  const [params, setParams] = useSearchParams()
  const search = params.get('search') ?? ''
  const list = useQuery({
    queryKey: ['dev-inbox', 'templates', search],
    queryFn: () => fetchTemplates(api, search),
    staleTime: Infinity,
  })
  const rows = list.data?.items ?? []
  const frame = usePageFrame({ viewId: 'dev-inbox.templates', rows })

  function setSearch(text: string) {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)

        if (text) {
          next.set('search', text)
        } else {
          next.delete('search')
        }

        return next
      },
      { replace: true },
    )
  }

  if (list.data && !list.data.configured) {
    return (
      <PageFrame frame={frame} header={<PageHeader title="Templates" />}>
        <TemplatesBanner />
        <EmptyState icon={FunctionIcon} title="No templates registered." placement="page">
          Call AddDevInboxTemplates(...) and AddHeadlessHtmlRendering() to preview Razor templates here.
        </EmptyState>
      </PageFrame>
    )
  }

  return (
    <PageFrame
      frame={frame}
      header={
        <PageHeader
          title="Templates"
          count={list.data ? format.number(rows.length) : undefined}
          description="Developer-registered Razor templates rendered with sample models."
          toolbar={
            <FilterToolbar
              active={search ? 1 : 0}
              search={
                <SearchField
                  label="Search templates"
                  placeholder="Search templates"
                  compact
                  defaultValue={search}
                  onSearch={setSearch}
                />
              }
            />
          }
        />
      }
      panel={frame.openId ? <OpenTemplate key={frame.openId} id={frame.openId} /> : undefined}
    >
      <TemplatesBanner />
      <QueryState query={list} label="Loading templates" rows={6} shape="table">
        {() => (
          <DataTable<TemplateRow>
            label="Templates"
            frame={frame}
            rows={rows}
            emptyIcon={FunctionIcon}
            emptyTitle={search ? 'No templates match the search' : 'No templates registered.'}
            emptyState={
              search
                ? 'Try other words, or clear the search.'
                : 'Call AddDevInboxTemplates(...) and AddHeadlessHtmlRendering() to preview Razor templates here.'
            }
            columns={[
              {
                id: 'name',
                header: 'Name',
                cell: (row) => (
                  <>
                    {row.name}
                    {row.category ? (
                      <>
                        {' '}
                        <Tag>{row.category}</Tag>
                      </>
                    ) : null}
                  </>
                ),
                isRowHeader: true,
                width: '3fr',
              },
              { id: 'id', header: 'Id', cell: (row) => row.id, kind: 'id', width: '2fr' },
              {
                id: 'samples',
                header: 'Samples',
                cell: (row) => format.number(row.sampleCount),
                kind: 'number',
                width: 100,
              },
              {
                id: 'cultures',
                header: 'Cultures',
                cell: (row) => format.number(row.cultureCount),
                kind: 'number',
                width: 100,
              },
              {
                id: 'plainText',
                header: 'Plain text',
                cell: (row) => <Tag>{row.plainTextSource === 'custom' ? 'Custom' : 'Auto'}</Tag>,
                width: 110,
              },
            ]}
          />
        )}
      </QueryState>
    </PageFrame>
  )
}

function OpenTemplate({ id }: { id: string }) {
  const { api } = useDashboard()
  const detail = useQuery({
    queryKey: ['dev-inbox', 'template', id],
    queryFn: () => fetchTemplateDetail(api, id),
    staleTime: Infinity,
  })
  const isGone = detail.isError && detail.error instanceof DashboardApiError && detail.error.status === 404

  if (detail.data && !isGone) {
    return <TemplatePanel key={detail.data.id} template={detail.data} />
  }

  return (
    <DetailPanel label={`Template ${id}`} name={id} id={id}>
      {detail.isError ? (
        isGone ? (
          <EmptyState role="alert" title="This template is not registered." />
        ) : (
          <LoadError message={detail.error.message} onRetry={() => void detail.refetch()} />
        )
      ) : (
        <Skeleton label={`Loading template ${id}`} shape="fields" rows={4} />
      )}
    </DetailPanel>
  )
}

function TemplatePanel({ template }: { template: TemplateDetail }) {
  const { api } = useDashboard()
  const [sample, setSample] = useState(template.samples[0]?.key ?? '')
  const [culture, setCulture] = useState(template.cultures[0]?.key ?? '')
  const preview = useQuery({
    queryKey: ['dev-inbox', 'template-preview', template.id, sample, culture],
    queryFn: () => fetchTemplatePreview(api, template.id, sample, culture),
    staleTime: 0,
  })

  const sampleOptions = template.samples.map((item) => ({ value: item.key, label: item.label }))
  const cultureOptions = template.cultures.map((item) => ({
    value: item.key,
    label: `${item.label} · ${item.direction.toUpperCase()}`,
  }))

  const hasControls = template.samples.length > 1 || template.cultures.length > 1
  const controls = hasControls ? (
    <>
      {template.samples.length > 1 ? (
        <FilterSelect label="Sample" value={sample} onChange={setSample} options={sampleOptions} isRequired />
      ) : null}
      {template.cultures.length > 1 ? (
        template.cultures.length <= 3 ? (
          <SegmentedControl label="Culture" value={culture} onChange={setCulture} options={cultureOptions} />
        ) : (
          <FilterSelect label="Culture" value={culture} onChange={setCulture} options={cultureOptions} isRequired />
        )
      ) : null}
    </>
  ) : undefined

  const data = preview.data

  if (preview.isError && !data) {
    return (
      <DetailPanel label={`Template ${template.id}`} name={template.name} id={template.id} actions={controls}>
        <LoadError message={preview.error.message} onRetry={() => void preview.refetch()} />
      </DetailPanel>
    )
  }

  if (!data) {
    return (
      <DetailPanel label={`Template ${template.id}`} name={template.name} id={template.id} actions={controls}>
        <Skeleton label={`Rendering ${template.name}`} shape="lines" rows={6} />
      </DetailPanel>
    )
  }

  const facts = <TemplateFacts template={template} preview={data} />

  if (data.renderError) {
    return (
      <DetailPanel
        label={`Template ${template.id}`}
        name={template.name}
        id={template.id}
        status={{ tone: 'fail', label: 'Render failed' }}
        actions={controls}
        defaultTab="error"
        tabs={captureTabs([
          {
            id: 'error',
            label: 'Error',
            content: (
              <ExceptionBlock
                type={data.renderError.type}
                message={data.renderError.message}
                stack={data.renderError.stackTrace ?? undefined}
                expanded
              />
            ),
            facts,
          },
        ])}
      />
    )
  }

  const hasText = data.textBody != null
  const htmlPath = `dev-inbox/templates/${encodeURIComponent(template.id)}/html`
  const frameTitle = data.subject ? `${template.name}: ${data.subject}` : template.name

  const tabs =
    data.hasHtml || hasText
      ? captureTabs([
          {
            id: 'html',
            label: 'HTML',
            // Mounted only once the preview endpoint confirmed rendered HTML: the frame cannot observe HTTP errors.
            content: data.hasHtml ? (
              <SandboxedHtmlFrame path={htmlPath} query={{ sample, culture }} title={frameTitle} />
            ) : null,
            facts,
          },
          {
            id: 'text',
            label: 'Text',
            content: hasText ? <PayloadView content={data.textBody ?? ''} contentType="text/plain" /> : null,
            facts,
          },
        ])
      : captureTabs([
          {
            id: 'preview',
            label: 'Preview',
            content: <EmptyState title="This template rendered empty HTML." />,
            facts,
          },
        ])

  return (
    <DetailPanel
      label={`Template ${template.id}`}
      name={template.name}
      id={template.id}
      actions={controls}
      defaultTab={data.hasHtml ? 'html' : hasText ? 'text' : 'preview'}
      tabs={tabs}
    />
  )
}

function TemplateFacts({ template, preview }: { template: TemplateDetail; preview: TemplatePreview }) {
  const hasDistinctUiCulture = preview.formatCulture !== preview.uiCulture

  return (
    <FieldGrid label="Template" columns={2}>
      {preview.subject ? (
        <GridField label="Subject" span={2}>
          {preview.subject}
        </GridField>
      ) : null}
      {template.category ? <GridField label="Category">{template.category}</GridField> : null}
      <GridField label="Sample">{preview.sampleLabel}</GridField>
      <GridField label="Culture">
        <Mono>{preview.formatCulture}</Mono>
      </GridField>
      {hasDistinctUiCulture ? (
        <GridField label="UI culture">
          <Mono>{preview.uiCulture}</Mono>
        </GridField>
      ) : null}
      <GridField label="Direction">
        <Tag>{preview.direction.toUpperCase()}</Tag>
      </GridField>
      {preview.plainTextSource ? (
        <GridField label="Plain text">
          {preview.plainTextSource === 'custom' ? 'Custom' : 'Auto-derived from HTML'}
        </GridField>
      ) : null}
      {template.description ? (
        <GridField label="Description" span={2}>
          {template.description}
        </GridField>
      ) : null}
    </FieldGrid>
  )
}
