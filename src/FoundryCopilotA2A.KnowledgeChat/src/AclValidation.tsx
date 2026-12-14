import { useEffect, useRef, useState } from 'react'
import { useDelegatedAuthentication } from '@foundry-copilot-a2a/chat-shared/authentication.ts'
import { SettingsSection } from '@foundry-copilot-a2a/chat-shared/SettingsDialog.tsx'
import { enumerate, pageSizes } from './aclEnumeration.ts'

export default function AclValidation({ origin, scope, prefix }: { origin: string; scope: string; prefix: string }) {
  const auth = useDelegatedAuthentication(scope)
  const [size, setSize] = useState(5)
  const [status, setStatus] = useState('')
  const [report, setReport] = useState<Awaited<ReturnType<typeof enumerate>>>()
  const [running, setRunning] = useState(false)
  const active = useRef<AbortController | null>(null)
  useEffect(() => () => active.current?.abort(), [])

  async function run() {
    const controller = new AbortController()
    active.current = controller
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(180000)])
    setRunning(true)
    setReport(undefined)
    setStatus('Checking sign-in...')
    try {
      const token = await auth.getAccessToken()
      const result = await enumerate({ origin, prefix }, token, size, signal, (pages, chunks) =>
        setStatus(`Page ${pages} checked. ${chunks} chunks read.`))
      signal.throwIfAborted()
      setReport(result)
      const outcome = result.passed ? 'Passed' : 'Baseline mismatch'
      const requests = result.pages === 1 ? '1 request' : `${result.pages} requests`
      setStatus(`${outcome} for ${result.tester}: ${result.chunks} of ${result.expected} expected chunks, ${result.sources} PDFs, ${requests}.`)
    } catch (error) {
      setStatus(controller.signal.aborted ? 'Validation cancelled.' : signal.aborted ? 'Validation timed out. Try a larger page size.'
        : `Validation incomplete. ${error instanceof Error && error.name === 'Error' ? error.message : 'Check sign-in and network access, then retry.'}`)
    } finally {
      active.current = null
      setRunning(false)
    }
  }

  return <SettingsSection id="acl-title" title="ACL Docs access check">
    <p>Compare all visible chunks with the approved three PDFs for this account. Only metadata is requested.</p>
    <div className="acl-actions">
      <label>Page size <select value={size} disabled={running} onChange={event => {
        setSize(Number(event.target.value))
        setReport(undefined)
        setStatus('')
      }}>{pageSizes.map(n => <option key={n}>{n}</option>)}</select></label>
      {running ? <button type="button" className="primary-button" onClick={() => active.current?.abort()}>Cancel</button>
        : <button type="button" className="primary-button" disabled={auth.busy} onClick={run}>Run validation</button>}
      {report && <a download="acldocs-validation.json"
        href={`data:application/json;charset=utf-8,${encodeURIComponent(JSON.stringify(report, null, 2))}`}>Download JSON</a>}
    </div>
    <p role="status">{status}</p>
  </SettingsSection>
}
