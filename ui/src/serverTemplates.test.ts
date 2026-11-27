import { describe, expect, it } from 'vitest'
import { parseProfile, parseServerTemplate } from './contracts'
import type { Profile } from './GameProfile'
import { parseProtectedSetupDraft, serializeProtectedSetupDraft } from './setupDraft'
import { executableTemplateIssues, newServerTemplate, portableTemplate, previewTemplateArguments, savedRconBindingMatches } from './serverTemplates'

const id = '11111111-1111-4111-8111-111111111111'
const options = newServerTemplate(id, 28001)
const template = { ...options.template, name: 'Synthetic server', arguments: ['--port={gamePort}', '--folder={saveDirectory}/test', '{worldId}'],
  commandTransport: 'Rcon' as const, defaultManagementPort: 28002 }
const profile: Profile = { kind: 'Custom', id, name: 'Synthetic host', serverName: 'Synthetic host', worldId: 'world-one', worldSource: 'Existing',
  worldDirectory: 'C:\\synthetic\\world $&', executablePath: 'C:\\synthetic\\server.exe', crossplay: false, publicListing: false, gamePort: 28001,
  customExecutable: { template, workingDirectory: '', managementPort: null } }

describe('executable server templates', () => {
  it('round trips legacy and executable drafts and exports only the portable definition', () => {
    expect(parseProfile({ ...profile, customExecutable: null }).customExecutable).toBeNull()
    expect(parseProfile({ ...profile, customExecutable: undefined }).customExecutable).toBeUndefined()
    const runtimeExtra = { ...template, password: 'synthetic-secret', executablePath: profile.executablePath,
      additionalPorts: [{ port: 28003, label: 'Query', family: 'Any' as const, protocol: 'TCP' as const, password: 'nested-secret' }] }
    const encoded = JSON.stringify(portableTemplate(runtimeExtra))
    expect(encoded).not.toMatch(/secret|executablePath|synthetic\\\\server/u)
    expect(parseServerTemplate(JSON.parse(encoded)).additionalPorts).toEqual([{ port: 28003, label: 'Query', family: 'Any', protocol: 'TCP' }])
    expect(() => parseServerTemplate({ ...template, schemaVersion: 2 })).toThrow()
    expect(() => parseServerTemplate({ ...template, commandTransport: 'Shell' })).toThrow()
    const draft = serializeProtectedSetupDraft([{ ...profile, customExecutable: { ...profile.customExecutable!, template: runtimeExtra } }], 'server', id)
    expect(draft).not.toContain('synthetic-secret')
    expect(parseProtectedSetupDraft(draft).profiles[0].customExecutable?.workingDirectory).toBe('')
  })

  it('expands the local binding as separate argv entries and keeps RCON separate from all game ports', () => {
    expect(previewTemplateArguments(profile)).toEqual(['--port=28001', '--folder=C:\\synthetic\\world $&/test', 'world-one'])
    expect(executableTemplateIssues(profile, '')).toEqual([])
    const conflicting = { ...profile, customExecutable: { ...profile.customExecutable!,
      template: { ...template, additionalPorts: [{ port: 28002, protocol: 'UDP' as const, label: 'Game', family: 'IPv6' as const }] } } }
    expect(executableTemplateIssues(conflicting, 'mock\nsecret')).toEqual(expect.arrayContaining([
      'Choose a separate RCON port from 1024 to 65535.', 'Use a single-line RCON password of up to 128 printable characters.'
    ]))
    expect(savedRconBindingMatches(profile, { ...profile, customExecutable: { ...profile.customExecutable!, workingDirectory: profile.worldDirectory } })).toBe(true)
    expect(savedRconBindingMatches(profile, { ...profile, customExecutable: { ...profile.customExecutable!, managementPort: 28003 } })).toBe(false)
  })
})
