import { createRef, type ComponentProps } from 'react'
import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { HostSetupDialog, getSetupIssues } from './HostSetupDialog'
import type { HostSnapshot, Settings } from '../../contracts'
import type { Profile } from '../../GameProfile'
import { newServerTemplate } from '../../serverTemplates'

const profile: Profile = { id: '11111111-1111-4111-8111-111111111111', kind: 'Valheim', name: '', serverName: '', crossplay: false,
  publicListing: false, worldId: '', worldSource: 'New', worldDirectory: '', gamePort: 0, executablePath: '' }
function propsFor(editedProfile: Profile): ComponentProps<typeof HostSetupDialog> {
  const settings = { profiles: [editedProfile] } as Settings
  return { dialogRef: createRef<HTMLDialogElement>(), snapshot: { mode: 'Host', passwordConfigured: {}, managedWorldsRoot: 'C:\\synthetic\\managed' } as unknown as HostSnapshot,
    draft: settings, savedProfiles: [], editedProfile, notice: null, pending: '', dirty: true, setupStep: 'review',
    setupIssues: getSetupIssues(editedProfile, false, '', undefined, false), stepIssues: [], discovery: null, minecraftDiscovery: null,
    sourceRoots: {}, passwords: {}, showPasswords: {}, minecraftSetupMode: {}, minecraftTerms: {}, customScripts: {}, customScriptsSaved: {}, customScriptsLoading: {},
    customScriptsChanged: false, templateRconConfigured: false, rconStartBlocked: false, dataRecoveryBlocked: false, freshWorldsOnly: false,
    onCancel: vi.fn(), onFinishLater: vi.fn(), onAddProfile: vi.fn(), onStepChange: vi.fn(), onChangeGameKind: vi.fn(), onUpdateProfile: vi.fn(),
    onImportWorld: vi.fn(), onBrowseWorld: vi.fn(), onSourceRootChange: vi.fn(), onPasswordChange: vi.fn(), onShowPasswordChange: vi.fn(),
    onBrowseCustomDirectory: vi.fn(), onBrowseCustomExecutable: vi.fn(), onChangeCustomMode: vi.fn(), onImportServerTemplate: vi.fn(), onExportServerTemplate: vi.fn(),
    onBrowseFactorio: vi.fn(), onBrowseTerraria: vi.fn(), onMinecraftSetupModeChange: vi.fn(), onBrowseMinecraft: vi.fn(),
    onApplyMinecraftInstallation: vi.fn(), onScanMinecraft: vi.fn(), onInstallMinecraft: vi.fn(), onMinecraftTermsChange: vi.fn(), onScanValheim: vi.fn(),
    onBrowseServer: vi.fn(), onEditCustomScripts: vi.fn(), onUpdateCustomPort: vi.fn(), onAddCustomPort: vi.fn(), onRemoveCustomPort: vi.fn(),
    onRemoveProfile: vi.fn(), onSave: vi.fn() }
}
function exposeDialog(props: ComponentProps<typeof HostSetupDialog>) {
  act(() => props.dialogRef.current!.setAttribute('open', ''))
}
describe('Host setup review', () => {
  it('focuses the current world fields and keeps technical locations and support behind disclosure', () => {
    const input = { ...propsFor({ ...profile, gamePort: 2456 }), setupStep: 'world' as const }
    render(<HostSetupDialog {...input} />)
    exposeDialog(input)
    expect(screen.getByText('Step 2 of 4 · Choose your world')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: /^World name/ })).toBeVisible()
    expect(screen.getByLabelText(/^Game password/, { selector: 'input[type="password"]' })).toBeVisible()
    expect(screen.getByText('World locations and copy rules').closest('details')).not.toHaveAttribute('open')
    expect(screen.getByText('Valheim · supported features and limits').closest('details')).not.toHaveAttribute('open')
    expect(screen.queryByRole('spinbutton')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Finish later' })).toHaveClass('text-button')
    expect(input.onSave).not.toHaveBeenCalled()
  })
  it('offers distinct Cancel setup and Finish later actions for the first server', () => {
    const props = propsFor(profile)
    const rendered = render(<HostSetupDialog {...props} />)
    exposeDialog(props)
    expect(props.onCancel).not.toHaveBeenCalled()
    expect(props.onFinishLater).not.toHaveBeenCalled()
    fireEvent.click(screen.getByRole('button', { name: 'Cancel setup' }))
    expect(props.onCancel).toHaveBeenCalledOnce()
    expect(props.onSave).not.toHaveBeenCalled()
    fireEvent.click(screen.getByRole('button', { name: 'Finish later' }))
    expect(props.onFinishLater).toHaveBeenCalledOnce()
    rendered.rerender(<HostSetupDialog {...props} pending="save" />)
    expect(screen.getByRole('button', { name: 'Cancel setup' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Finish later' })).toBeDisabled()
  })

  it('shows every setup blocker and moves the owner to its editable field', () => {
    const props = propsFor(profile)
    const rendered = render(<HostSetupDialog {...props} />)
    exposeDialog(props)
    expect(screen.getByRole('region', { name: 'Setup blockers' }).querySelectorAll('li')).toHaveLength(6)
    fireEvent.click(screen.getByRole('button', { name: 'Name your new world.' }))
    expect(props.onStepChange).toHaveBeenCalledWith('world')
    rendered.rerender(<HostSetupDialog {...props} setupStep="world" />)
    expect(document.activeElement).toBe(screen.getByRole('textbox', { name: /^World name/u }))
    fireEvent.click(screen.getByRole('button', { name: 'Enter a game password.' }))
    expect(document.activeElement).toBe(screen.getByLabelText(/^Game password/u, { selector: 'input[type="password"]' }))
  })
  it('dismisses setup blockers without enabling Save and shows them for another server', () => {
    const input = propsFor(profile)
    const rendered = render(<HostSetupDialog {...input} />)
    exposeDialog(input)
    fireEvent.click(within(screen.getByRole('region', { name: 'Setup blockers' })).getByRole('button', { name: 'Dismiss notification' }))
    expect(screen.queryByRole('region', { name: 'Setup blockers' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save for later' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Save and start' })).toBeDisabled()
    expect(input.onSave).not.toHaveBeenCalled()
    rendered.rerender(<HostSetupDialog {...input} />)
    expect(screen.queryByRole('region', { name: 'Setup blockers' })).not.toBeInTheDocument()
    const next = propsFor({ ...profile, id: '22222222-2222-4222-8222-222222222222' })
    rendered.rerender(<HostSetupDialog {...next} dialogRef={input.dialogRef} />)
    expect(screen.getByRole('region', { name: 'Setup blockers' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save and start' })).toBeDisabled()
    expect(next.onSave).not.toHaveBeenCalled()
  })
  it('applies a full non-overlapping port suggestion without starting a server', () => {
    const saved: Profile = { ...profile, gamePort: 2456, name: 'Original', serverName: 'Original', worldId: 'original',
      worldDirectory: 'C:\\synthetic\\one', executablePath: 'C:\\synthetic\\valheim_server.exe' }
    const edited = { ...saved, id: '22222222-2222-4222-8222-222222222222', worldId: 'second', worldDirectory: 'C:\\synthetic\\two' }
    const props = { ...propsFor(edited), setupIssues: [], draft: { profiles: [saved, edited] } as Settings, savedProfiles: [saved] }
    render(<HostSetupDialog {...props} />)
    exposeDialog(props)
    fireEvent.click(screen.getByRole('button', { name: 'Apply suggested ports' }))
    expect(props.onUpdateProfile).toHaveBeenCalledWith(edited.id, { gamePort: 2458 })
    expect(props.onSave).not.toHaveBeenCalled()
  })

  it('reviews expanded arguments for an executable template and leaves RCON setup local', () => {
    const options = newServerTemplate(profile.id, 27016)
    const custom: Profile = { ...profile, kind: 'Custom', name: 'Game night', worldId: 'first-world',
      executablePath: 'C:\\synthetic\\server.exe', worldDirectory: 'C:\\synthetic\\save', gamePort: 27016,
      customExecutable: { ...options, template: { ...options.template, name: 'Custom fixture', arguments: ['--port={gamePort}', '{saveDirectory}'],
        commandTransport: 'Rcon', defaultManagementPort: 27017 } } }
    const props = { ...propsFor(custom), rconStartBlocked: true }
    const view = render(<HostSetupDialog {...props} />)
    exposeDialog(props)
    const review = screen.getByRole('region', { name: 'Server launch preview' })
    expect(within(review).getByText('--port=27016')).toBeVisible()
    expect(within(review).getByText('Local RCON · 127.0.0.1:27017')).toBeVisible()
    expect(within(review).getByText('No Stop command configured')).toBeVisible()
    expect(screen.getByRole('button', { name: 'Save for later' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Save and start' })).toBeDisabled()
    expect(screen.queryByLabelText(/RCON password/u)).not.toBeInTheDocument()
    view.rerender(<HostSetupDialog {...props} setupStep="server" />)
    fireEvent.click(screen.getByText('Logs and commands'))
    expect(screen.getByLabelText(/^RCON password/u)).toHaveAttribute('type', 'password')
    expect(screen.queryByText('Start script')).not.toBeInTheDocument()
  })
})
