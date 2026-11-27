import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Run } from './contracts'
import { OwnerGameConsole } from './OwnerGameConsole'

const profileId = '11111111-1111-4111-8111-111111111111'
const run = { profileId, runOperationId: '22222222-2222-4222-8222-222222222222', state: 'Running', processId: 100 } as Run
const response = (result: { ok: boolean; code: string; message: string; reply?: string }) => new Response(JSON.stringify(result))
const commandField = () => screen.getByRole('textbox', { name: 'Game command' })
const send = () => screen.getByRole('button', { name: 'Send command' })

afterEach(() => vi.unstubAllGlobals())

describe('owner game console', () => {
  it('submits only an explicit single line with the profile and active operation', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(response({ ok: true, code: 'ConsoleCommandSent', message: 'Command sent.', reply: 'Server replied.' }))
    vi.stubGlobal('fetch', fetcher)
    render(<OwnerGameConsole profileId={profileId} run={run} />)
    fireEvent.paste(commandField(), { clipboardData: { getData: () => 'status\nsecond command' } })
    expect(send()).toBeDisabled()
    expect(fetcher).not.toHaveBeenCalled()
    fireEvent.change(commandField(), { target: { value: 'status' } })
    expect(fetcher).not.toHaveBeenCalled()
    fireEvent.click(send())
    expect(await screen.findByText('Server replied.')).toBeVisible()
    expect(fetcher).toHaveBeenCalledTimes(1)
    const [path, request] = fetcher.mock.calls[0]
    expect(path).toBe(`/api/local/profiles/${profileId}/console`)
    expect(JSON.parse(String(request?.body))).toEqual({ operationId: run.runOperationId, command: 'status' })
    expect(send()).toBeDisabled()
  })

  it('clears drafts and drops an in-flight reply when the run changes or ends', async () => {
    let finish!: (value: Response) => void
    const fetcher = vi.fn<typeof fetch>().mockImplementation(() => new Promise(resolve => { finish = resolve }))
    vi.stubGlobal('fetch', fetcher)
    const view = render(<OwnerGameConsole profileId={profileId} run={run} />)
    fireEvent.change(commandField(), { target: { value: 'status' } })
    fireEvent.click(send())
    expect(fetcher).toHaveBeenCalledOnce()
    const replacement = { ...run, runOperationId: '33333333-3333-4333-8333-333333333333' }
    view.rerender(<OwnerGameConsole profileId={profileId} run={replacement} />)
    expect(fetcher.mock.calls[0][1]?.signal?.aborted).toBe(true)
    await act(async () => finish(response({ ok: true, code: 'ConsoleCommandSent', message: 'Old reply' })))
    await waitFor(() => expect(commandField()).toHaveValue(''))
    expect(screen.queryByText('Old reply')).not.toBeInTheDocument()
    expect(fetcher).toHaveBeenCalledOnce()
    view.rerender(<OwnerGameConsole profileId={profileId} run={{ ...replacement, state: 'Failed' }} />)
    expect(screen.queryByRole('button', { name: 'Send command' })).not.toBeInTheDocument()
  })
})
