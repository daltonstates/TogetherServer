import { Button, Input, Select, TextArea } from '../../Controls'
import type { CustomPort, Profile } from '../../GameProfile'
import {
  effectiveManagementPort,
  previewTemplateArguments,
  templateCommandTransports,
  templateLogSources,
  templateStatusProtocols,
  updateExecutableTemplate,
  type ServerTemplate
} from '../../serverTemplates'

const logLabels: Record<ServerTemplate['logSource'], string> = { Console: 'Capture server output', File: 'Read a server log file', None: 'No logs' }
const commandLabels: Record<ServerTemplate['commandTransport'], string> = { Stdin: 'Standard input', WindowsConsole: 'Windows console', Rcon: 'Local RCON', None: 'No commands' }
const statusLabels: Record<ServerTemplate['statusProtocol'], string> = { None: 'Process only', TcpListener: 'TCP listener', A2S: 'Steam A2S', MinecraftJava: 'Minecraft Java', MinecraftBedrock: 'Minecraft Bedrock' }

type ExecutableFields = { profile: Profile; busy: boolean; onChange: (patch: Partial<Profile>) => void }

export function CustomExecutableWorld({ profile, busy, onChange, onBrowse }: ExecutableFields & { onBrowse: () => void }) {
  const settings = profile.customExecutable!
  const field = (name: string) => `setup-${profile.id}-${name}`
  return <div className="settings-grid custom-game-basics">
    <label>Game name<Input id={field('game-name')} disabled={busy} maxLength={80} value={settings.template.name}
      onChange={event => onChange(updateExecutableTemplate(profile, { ...settings.template, name: event.target.value }))} /></label>
    <label>Server name<Input id={field('server-name')} disabled={busy} value={profile.name}
      onChange={event => onChange({ name: event.target.value, serverName: event.target.value })} /></label>
    <label>Save / world key<Input id={field('world-id')} disabled={busy} value={profile.worldId}
      onChange={event => onChange({ worldId: event.target.value })} /><small>TogetherServer uses this key and the save folder to prevent two managed servers from using the same world.</small></label>
    <label className="wide">Save folder<div className="field-with-button"><Input id={field('world-directory')} disabled={busy} value={profile.worldDirectory}
      onChange={event => onChange({ worldDirectory: event.target.value })} /><Button className="secondary" aria-label="Browse for Custom server save folder" disabled={busy} onClick={onBrowse}>Browse</Button></div></label>
  </div>
}

export function CustomExecutableSetup({ profile, busy, onChange, password, passwordConfigured, onPasswordChange,
  onBrowseExecutable, onBrowseWorkingDirectory }: ExecutableFields & {
  password: string
  passwordConfigured: boolean
  onPasswordChange: (password: string) => void
  onBrowseExecutable: () => void
  onBrowseWorkingDirectory: () => void
}) {
  const settings = profile.customExecutable!
  const { template } = settings
  const field = (name: string) => `setup-${profile.id}-${name}`
  const edit = (patch: Partial<ServerTemplate>) => onChange(updateExecutableTemplate(profile, { ...template, ...patch }))
  const changeTransport = (commandTransport: ServerTemplate['commandTransport']) => {
    const managementPort = commandTransport === 'Rcon' ? effectiveManagementPort(settings) ?? 27015 : null
    onChange({ customExecutable: { ...settings, managementPort, template: { ...template, commandTransport,
      defaultManagementPort: managementPort, stopCommand: commandTransport === 'None' ? null : template.stopCommand } } })
    if (commandTransport !== 'Rcon') onPasswordChange('')
  }
  return <div className="custom-template-fields">
    <div className="settings-grid">
      <label className="wide">Installed server executable<div className="field-with-button">
        <Input disabled={busy} value={profile.executablePath} onChange={event => onChange({ executablePath: event.target.value })} />
        <Button className="secondary" aria-label="Browse for Custom server executable" disabled={busy} onClick={onBrowseExecutable}>Browse</Button>
      </div></label>
      <label className="wide">Working folder<div className="field-with-button">
        <Input id={field('working-directory')} disabled={busy} value={settings.workingDirectory} placeholder="Use the save folder"
          onChange={event => onChange({ customExecutable: { ...settings, workingDirectory: event.target.value } })} />
        <Button className="secondary" aria-label="Browse for Custom server working folder" disabled={busy} onClick={onBrowseWorkingDirectory}>Browse</Button>
      </div></label>
      <label className="wide">Launch arguments<TextArea id={field('arguments')} rows={4} spellCheck={false} disabled={busy} value={template.arguments.join('\n')}
        onChange={event => edit({ arguments: event.target.value ? event.target.value.split('\n') : [] })} />
        <small>Enter one argument per line. Use {'{gamePort}'}, {'{saveDirectory}'}, {'{workingDirectory}'}, {'{worldId}'} or {'{managementPort}'} for RCON. Keep passwords in the game’s local settings.</small></label>
    </div>
    <details className="advanced-block"><summary>Game ports and status</summary>
      <div className="settings-grid">
        <label>Game port<Input id={field('game-port')} type="number" min="1024" max="65535" disabled={busy} value={profile.gamePort}
          onChange={event => onChange({ gamePort: Number(event.target.value) })} /></label>
        <label>Primary protocol<Select id={field('status-protocol')} value={template.primaryProtocol} disabled={busy}
          onChange={event => edit({ primaryProtocol: event.target.value as ServerTemplate['primaryProtocol'] })}><option>UDP</option><option>TCP</option></Select></label>
        <label>Status check<Select disabled={busy} value={template.statusProtocol}
          onChange={event => {
            const statusProtocol = event.target.value as ServerTemplate['statusProtocol']
            const primaryProtocol = statusProtocol === 'None' ? template.primaryProtocol : ['TcpListener', 'MinecraftJava'].includes(statusProtocol) ? 'TCP' : 'UDP'
            edit({ statusProtocol, primaryProtocol })
          }}>{templateStatusProtocols.map(option => <option key={option} value={option}>{statusLabels[option]}</option>)}</Select></label>
      </div>
      <TemplatePorts id={field('additional-ports')} template={template} busy={busy} onChange={additionalPorts => edit({ additionalPorts })} />
      {profile.custom && <label className="check-row"><Input type="checkbox" disabled={busy} checked={profile.custom.shareJoinAddress}
        onChange={event => onChange({ custom: { ...profile.custom!, shareJoinAddress: event.target.checked } })} /> Share public IP and primary port with assigned Friends</label>}
    </details>
    <details className="advanced-block"><summary>Logs and commands</summary>
      <div className="settings-grid">
        <label>Log source<Select disabled={busy} value={template.logSource} onChange={event => {
          const logSource = event.target.value as ServerTemplate['logSource']
          edit({ logSource, logFile: logSource === 'File' ? template.logFile : null })
        }}>{templateLogSources.map(option => <option key={option} value={option}>{logLabels[option]}</option>)}</Select></label>
        {template.logSource === 'File' && <label>Log file<Input id={field('log-file')} disabled={busy} maxLength={240} value={template.logFile ?? ''}
          placeholder="logs/latest.log" onChange={event => edit({ logFile: event.target.value })} /><small>Use a path within the working folder.</small></label>}
        <label>Game command transport<Select disabled={busy} value={template.commandTransport}
          onChange={event => changeTransport(event.target.value as ServerTemplate['commandTransport'])}>
          {templateCommandTransports.map(option => <option key={option} value={option}>{commandLabels[option]}</option>)}
        </Select></label>
        {template.commandTransport !== 'None' && <label>Graceful Stop command<Input id={field('stop-command')} disabled={busy} maxLength={128}
          value={template.stopCommand ?? ''} onChange={event => edit({ stopCommand: event.target.value || null })} /><small>Use the game’s own save-and-exit command if supported.</small></label>}
        {template.commandTransport === 'Rcon' && <>
          <label>RCON port on this PC<Input id={field('rcon-port')} type="number" min="1024" max="65535" disabled={busy} value={settings.managementPort ?? ''}
            placeholder={String(template.defaultManagementPort ?? '')}
            onChange={event => onChange({ customExecutable: { ...settings, managementPort: event.target.value ? Number(event.target.value) : null } })} /></label>
          <label>RCON password<Input id={field('rcon-password')} type="password" autoComplete="new-password" disabled={busy} maxLength={128}
            value={password} placeholder={passwordConfigured ? 'Saved on this PC' : undefined} onChange={event => onPasswordChange(event.target.value)} />
            <small>{passwordConfigured ? 'Leave blank to keep the saved password.' : 'Enter the password already configured in the game server before starting.'}</small></label>
          <p className="helper-text wide">Bind the server’s RCON port to IPv4 loopback (127.0.0.1). Keep this port private.</p>
        </>}
      </div>
    </details>
  </div>
}

function TemplatePorts({ id, template, busy, onChange }: { id: string; template: ServerTemplate; busy: boolean; onChange: (ports: CustomPort[]) => void }) {
  const updatePort = (index: number, patch: Partial<CustomPort>) => onChange(template.additionalPorts.map((port, slot) => slot === index ? { ...port, ...patch } : port))
  return <div className="custom-ports" id={id}>
    {template.additionalPorts.map((port, index) => <div className="custom-port-row" key={`${id}-${index}`}>
      <Select disabled={busy} aria-label={`Additional port ${index + 1} protocol`} value={port.protocol}
        onChange={event => updatePort(index, { protocol: event.target.value as CustomPort['protocol'] })}><option>UDP</option><option>TCP</option></Select>
      <Input disabled={busy} aria-label={`Additional port ${index + 1}`} type="number" min="1024" max="65535" value={port.port}
        onChange={event => updatePort(index, { port: Number(event.target.value) })} />
      <Input disabled={busy} aria-label={`Additional port ${index + 1} label`} maxLength={64} value={port.label}
        onChange={event => updatePort(index, { label: event.target.value })} />
      <Select disabled={busy} aria-label={`Additional port ${index + 1} address family`} value={port.family}
        onChange={event => updatePort(index, { family: event.target.value as CustomPort['family'] })}>
        <option value="Any">Any IP</option><option>IPv4</option><option>IPv6</option>
      </Select>
      <Button className="text-button" disabled={busy} aria-label={`Remove additional port ${index + 1}`} onClick={() => onChange(template.additionalPorts.filter((_, slot) => slot !== index))}>Remove</Button>
    </div>)}
    <div><Button className="secondary" disabled={busy || template.additionalPorts.length >= 8} onClick={() => onChange([...template.additionalPorts,
      { protocol: 'UDP', port: Math.min(65_535, template.defaultGamePort + template.additionalPorts.length + 1), label: 'Additional', family: 'Any' }])}>Add another port</Button></div>
  </div>
}

export function CustomExecutableReview({ profile, busy, onChange, onExport, rconStartBlocked }: ExecutableFields & {
  onExport: () => void
  rconStartBlocked: boolean
}) {
  const settings = profile.customExecutable!
  const { template } = settings
  const args = previewTemplateArguments(profile)
  const port = effectiveManagementPort(settings)
  const edit = (patch: Partial<ServerTemplate>) => onChange(updateExecutableTemplate(profile, { ...template, ...patch }))
  return <div className="custom-template-fields">
    <section aria-label="Server launch preview" className="custom-template-preview">
      <h4>Server launch preview</h4>
      <dl className="review-summary">
        <div><dt>Executable</dt><dd><code>{profile.executablePath || 'Select an executable'}</code></dd></div>
        <div><dt>Working folder</dt><dd><code>{settings.workingDirectory || profile.worldDirectory || 'Select a folder'}</code></dd></div>
        <div><dt>Game port</dt><dd>{template.primaryProtocol} {profile.gamePort}</dd></div>
        <div><dt>Status check</dt><dd>{statusLabels[template.statusProtocol]}</dd></div>
        <div><dt>Logs</dt><dd>{logLabels[template.logSource]}{template.logSource === 'File' && template.logFile ? ` · ${template.logFile}` : ''}</dd></div>
        <div><dt>Game commands</dt><dd>{commandLabels[template.commandTransport]}{port === null ? '' : ` · 127.0.0.1:${port}`}</dd></div>
        <div><dt>Graceful Stop</dt><dd>{template.stopCommand ? <code>{template.stopCommand}</code> : 'No Stop command configured'}</dd></div>
        <div><dt>Resolved launch arguments</dt><dd>{args.length ? <ol className="custom-argument-list">{args.map((argument, index) =>
          <li key={index}><code>{argument || '(empty)'}</code></li>)}</ol> : 'None'}</dd></div>
      </dl>
      {rconStartBlocked && <p className="inline-blocker">Add the RCON password in Server app before starting. You can save this setup for later.</p>}
    </section>
    <details className="advanced-block"><summary>Share a template</summary>
      <p className="helper-text">Review the template fields and arguments before sharing. Export leaves out the selected executable, working and save locations, and RCON password.</p>
      <div id={`setup-${profile.id}-template`} className="settings-grid">
        <label>Template ID<Input disabled={busy} maxLength={64} value={template.id} onChange={event => edit({ id: event.target.value })} /></label>
        <label>Revision<Input disabled={busy} maxLength={40} value={template.revision} onChange={event => edit({ revision: event.target.value })} /></label>
        <label>Default game port<Input type="number" min="1024" max="65535" disabled={busy} value={template.defaultGamePort} onChange={event => edit({ defaultGamePort: Number(event.target.value) })} /></label>
        {template.commandTransport === 'Rcon' && <label>Default RCON port<Input type="number" min="1024" max="65535" disabled={busy} value={template.defaultManagementPort ?? ''}
          onChange={event => edit({ defaultManagementPort: event.target.value ? Number(event.target.value) : null })} /></label>}
        <label>Tested game version<Input disabled={busy} maxLength={100} value={template.testedVersion ?? ''} onChange={event => edit({ testedVersion: event.target.value || null })} /></label>
        <label className="wide">Source URL<Input type="url" disabled={busy} maxLength={512} value={template.sourceUrl ?? ''} onChange={event => edit({ sourceUrl: event.target.value || null })} /></label>
      </div>
      <Button className="secondary" disabled={busy} onClick={onExport}>Export template</Button>
    </details>
  </div>
}
