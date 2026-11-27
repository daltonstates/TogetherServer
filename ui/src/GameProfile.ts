import type { CustomExecutableOptions } from './serverTemplates'

export type GameKind = 'Fixture' | 'Valheim' | 'MinecraftJava' | 'MinecraftBedrock' | 'Factorio' | 'Terraria' | 'Custom'

export type CustomPort = {
  protocol: 'TCP' | 'UDP'
  port: number
  label: string
  family: 'Any' | 'IPv4' | 'IPv6'
}

export type CustomGameOptions = {
  gameName: string
  primaryProtocol: 'TCP' | 'UDP'
  shareJoinAddress: boolean
  additionalPorts: CustomPort[]
}

export type Profile = {
  id: string
  kind: GameKind
  name: string
  serverName: string
  crossplay: boolean
  publicListing: boolean
  worldId: string
  sharedSavesEnabled?: boolean
  worldLoadRehearsalId?: string | null
  separateCopySourceProfileId?: string | null
  separateCopyBranchHash?: string | null
  worldSource: 'Existing' | 'New'
  worldDirectory: string
  gamePort: number
  executablePath: string
  minecraft?: { serverJarPath: string } | null
  factorio?: { rconPort: number } | null
  custom?: CustomGameOptions | null
  customExecutable?: CustomExecutableOptions | null
  crashRecovery?: { enabled: boolean } | null
  backups?: { enabled: boolean; retentionCount: number; minimumFreeSpaceMb: number } | null
  maintenance?: { enabled: boolean; message: string } | null
}

export function gameLabel(kind: string): string {
  return kind === 'MinecraftJava' ? 'Minecraft Java Edition' :
    kind === 'MinecraftBedrock' ? 'Minecraft Bedrock Edition' :
      kind === 'Factorio' ? 'Factorio (preview)' : kind === 'Terraria' ? 'Terraria (preview)' : kind
}

export function profileGameLabel(profile: Pick<Profile, 'kind' | 'custom' | 'customExecutable'>): string {
  return profile.kind === 'Custom' ? profile.customExecutable?.template.name.trim() || profile.custom?.gameName?.trim() || 'Custom game' : gameLabel(profile.kind)
}
