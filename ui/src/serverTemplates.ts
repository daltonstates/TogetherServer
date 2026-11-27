import type { CustomPort, Profile } from './GameProfile'

export const templateLogSources = ['Console', 'File', 'None'] as const
export const templateCommandTransports = ['Stdin', 'WindowsConsole', 'Rcon', 'None'] as const
export const templateStatusProtocols = ['None', 'TcpListener', 'A2S', 'MinecraftJava', 'MinecraftBedrock'] as const

export type ServerTemplate = {
  schemaVersion: 1
  id: string
  revision: string
  name: string
  arguments: string[]
  defaultGamePort: number
  primaryProtocol: 'TCP' | 'UDP'
  additionalPorts: CustomPort[]
  logSource: typeof templateLogSources[number]
  logFile: string | null
  commandTransport: typeof templateCommandTransports[number]
  stopCommand: string | null
  statusProtocol: typeof templateStatusProtocols[number]
  defaultManagementPort: number | null
  sourceUrl?: string | null
  testedVersion?: string | null
}

export type CustomExecutableOptions = { template: ServerTemplate; workingDirectory: string; managementPort: number | null }

export function newServerTemplate(id: string, gamePort: number): CustomExecutableOptions {
  return {
    template: { schemaVersion: 1, id: `custom-${id}`, revision: '1', name: '', arguments: [], defaultGamePort: gamePort,
      primaryProtocol: 'UDP', additionalPorts: [], logSource: 'Console', logFile: null, commandTransport: 'None',
      stopCommand: null, statusProtocol: 'None', defaultManagementPort: null },
    workingDirectory: '', managementPort: null
  }
}

export function portableTemplate(template: ServerTemplate): ServerTemplate {
  const { schemaVersion, id, revision, name, defaultGamePort, primaryProtocol, logSource,
    commandTransport, statusProtocol, sourceUrl, testedVersion } = template
  return { schemaVersion, id, revision, name, defaultGamePort, primaryProtocol, logSource, commandTransport, statusProtocol,
    arguments: [...template.arguments], additionalPorts: template.additionalPorts.map(({ protocol, port, family, label }) => ({ protocol, port, family, label })),
    logFile: logSource === 'File' ? template.logFile : null,
    stopCommand: commandTransport === 'None' ? null : template.stopCommand,
    defaultManagementPort: commandTransport === 'Rcon' ? template.defaultManagementPort : null,
    sourceUrl: sourceUrl || null, testedVersion: testedVersion || null }
}

export function previewTemplateArguments(profile: Profile): string[] {
  const settings = profile.customExecutable
  if (!settings) return []
  const values: Record<string, string> = {
    gamePort: String(profile.gamePort), managementPort: String(settings.managementPort ?? settings.template.defaultManagementPort ?? ''),
    saveDirectory: profile.worldDirectory, workingDirectory: settings.workingDirectory || profile.worldDirectory, worldId: profile.worldId
  }
  return settings.template.arguments.map(argument => argument.replace(/\{([A-Za-z]+)\}/gu,
    (match, name: string) => Object.hasOwn(values, name) ? values[name] : match))
}

export function isSingleConsoleLine(command: string, maximum = 1024): boolean {
  return command.trim().length > 0 && command.length <= maximum && !/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(command)
}

export function updateExecutableTemplate(profile: Profile, template: ServerTemplate): Partial<Profile> {
  if (!profile.customExecutable) return {}
  return {
    customExecutable: { ...profile.customExecutable, template },
    custom: { gameName: template.name, primaryProtocol: template.primaryProtocol,
      shareJoinAddress: profile.custom?.shareJoinAddress ?? true, additionalPorts: template.additionalPorts }
  }
}

export function effectiveManagementPort(options: CustomExecutableOptions): number | null {
  return options.template.commandTransport === 'Rcon' ? options.managementPort ?? options.template.defaultManagementPort : null
}

export function savedRconBindingMatches(profile: Profile, saved?: Profile): boolean {
  if (!profile.customExecutable || !saved?.customExecutable || profile.id !== saved.id) return false
  const path = (value: string) => value.trim().replaceAll('/', '\\').replace(/\\+$/u, '').toLowerCase()
  return path(profile.executablePath) === path(saved.executablePath) &&
    path(profile.customExecutable.workingDirectory || profile.worldDirectory) === path(saved.customExecutable.workingDirectory || saved.worldDirectory) &&
    effectiveManagementPort(profile.customExecutable) === effectiveManagementPort(saved.customExecutable)
}

const placeholders = new Set(['gamePort', 'managementPort', 'saveDirectory', 'workingDirectory', 'worldId'])
const portIsValid = (port: number | null) => port !== null && Number.isInteger(port) && port >= 1024 && port <= 65535

export function executableTemplateIssues(profile: Profile, password: string): string[] {
  const settings = profile.customExecutable
  if (!settings) return []
  const { template } = settings
  const issues: string[] = []
  if (!/^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9])?$/u.test(template.id) || template.id.includes('..') || !isSingleConsoleLine(template.revision, 40))
    issues.push('Enter a valid template ID and revision.')
  if (template.arguments.length > 32 || template.arguments.some(argument => argument.length > 512 ||
      /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(argument)))
    issues.push('Use up to 32 launch arguments, at most 512 characters each.')
  if (template.arguments.some(argument => [...argument.matchAll(/\{([^{}]*)\}/gu)].some(([, name]) =>
    !placeholders.has(name) || name === 'managementPort' && template.commandTransport !== 'Rcon') ||
    /[{}]/u.test(argument.replace(/\{[^{}]*\}/gu, ''))))
    issues.push('Use only the launch argument placeholders listed in Server app.')
  if (!portIsValid(template.defaultGamePort) || template.defaultManagementPort !== null && !portIsValid(template.defaultManagementPort))
    issues.push('Use template default ports from 1024 to 65535.')
  if (template.additionalPorts.length > 8 || template.additionalPorts.some(port => !portIsValid(port.port) || !isSingleConsoleLine(port.label, 64)))
    issues.push('Use up to eight additional ports from 1024 to 65535 with short labels.')
  const overlaps = (left: CustomPort, right: CustomPort) => left.port === right.port && left.protocol === right.protocol &&
    (left.family === 'Any' || right.family === 'Any' || left.family === right.family)
  if (template.additionalPorts.some((port, index) => overlaps(port, { port: profile.gamePort, protocol: template.primaryProtocol, label: 'Game', family: 'Any' }) ||
      template.additionalPorts.slice(0, index).some(other => overlaps(port, other))))
    issues.push('Resolve overlapping additional ports.')
  if (template.additionalPorts.some(port => port.protocol === template.primaryProtocol && port.port === template.defaultGamePort))
    issues.push('Resolve the overlap with the template default game port.')
  if ((['TcpListener', 'MinecraftJava'].includes(template.statusProtocol) && template.primaryProtocol !== 'TCP') ||
      (['A2S', 'MinecraftBedrock'].includes(template.statusProtocol) && template.primaryProtocol !== 'UDP'))
    issues.push('Match the primary game protocol to the selected status check.')
  if (template.logSource === 'File' && (!template.logFile?.trim() || template.logFile.length > 240 ||
      template.logFile.includes('\\') || /[:\p{Cc}\p{Cf}]/u.test(template.logFile) ||
      template.logFile.split('/').some(part => !part || part === '.' || part === '..')))
    issues.push('Enter a log path relative to the working directory, using forward slashes.')
  if (template.stopCommand && (!isSingleConsoleLine(template.stopCommand, 128) || template.stopCommand !== template.stopCommand.trim() || /[{};]/u.test(template.stopCommand)))
    issues.push('Use a single graceful Stop command of up to 128 characters.')
  if (template.commandTransport === 'Rcon') {
    const port = effectiveManagementPort(settings)
    if (!portIsValid(port) || port === profile.gamePort || template.additionalPorts.some(item => item.port === port))
      issues.push('Choose a separate RCON port from 1024 to 65535.')
    if (template.defaultManagementPort !== null && (template.defaultManagementPort === template.defaultGamePort ||
       template.additionalPorts.some(item => item.port === template.defaultManagementPort)))
      issues.push('Choose a template default RCON port distinct from every declared game port.')
    if (password && !isSingleConsoleLine(password, 128)) issues.push('Use a single-line RCON password of up to 128 printable characters.')
  }
  return issues
}
