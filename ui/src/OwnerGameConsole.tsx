import { useEffect, useRef, useState, type FormEvent } from 'react'
import { ApiError, changeJson, errorMessage } from './api'
import { Button, Input } from './Controls'
import { parseServerConsoleResult, type Run } from './contracts'
import { isSingleConsoleLine } from './serverTemplates'
import './OwnerGameConsole.css'

type ConsoleFeedback = { ok: boolean; message: string; reply: string | null }

export function OwnerGameConsole({ profileId, run, busy = false }: { profileId: string; run?: Run; busy?: boolean }) {
  const operationId = run?.profileId === profileId && run.processId && ['Starting', 'Process running', 'Listening', 'Running', 'Ready'].includes(run.state)
    ? run.runOperationId : null
  return <section className="owner-game-console" aria-label="Game console">
    {operationId ? <GameCommandForm key={`${profileId}/${operationId}`} profileId={profileId} operationId={operationId} busy={busy} />
      : <p className="helper-text">Game commands are available while this server has an active run.</p>}
  </section>
}

function GameCommandForm({ profileId, operationId, busy }: { profileId: string; operationId: string; busy: boolean }) {
  const request = useRef<AbortController | null>(null)
  const [command, setCommand] = useState('')
  const [sending, setSending] = useState(false)
  const [runChanged, setRunChanged] = useState(false)
  const [feedback, setFeedback] = useState<ConsoleFeedback | null>(null)

  useEffect(() => () => request.current?.abort(), [])

  const submit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    if (busy || runChanged || request.current || !isSingleConsoleLine(command)) return
    const controller = new AbortController()
    request.current = controller
    setSending(true)
    setCommand('')
    setFeedback(null)
    try {
      const result = await changeJson(`/api/local/profiles/${profileId}/console`, 'POST', parseServerConsoleResult,
        { operationId, command }, controller.signal)
      if (controller.signal.aborted) return
      setFeedback(result)
      if (result.code === 'ManagedRunChanged') setRunChanged(true)
    } catch (error) {
      if (controller.signal.aborted) return
      if (error instanceof ApiError && error.code === 'ManagedRunChanged') setRunChanged(true)
      const message = error instanceof ApiError && ['LocalAppUnavailable', 'InvalidResponse', 'InvalidJson'].includes(error.code)
        ? 'Command delivery could not be confirmed. Check the server log before sending again.' : errorMessage(error)
      setFeedback({ ok: false, message, reply: null })
    } finally {
      if (!controller.signal.aborted) {
        request.current = null
        setSending(false)
      }
    }
  }

  return <>
    <form onSubmit={event => void submit(event)} className="owner-game-command-form">
      <label>Game command<Input value={command} autoComplete="off" spellCheck={false} maxLength={1024}
        disabled={busy || sending || runChanged} onChange={event => setCommand(event.target.value)} onPaste={event => {
          if (/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(event.clipboardData.getData('text'))) {
            event.preventDefault()
            setFeedback({ ok: false, message: 'Paste a single game command without line breaks.', reply: null })
          }
        }} /></label>
      <Button type="submit" className="secondary" disabled={busy || sending || runChanged || !isSingleConsoleLine(command)}>
        {sending ? 'Sending…' : 'Send command'}
      </Button>
    </form>
    {feedback && <div className="owner-game-command-response" role="status">
      <span className={feedback.ok ? 'helper-text' : 'warning-text'}>{feedback.message}</span>
      {feedback.reply && <pre aria-label="Game command reply">{feedback.reply}</pre>}
    </div>}
  </>
}
