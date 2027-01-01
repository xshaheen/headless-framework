import { useModule } from '@headless/dashboard-sdk'
import { CommandAction, useAllowedActions } from '@headless/dashboard-sdk/commands'
import {
  DetailPanel,
  FieldGrid,
  Fields,
  FilterToolbar,
  GridField,
  Mono,
  PageFrame,
  PageHeader,
  Section,
  StatusMark,
  Tag,
  Text,
  usePageFrame,
  Timestamp,
  QueryState,
} from '@headless/dashboard-sdk/components'
import { FilterCombobox } from '@headless/dashboard-sdk/combobox'
import { refetchTopics } from '@headless/dashboard-sdk/data'
import { ConsumerIcon, OpenCircuitIcon, RefreshIcon, type IconComponent } from '@headless/dashboard-sdk/icons'
import { useFormat } from '@headless/dashboard-sdk/locale'
import { useQueryClient } from '@headless/dashboard-sdk/query'
import { DataTable } from '@headless/dashboard-sdk/table'
import { useState } from 'react'
import {
  circuitLabels,
  circuitTones,
  formatSeconds,
  spanSeconds,
  topicOf,
  useMessagingCommands,
  type MessageCommandName,
} from '../messages.ts'
import {
  CellText,
  circuitOf,
  consumerRowId,
  findOpenConsumer,
  MessagingStats,
  NodeLink,
  NodeSwitch,
  StaleNotice,
  useCircuits,
  useConsumers,
  useNode,
  useNodeReset,
  type MessagingCircuit,
  type MessagingConsumer,
} from '../parts.tsx'
import { useSequentialState, type IntakeHolder, type SequentialState } from '../sequential.ts'

/**
 * The types that implement a consumer, short: the class name without its namespace, as the list has room for. A
 * consumer of several messages may name several.
 */
function implementations(consumer: MessagingConsumer) {
  return [...new Set(consumer.messages.flatMap((message) => (message.consumerType ? [message.consumerType] : [])))]
}

function shortType(type: string) {
  // A nested or generic type keeps its outer name: `Billing.OrderConsumer+Inner` reads `OrderConsumer+Inner`.
  const generic = type.indexOf('`')
  const plain = generic < 0 ? type : type.slice(0, generic)

  return plain.slice(plain.lastIndexOf('.') + 1)
}

export default function ConsumersView() {
  const format = useFormat()
  const { node, local } = useNode()
  const consumers = useConsumers()
  const circuits = useCircuits()
  useNodeReset()
  // A host can register hundreds of consumers, so the message they consume narrows the list as the operator types.
  const [message, setMessage] = useState('')
  const messageOptions = [...new Set((consumers.data ?? []).flatMap((item) => item.messages.map((each) => each.name)))]
    .sort()
    .map((name) => ({ value: name, label: name }))
  const rows = (consumers.data ?? [])
    .filter((consumer) => !message || consumer.messages.some((each) => each.name === message))
    .map((consumer) => ({ ...consumer, id: consumerRowId(consumer) }))
  const frame = usePageFrame({ viewId: 'messaging.consumers', rows })
  const nodeName = node || local?.name || ''
  // A circuit's link opens its consumer, as the circuit is one consumer's breaker on one node.
  const circuitRows = circuits.data?.items ?? []
  const open = findOpenConsumer(rows, circuitRows, frame.openId)

  return (
    <PageFrame
      frame={frame}
      stats={<MessagingStats />}
      header={
        <PageHeader
          title="Consumers"
          count={consumers.data ? format.number(rows.length) : undefined}
          description="Every consumer the node registers, with how it runs and its circuit breaker."
          toolbar={
            <FilterToolbar active={message ? 1 : 0}>
              <NodeSwitch />
              <FilterCombobox
                label="Message"
                emptyLabel="Any message"
                value={message}
                onChange={setMessage}
                options={messageOptions}
              />
            </FilterToolbar>
          }
        />
      }
      panel={
        open ? (
          <ConsumerPanel
            consumer={open}
            circuit={circuitRows.find((circuit) => circuitOf(circuit, open))}
            nodeName={nodeName}
          />
        ) : undefined
      }
    >
      <StaleNotice
        what="these consumers"
        onRefresh={() => {
          void consumers.refetch()
          void circuits.refetch()
        }}
        failed={consumers.isError || circuits.isError}
      />
      <QueryState query={consumers} label="Loading consumers" rows={4} shape="table">
        {() => (
          <DataTable
            label="Consumers"
            frame={frame}
            rows={rows}
            emptyIcon={ConsumerIcon}
            emptyTitle="No consumers"
            emptyState={message ? `No consumer on this node consumes ${message}.` : 'This node registers no consumers.'}
            columns={[
              {
                id: 'identity',
                header: 'Consumer',
                cell: (row) => (
                  <CellText title={row.identity}>
                    <Mono>{row.identity}</Mono>
                  </CellText>
                ),
                isRowHeader: true,
                kind: 'id',
                width: '2fr',
              },
              {
                id: 'type',
                header: 'Implementation',
                cell: (row) => {
                  const types = implementations(row)

                  return (
                    <CellText title={types.join(', ')}>
                      <Mono>{types.map(shortType).join(', ')}</Mono>
                    </CellText>
                  )
                },
                kind: 'id',
                priority: 2,
                width: '1.5fr',
              },
              {
                id: 'messages',
                header: 'Messages',
                cell: (row) => (
                  <CellText title={row.messages.map((message) => message.name).join(', ')}>
                    {row.messages.map((message) => message.name).join(', ')}
                  </CellText>
                ),
                priority: 2,
                width: '2fr',
              },
              { id: 'lane', header: 'Lane', cell: (row) => row.lane, priority: 2, width: 100 },
              { id: 'delivery', header: 'Delivery', cell: (row) => deliveryLabel(row), priority: 2, width: 130 },
              {
                id: 'runs',
                header: 'Runs here',
                cell: (row) => (
                  <CellText>
                    <StatusMark
                      tone={row.runState === 'runs-here' ? 'ok' : 'off'}
                      label={row.runState === 'runs-here' ? 'Runs here' : 'Not here'}
                    />
                  </CellText>
                ),
                kind: 'status',
                width: 120,
              },
              {
                id: 'concurrency',
                header: 'Concurrency',
                cell: (row) => format.number(row.concurrency),
                kind: 'number',
                priority: 2,
                width: 110,
              },
            ]}
          />
        )}
      </QueryState>
      <Section
        label="Circuit breakers"
        caption={circuits.data ? format.number(circuitRows.length) : undefined}
        description="A breaker opens after repeated failures and closes again on its own; reset one to let its consumer run now."
      >
        <QueryState query={circuits} label="Loading circuit breakers" rows={2} shape="table">
          {(page) => <CircuitsTable circuits={page.items} nodeName={nodeName} />}
        </QueryState>
      </Section>
    </PageFrame>
  )
}

/** How hosts share a sequential consumer when no one host holds it, in the words the panel shows. */
const sharedIntakeLabels: Record<string, string> = {
  keyRouted: 'Every host, each key on one',
  broker: 'Chosen by the broker',
  none: 'Every host: no lock elects one',
}

function holderLabel(holder: IntakeHolder) {
  switch (holder.state) {
    case 'held':
      return holder.node
    case 'none':
      return 'None'
    case 'unavailable':
      return `Unavailable: ${holder.reason}`
  }
}

/**
 * The host that takes a sequential consumer's deliveries in, and the messages waiting to run there. Under the
 * messaging lock that is the holder of each subscription; otherwise every host, or the broker, shares it, so the
 * waiting count is the viewed node's own.
 */
function SequentialFields({ consumer }: { consumer: MessagingConsumer }) {
  const format = useFormat()
  const { node } = useNode()
  const state = useSequentialState(consumer, node, true)

  if (state.isPending) {
    return <GridField label="Active host">Reading…</GridField>
  }

  if (state.isError) {
    return <GridField label="Active host">Unavailable: {state.error.message}</GridField>
  }

  return <SequentialStateFields state={state.data} formatNumber={format.number} />
}

function SequentialStateFields({
  state,
  formatNumber,
}: {
  state: SequentialState
  formatNumber: (value: number) => string
}) {
  const waiting = (value: number | undefined) => (value === undefined ? 'Not reported' : formatNumber(value))

  if (state.intake !== 'lock') {
    return (
      <>
        <GridField label="Active host">
          {(state.intake && sharedIntakeLabels[state.intake]) ?? 'Not reported by this host'}
        </GridField>
        <GridField label="Waiting here">{waiting(state.waiting)}</GridField>
      </>
    )
  }

  // One subscription on the Bus lane; one per message on the Queue lane, each with its own holder.
  const isSingle = state.holders.length === 1
  // A host counts the consumer's waiting messages across every subscription it holds, so each host shows once.
  const holdingHosts = new Map<string, number | undefined>()

  for (const holder of state.holders) {
    if (holder.state === 'held' && !holdingHosts.has(holder.node)) {
      holdingHosts.set(holder.node, holder.waiting)
    }
  }

  return (
    <>
      {state.holders.map((holder) => (
        <GridField
          key={`host-${holder.subscription}`}
          label={isSingle ? 'Active host' : `Active host (${holder.subscription})`}
        >
          {holderLabel(holder)}
        </GridField>
      ))}
      {[...holdingHosts].map(([node, count]) => (
        <GridField key={`waiting-${node}`} label={isSingle ? 'Waiting on active host' : `Waiting on ${node}`}>
          {waiting(count)}
        </GridField>
      ))}
    </>
  )
}

function deliveryLabel(consumer: Pick<MessagingConsumer, 'delivery'>) {
  return consumer.delivery === 'every-instance' ? 'Every instance' : 'Competing'
}

function CircuitsTable({ circuits, nodeName }: { circuits: readonly MessagingCircuit[]; nodeName: string }) {
  const format = useFormat()

  return (
    <DataTable
      label="Circuit breakers"
      rows={circuits}
      emptyState="No consumer has a circuit breaker that has seen a failure on this node."
      rowActions={(circuit) => <CircuitActions circuit={circuit} nodeName={nodeName} />}
      columns={[
        {
          id: 'consumer',
          header: 'Consumer',
          cell: (row) => (
            <CellText title={row.consumer}>
              <NodeLink to={`consumers?open=${encodeURIComponent(row.id)}`}>
                <Mono>{row.consumer}</Mono>
              </NodeLink>
            </CellText>
          ),
          isRowHeader: true,
          kind: 'id',
          width: '2fr',
        },
        {
          id: 'state',
          header: 'State',
          cell: (row) => (
            <CellText>
              <StatusMark tone={circuitTones[row.state]} label={circuitLabels[row.state]} />
            </CellText>
          ),
          kind: 'status',
          width: 120,
        },
        {
          id: 'failures',
          header: 'Failures',
          cell: (row) => `${format.number(row.consecutiveFailures)} of ${format.number(row.failureThreshold)}`,
          kind: 'number',
          priority: 2,
          width: 100,
        },
        {
          id: 'opened',
          header: 'Opened',
          cell: (row) => (row.openedAt ? <Timestamp value={row.openedAt} /> : ''),
          kind: 'time',
          priority: 2,
          width: 110,
        },
        {
          id: 'remaining',
          header: 'Closes in',
          cell: (row) => {
            const seconds = row.estimatedRemainingOpenDuration
              ? spanSeconds(row.estimatedRemainingOpenDuration)
              : undefined

            return seconds === undefined ? '' : formatSeconds(Math.round(seconds), format.number)
          },
          kind: 'duration',
          priority: 2,
          width: 100,
        },
      ]}
    />
  )
}

/**
 * Reset and Force open, as the server allows them now. Both act on the node that serves the circuit, so the toast
 * names it; forcing a circuit open stops the consumer, so it asks first, and the command's definition says so.
 */
function CircuitActions({ circuit, nodeName }: { circuit: MessagingCircuit; nodeName: string }) {
  const module = useModule()
  const client = useQueryClient()
  const { node } = useNode()
  const commands = useMessagingCommands()
  const refusal = useAllowedActions('circuit', [circuit])
  const noun = `circuit of ${circuit.consumer}${nodeName ? ` on ${nodeName}` : ''}`

  const action = (name: MessageCommandName, icon: IconComponent, variant?: 'danger') => {
    const command = commands.find(name)

    return command ? (
      <CommandAction
        key={name}
        module={module.id}
        command={command}
        ids={[circuit.id]}
        noun={noun}
        variant={variant}
        icon={icon}
        appearance="icon"
        commands={commands.all}
        disabledReason={refusal(command.id)}
        // Read back at once: another node's circuit reaches the stream only when this node next reads that node.
        onDone={() => void refetchTopics(client, [topicOf('circuit', node)])}
      />
    ) : null
  }

  return (
    <>
      {action('reset-circuit', RefreshIcon)}
      {action('force-open', OpenCircuitIcon, 'danger')}
    </>
  )
}

function ConsumerPanel({
  consumer,
  circuit,
  nodeName,
}: {
  consumer: MessagingConsumer
  circuit?: MessagingCircuit
  nodeName: string
}) {
  const format = useFormat()
  const rate = consumer.rateLimit
  const breaker = consumer.circuitBreaker
  const batch = consumer.batch

  return (
    <DetailPanel
      label={`Consumer ${consumer.identity}`}
      name={consumer.identity}
      status={
        circuit
          ? { tone: circuitTones[circuit.state], label: `Circuit ${circuitLabels[circuit.state].toLowerCase()}` }
          : undefined
      }
      actions={circuit ? <CircuitActions circuit={circuit} nodeName={nodeName} /> : undefined}
      tabs={[
        {
          id: 'overview',
          label: 'Overview',
          content: (
            <>
              <div>
                <FieldGrid label="Delivery">
                  <GridField label="Lane">{consumer.lane}</GridField>
                  <GridField label="Delivery">{deliveryLabel(consumer)}</GridField>
                  <GridField label="Runs here">
                    {consumer.runState === 'runs-here' ? 'Yes' : 'No, registered only'}
                  </GridField>
                  <GridField label="Concurrency">
                    {batch
                      ? // A batch consumer runs whole batches in parallel, not messages, so the count means batches.
                        `${format.number(consumer.concurrency)} ${consumer.concurrency === 1 ? 'batch' : 'batches'} in flight`
                      : format.number(consumer.concurrency)}
                  </GridField>
                  {consumer.sequential ? <GridField label="Ordering">One at a time per key</GridField> : null}
                  {consumer.sequential && consumer.keyFailure === 'park' ? (
                    <GridField label="After a failure">
                      <NodeLink to={`parked?consumer=${encodeURIComponent(consumer.identity)}`}>Parks the key</NodeLink>
                    </GridField>
                  ) : null}
                  {batch ? (
                    <GridField label="Batch">
                      {`${format.number(batch.maxSize)} messages / ${formatSeconds(batch.maxWaitSeconds, format.number)}`}
                    </GridField>
                  ) : null}
                  {batch?.intake === undefined ? null : (
                    <GridField label="Intake">
                      {`${format.number(batch.intake)} ${batch.intake === 1 ? 'message' : 'messages'} at once`}
                    </GridField>
                  )}
                  {consumer.sequential && consumer.delivery === 'competing' ? (
                    <SequentialFields consumer={consumer} />
                  ) : null}
                  {consumer.consumeOnly ? (
                    <GridField label="Consume-only list">
                      {consumer.consumeOnly === 'listed' ? 'Listed' : 'Not listed'}
                    </GridField>
                  ) : null}
                  {consumer.inboxRetentionSeconds !== undefined ? (
                    <GridField label="Inbox retention">
                      {formatSeconds(consumer.inboxRetentionSeconds, format.number)}
                    </GridField>
                  ) : null}
                  {rate ? (
                    <GridField label="Rate limit" span={2}>
                      {rate.algorithm === 'token-bucket'
                        ? `${format.number(rate.tokensPerPeriod)} per ${formatSeconds(rate.replenishmentPeriodSeconds, format.number)}, bursts of ${format.number(rate.tokenLimit)}`
                        : `${format.number(rate.permitLimit)} per ${formatSeconds(rate.windowSeconds, format.number)}`}
                    </GridField>
                  ) : null}
                  {breaker ? (
                    <GridField label="Circuit breaker" span={2}>
                      {breaker.enabled
                        ? [
                            breaker.failureThreshold !== undefined
                              ? `opens after ${format.number(breaker.failureThreshold)} failures`
                              : undefined,
                            breaker.openDurationSeconds !== undefined
                              ? `for ${formatSeconds(breaker.openDurationSeconds, format.number)}`
                              : undefined,
                          ]
                            .filter(Boolean)
                            .join(' ') || 'On'
                        : 'Off'}
                    </GridField>
                  ) : null}
                </FieldGrid>
                <FieldGrid label="Handlers" columns={2}>
                  {consumer.messages.map((message) => (
                    <GridField key={message.name} label={`${message.name} v${message.contractVersion}`} span={2}>
                      {message.consumerType ? (
                        <Mono>
                          {message.handlerMethod
                            ? `${message.consumerType}.${message.handlerMethod}`
                            : message.consumerType}
                          {message.responseType ? `, answers ${message.responseType}` : null}
                        </Mono>
                      ) : (
                        'Not reported by this host'
                      )}
                    </GridField>
                  ))}
                </FieldGrid>
              </div>
              {/* The panel lays each top-level child into the next of its two columns, so the side sections share one
                  wrapper: as siblings, a third section would wrap under the fields and clip them. */}
              <div>
                <Fields label="Messages it consumes">
                  <Text as="h3" tone="label">
                    Messages it consumes
                  </Text>
                  <div>
                    {consumer.messages.map((message) => (
                      <Tag key={message.name} variant="square">
                        <NodeLink
                          to={`received?name=${encodeURIComponent(message.name)}&consumer=${encodeURIComponent(consumer.identity)}`}
                        >
                          {`${message.name} v${message.contractVersion}`}
                        </NodeLink>
                      </Tag>
                    ))}
                  </div>
                </Fields>
                {consumer.middleware && consumer.middleware.length > 0 ? (
                  <Fields label="Middleware">
                    <Text as="h3" tone="label">
                      Middleware
                    </Text>
                    <div>
                      {consumer.middleware.map((name) => (
                        <Tag key={name} variant="square">
                          {name}
                        </Tag>
                      ))}
                    </div>
                  </Fields>
                ) : null}
                {consumer.batchMiddleware && consumer.batchMiddleware.length > 0 ? (
                  <Fields label="Batch middleware">
                    <Text as="h3" tone="label">
                      Batch middleware
                    </Text>
                    <div>
                      {consumer.batchMiddleware.map((name) => (
                        <Tag key={name} variant="square">
                          {name}
                        </Tag>
                      ))}
                    </div>
                  </Fields>
                ) : null}
              </div>
            </>
          ),
        },
      ]}
    />
  )
}
