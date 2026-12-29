import { createContext, useContext, useEffect, useRef, useState, useSyncExternalStore, type ReactNode } from 'react'
import { Button } from '../components/button.tsx'
import { ProgressBar } from '../components/live.tsx'
import { useDashboard } from '../context.tsx'
import { DashboardApiError } from '../data/api.ts'
import { ActionConfirm, problemsClass, type ConfirmedAction } from './action-confirm.tsx'
import { createCommandsApi, type CommandDefinition, type OperationScope } from './api.ts'
import { startOperation, type OperationRun, type OperationState } from './operation-runner.ts'

/** What an Operation acts on: one command of one module over a filter. */
export interface OperationRequest {
  module: string
  command: CommandDefinition
  filter: unknown
  /** What the rows are, for the confirm and progress text: `failed runs of billing.charge`. */
  noun: string
}

interface ConfirmStep {
  id: number
  request: OperationRequest
  /** Absent until the operator gave the reason and arguments and the server counted the scope. */
  scope?: { scope: OperationScope; reason?: string }
  busy: boolean
  error?: string
}

interface ActiveOperation {
  key: number
  request: OperationRequest
  run: OperationRun
}

interface OperationsValue {
  /** Starts an Operation: confirm its scope, then run it chunk by chunk with progress and Stop. */
  start(request: OperationRequest): void
}

const OperationsContext = createContext<OperationsValue | null>(null)

export interface OperationHostProps {
  children: ReactNode
  /** How long the tab waits between chunks. */
  chunkDelayMs?: number
  /** Reports how many Operation panels are mounted and a callback to stop all running ones cleanly. */
  onActiveChange?: (active: { count: number; stopAll: () => void }) => void
}

/**
 * Hosts Operations in the shell's layout, outside any route, so an Operation keeps running across in-app navigation
 * and its progress and Stop show on every view.
 */
export function OperationHost({ children, chunkDelayMs, onActiveChange }: OperationHostProps) {
  const { api } = useDashboard()
  const [confirm, setConfirm] = useState<ConfirmStep | null>(null)
  const [active, setActive] = useState<ActiveOperation[]>([])
  const [nextKey, setNextKey] = useState(1)
  const confirmIdRef = useRef(0)
  const activeRef = useRef(active)
  activeRef.current = active

  useEffect(() => {
    onActiveChange?.({
      count: active.length,
      stopAll: () => activeRef.current.forEach((item) => item.run.stop({ disarmUnload: true })),
    })
  }, [active.length, onActiveChange])

  useEffect(() => {
    return () => {
      confirmIdRef.current += 1
      onActiveChange?.({ count: 0, stopAll: () => undefined })
    }
  }, [onActiveChange])

  function start(request: OperationRequest) {
    const id = ++confirmIdRef.current
    setConfirm({ id, request, busy: false })
  }

  function cancelConfirm() {
    confirmIdRef.current += 1
    setConfirm(null)
  }

  async function countScope(step: ConfirmStep, action: ConfirmedAction) {
    const { id } = step
    setConfirm((current) => (current?.id === id ? { ...current, busy: true, error: undefined } : current))

    try {
      const scope = await createCommandsApi(api, step.request.module).confirm(step.request.command.id, {
        filter: step.request.filter,
        arguments: action.arguments,
        reason: action.reason,
      })

      if (confirmIdRef.current !== id) {
        return
      }

      setConfirm({ ...step, busy: false, scope: { scope, reason: action.reason } })
    } catch (error) {
      if (confirmIdRef.current !== id) {
        return
      }

      setConfirm({ ...step, busy: false, error: error instanceof DashboardApiError ? error.message : 'Counting the rows failed. Try again.' })
    }
  }

  function run(step: ConfirmStep & { scope: NonNullable<ConfirmStep['scope']> }) {
    const operation = startOperation({
      commands: createCommandsApi(api, step.request.module),
      commandId: step.request.command.id,
      scope: step.scope.scope,
      chunkDelayMs,
    })

    setActive((current) => [...current, { key: nextKey, request: step.request, run: operation }])
    setNextKey((key) => key + 1)
    cancelConfirm()
  }

  const { command, noun } = confirm?.request ?? { command: undefined, noun: '' }
  const scope = confirm?.scope?.scope

  return (
    <OperationsContext.Provider value={{ start }}>
      {active.length > 0 ? (
        // Docked above the view, edge to edge with the view's gutter.
        <section className="border-b bg-card px-5 max-md:px-4" aria-label="Operations">
          {active.map((operation) => (
            <OperationPanel
              key={operation.key}
              label={`${operation.request.command.label} ${operation.request.noun}`}
              run={operation.run}
              onDismiss={() => setActive((current) => current.filter((item) => item.key !== operation.key))}
              onRunAgain={() => {
                setActive((current) => current.filter((item) => item.key !== operation.key))
                start(operation.request)
              }}
            />
          ))}
        </section>
      ) : null}
      {children}
      {confirm && command ? (
        scope ? (
          <ActionConfirm
            key={`${confirm.id}:run`}
            isOpen
            title={`${command.label} ${scope.count} ${noun}`}
            reach={`Runs in chunks of ${scope.chunkSize} from this tab. Rows that arrive after now are not touched.`}
            confirmLabel={`${command.label} ${scope.count} ${noun}`}
            confirmation={scope.confirmation === 'none' ? 'confirm' : scope.confirmation}
            count={scope.count}
            sample={scope.sample}
            isBusy={confirm.busy}
            error={confirm.error}
            onCancel={cancelConfirm}
            onConfirm={() => run({ ...confirm, scope: confirm.scope! })}
          />
        ) : (
          <ActionConfirm
            key={`${confirm.id}:count`}
            isOpen
            title={`${command.label} ${noun}`}
            reach="The next step counts the rows the filter matches now, and shows a sample, before anything runs."
            confirmLabel="Count rows"
            confirmation="none"
            reason="required"
            schema={command.arguments}
            isBusy={confirm.busy}
            error={confirm.error}
            onCancel={cancelConfirm}
            onConfirm={(action) => void countScope(confirm, action)}
          />
        )
      ) : null}
    </OperationsContext.Provider>
  )
}

/** Starts Operations through the shell's host. */
export function useOperations(): OperationsValue {
  const value = useContext(OperationsContext)

  if (!value) {
    throw new Error('useOperations must be called inside <OperationHost>; the shell layout and renderModule provide it.')
  }

  return value
}

const endText: Record<Exclude<OperationState['status'], 'running'>, string> = {
  completed: 'Completed',
  stopped: 'Stopped',
  failed: 'Failed',
  unknown: 'Outcome unknown',
}

export interface OperationPanelProps {
  label: string
  run: OperationRun
  onDismiss: () => void
  onRunAgain: () => void
}

/**
 * An Operation's progress, from the chunk answers alone, with Stop while it runs. When it ends, the skipped and
 * failed rows stay listed with their reasons until dismissed, and `Run again` confirms the remaining rows anew.
 */
export function OperationPanel({ label, run, onDismiss, onRunAgain }: OperationPanelProps) {
  const state = useSyncExternalStore(run.subscribe, run.getState)
  const processed = state.done + state.skipped + state.failed
  const counts = `${processed} of ${state.total} rows · ${state.done} done · ${state.skipped} skipped · ${state.failed} failed`

  return (
    <div
      className="grid grid-cols-[1fr_auto] items-center gap-x-5 gap-y-2 border-b border-border py-3.5 max-md:grid-cols-1"
      role="group"
      aria-label={label}
    >
      <div className="hd-fields">
        {/* The title line is a live region that stays while the Operation runs, so its turn to Completed, Stopped, or
            Failed is announced once; the chunks between change only the progress bar, which answers anyone who asks. */}
        <strong aria-live="polite">{state.status === 'running' ? label : `${label}: ${endText[state.status]}`}</strong>
        <ProgressBar label={`${label} progress`} value={processed} max={state.total} valueText={counts} />
        {state.status === 'failed' || state.status === 'unknown' ? (
          <p role="alert" className="hd-error">
            {state.error}
          </p>
        ) : null}
      </div>
      <div className="hd-actions">
        {state.status === 'running' ? (
          <Button variant="danger" onPress={() => run.stop()}>
            Stop
          </Button>
        ) : (
          <>
            {state.status === 'unknown' && run.resume ? (
              <Button variant="primary" onPress={() => run.resume?.()}>
                Resume
              </Button>
            ) : null}
            <Button onPress={onRunAgain}>Run again</Button>
            <Button variant="ghost" onPress={onDismiss}>
              Dismiss
            </Button>
          </>
        )}
      </div>
      {state.problems.length > 0 && state.status !== 'running' ? (
        <ul className={`col-span-full ${problemsClass}`} aria-label="Rows not changed">
          {state.problems.map((row) => (
            <li key={row.id}>
              <bdi className="hd-mono">{row.id}</bdi>
              <span>{row.outcome === 'failed' ? 'Failed' : 'Skipped'}</span>
              <span className="hd-hint">{row.reason ?? ''}</span>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  )
}
