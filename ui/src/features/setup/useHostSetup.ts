import { useCallback, useEffect, useRef, useState, type Dispatch, type SetStateAction } from 'react'
import { changeJson, errorMessage, getJson } from '../../api'
import type { ConfirmationOptions } from '../../Confirmation'
import {
  parseActionResult,
  parseBasicResult,
  parseBrowseResult,
  parseCustomScriptResult,
  parseDiscovery,
  parseFactorioImportResult,
  parseTerrariaImportResult,
  parseImportResult,
  parseMinecraftBrowseResult,
  parseMinecraftDiscovery,
  parseMinecraftInstallResult,
  parseServerBrowseResult,
  parseServerTemplateResult,
  parseWorldBrowseResult,
  type ActionResult,
  type AppInstanceView,
  type CustomScriptBundle,
  type Discovery,
  type HostSnapshot,
  type Settings,
  type Snapshot
} from '../../contracts'
import type { CustomPort, Profile } from '../../GameProfile'
import { newServerTemplate, portableTemplate, savedRconBindingMatches, updateExecutableTemplate } from '../../serverTemplates'
import type { MinecraftDiscovery, MinecraftInstallation } from '../../MinecraftSetup'
import {
  hasSensitiveSetupDraft,
  readSetupDraftFrom,
  reconcileProfileRemoval,
  removeSetupDraftFrom,
  parseProtectedSetupDraft,
  serializeProtectedSetupDraft
} from '../../setupDraft'
import { useEditorDirtyGuard, useEditorDraftGuard, useEditorProtectedDraft, type EditorDraftStateChange, type EditorDraftGuardChange } from '../../editorProtectedDraft'
import { setupTemplate } from '../../setupImprovements'
import { parseSetupImportPreview, type SetupImportReview, type SetupSourceFile } from '../../setupImportPreview'
import { getSetupIssues, getStepIssues, isValidGamePassword, type SetupStep } from './HostSetupDialog'

export type SetupNotice = { good: boolean; text: string }

type UseHostSetupOptions = {
  confirm: (options: ConfirmationOptions) => Promise<boolean>
  snapshot: Snapshot | null
  pending: string
  setPending: Dispatch<SetStateAction<string>>
  setNotice: Dispatch<SetStateAction<SetupNotice | null>>
  applySnapshot: (snapshot: Snapshot) => void
  dataRecoveryBlocked: boolean
  instance: AppInstanceView | null
  onDraftStateChange?: EditorDraftStateChange
  onDraftGuardChange?: EditorDraftGuardChange
  onSetupCompleted?: (profileId: string, started: boolean) => void
}

const setupDraftKey = 'togetherserver-first-server-draft-v2'

function changeAction(path: string, method: 'POST' | 'PUT', body?: unknown): Promise<ActionResult> {
  return changeJson(path, method, parseActionResult, body)
}

function minecraftProfile(profile: Profile, item: MinecraftInstallation): Profile {
  return {
    ...profile,
    name: profile.name || `${item.kind === 'MinecraftJava' ? 'Java' : 'Bedrock'} server`,
    worldId: item.worldName,
    worldDirectory: item.serverDirectory,
    gamePort: item.gamePort,
    executablePath: item.executablePath || profile.executablePath,
    minecraft: item.kind === 'MinecraftJava' ? { serverJarPath: item.artifactPath } : null
  }
}

function useModalDialog(open: boolean) {
  const ref = useRef<HTMLDialogElement | null>(null)
  useEffect(() => {
    if (!open || !ref.current) return
    const dialog = ref.current
    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    const visible = (element: HTMLElement) => {
      if (element.closest('[hidden], [inert], [aria-hidden="true"]')) return false
      for (let ancestor: HTMLElement | null = element; ancestor && ancestor !== dialog; ancestor = ancestor.parentElement) {
        if (ancestor instanceof HTMLDetailsElement && !ancestor.open && !ancestor.querySelector(':scope > summary')?.contains(element)) return false
        const style = getComputedStyle(ancestor)
        if (style.display === 'none' || style.visibility === 'hidden') return false
      }
      return true
    }
    const first = (selector: string) => Array.from(dialog.querySelectorAll<HTMLElement>(selector)).find(visible)
    const initialFocus = first('input:not(:disabled):not([type="hidden"]), select:not(:disabled), textarea:not(:disabled)')
      ?? first('.setup-stage button[aria-pressed="true"]:not(:disabled)')
      ?? first('.setup-stage button:not(:disabled), .setup-step button:not(:disabled)')
      ?? first('.wizard-footer > .actions:last-child button:not(:disabled):not(.secondary)')
      ?? first('.wizard-footer > .actions:last-child button:not(:disabled)')
    const hadAutofocus = initialFocus?.hasAttribute('autofocus')
    initialFocus?.setAttribute('autofocus', '')
    if (typeof dialog.showModal === 'function') dialog.showModal()
    else dialog.setAttribute('open', '')
    if (initialFocus && !hadAutofocus) initialFocus.removeAttribute('autofocus')
    if (initialFocus) initialFocus.focus({ preventScroll: true })
    else { dialog.tabIndex = -1; dialog.focus({ preventScroll: true }) }
    return () => {
      if (dialog.open) {
        if (typeof dialog.close === 'function') dialog.close()
        else dialog.removeAttribute('open')
      }
      if (previousFocus?.isConnected) previousFocus.focus({ preventScroll: true })
    }
  }, [open])
  return ref
}

export function useHostSetup({ snapshot, pending, setPending, setNotice, applySnapshot, confirm,
  dataRecoveryBlocked, instance, onDraftStateChange, onDraftGuardChange, onSetupCompleted }: UseHostSetupOptions) {
  const [draft, setDraft] = useState<Settings | null>(null)
  const [dirty, setDirty] = useState(false)
  const [passwords, setPasswords] = useState<Record<string, string>>({})
  const [customScripts, setCustomScripts] = useState<Record<string, CustomScriptBundle>>({})
  const [customScriptsSaved, setCustomScriptsSaved] = useState<Record<string, boolean>>({})
  const [customScriptsLoading, setCustomScriptsLoading] = useState<Record<string, boolean>>({})
  const [discovery, setDiscovery] = useState<Discovery | null>(null)
  const [minecraftDiscovery, setMinecraftDiscovery] = useState<MinecraftDiscovery | null>(null)
  const [minecraftTerms, setMinecraftTerms] = useState<Record<string, boolean>>({})
  const [sourceRoots, setSourceRoots] = useState<Record<string, string>>({})
  const [showSetup, setShowSetup] = useState(false)
  const [setupStep, setSetupStep] = useState<SetupStep>('game')
  const [minecraftSetupMode, setMinecraftSetupMode] = useState<Record<string, 'existing' | 'install'>>({})
  const [showPasswords, setShowPasswords] = useState<Record<string, boolean>>({})
  const [activeProfileId, setActiveProfileId] = useState('')
  const [legacyDraft, setLegacyDraft] = useState<Profile[] | null>(null)
  const [firstSessionProfileId, setFirstSessionProfileId] = useState<string | null>(null)
  const [importReview, setImportReview] = useState<SetupImportReview | null>(null)
  const [pausedSetupProfileId, setPausedSetupProfileId] = useState<string | null>(null)
  const initialDraftSet = useRef(false)
  const dirtyRef = useRef(false)
  const customScriptEditVersionRef = useRef<Record<string, number>>({})
  const customScriptLoadRequestRef = useRef<Record<string, number>>({})
  const setupRef = useModalDialog(showSetup)

  const currentMode = snapshot?.mode
  const freshWorldsOnly = instance?.freshWorldsOnly ?? false
  // A decision belongs to the editor and process evidence that opened it.
  const confirmationRevision = useRef(0)
  const confirmationPending = useRef(false)
  const mounted = useRef(true)
  const runIdentity = snapshot?.mode === 'Host' ? JSON.stringify(snapshot.runs?.map(run =>
    [run.profileId, run.runOperationId, run.processId, run.state, run.onlinePlayers, run.playerCountTrusted])) : ''
  const savedProfileIdentity = snapshot?.mode === 'Host' ? JSON.stringify(snapshot.settings.profiles) : ''
  useEffect(() => {
    confirmationRevision.current += 1
  }, [draft, dirty, activeProfileId, pausedSetupProfileId, showSetup, setupStep, importReview, passwords, customScripts, customScriptsSaved,
    sourceRoots, minecraftTerms, pending, currentMode, dataRecoveryBlocked, freshWorldsOnly, runIdentity, savedProfileIdentity])
  useEffect(() => {
    mounted.current = true
    return () => { mounted.current = false; confirmationRevision.current += 1 }
  }, [])
  const confirmCurrent = async (options: ConfirmationOptions) => {
    if (confirmationPending.current) return false
    const revision = confirmationRevision.current
    confirmationPending.current = true
    try {
      const accepted = await confirm(options)
      return accepted && mounted.current && revision === confirmationRevision.current
    } finally { confirmationPending.current = false }
  }
  const hasMinecraftDraft = draft?.profiles.some(profile =>
    profile.kind === 'MinecraftJava' || profile.kind === 'MinecraftBedrock') ?? false
  const hostProfileCount = snapshot?.mode === 'Host' ? snapshot.settings.profiles.length : -1
  const protectedSetup = useEditorProtectedDraft(currentMode === 'Host' ? { purpose: 'settings',
    profileId: '00000000-0000-0000-0000-000000000000', key: 'host-setup', connectionId: null } : null,
  legacyDraft?.length ? serializeProtectedSetupDraft(legacyDraft, 'world', legacyDraft[0].id)
    : dirty && draft?.profiles.length ? serializeProtectedSetupDraft(draft.profiles, setupStep, activeProfileId, sourceRoots[activeProfileId] ?? '') : null)
  useEditorDirtyGuard('setup', dirty || hasSensitiveSetupDraft(passwords, customScripts, customScriptsSaved), onDraftStateChange)
  useEditorDraftGuard('setup', dirty || hasSensitiveSetupDraft(passwords, customScripts, customScriptsSaved), protectedSetup, onDraftGuardChange)

  useEffect(() => {
    if (currentMode !== 'Host' || !showSetup || !draft || !discovery) return
    const serverPath = discovery.installations.length === 1 ? discovery.installations[0].executablePath : ''
    const profiles = draft.profiles.map(profile => profile.kind === 'Valheim' && !profile.executablePath && serverPath
      ? { ...profile, executablePath: serverPath } : profile)
    if (profiles.some((profile, index) => profile !== draft.profiles[index])) {
      setDraft({ ...draft, profiles })
      dirtyRef.current = true
      setDirty(true)
    }
  }, [currentMode, showSetup, discovery, draft])

  useEffect(() => {
    if (currentMode !== 'Host' || !hasMinecraftDraft || minecraftDiscovery) return
    const controller = new AbortController()
    void getJson('/api/local/minecraft/discover', parseMinecraftDiscovery, controller.signal)
      .then(setMinecraftDiscovery)
      .catch(() => { /* Manual browsing and installation remain available. */ })
    return () => controller.abort()
  }, [currentMode, hasMinecraftDraft, minecraftDiscovery])

  useEffect(() => {
    if (currentMode !== 'Host' || !showSetup || !draft || !minecraftDiscovery || freshWorldsOnly) return
    const profiles = draft.profiles.map(profile => {
      if (profile.kind !== 'MinecraftJava' && profile.kind !== 'MinecraftBedrock') return profile
      if (profile.worldDirectory || profile.minecraft?.serverJarPath || profile.executablePath) return profile
      const found = minecraftDiscovery.installations.filter(item => item.kind === profile.kind)
      return found.length === 1 ? minecraftProfile(profile, found[0]) : profile
    })
    if (profiles.some((profile, index) => profile !== draft.profiles[index])) {
      setDraft({ ...draft, profiles })
      dirtyRef.current = true
      setDirty(true)
    }
  }, [currentMode, showSetup, draft, minecraftDiscovery, freshWorldsOnly])

  useEffect(() => {
    if (protectedSetup.status === 'saved') removeSetupDraftFrom(() => window.localStorage, setupDraftKey)
  }, [protectedSetup.status])

  const edit = (next: Settings) => {
    setDraft(next)
    dirtyRef.current = true
    setDirty(true)
  }

  const acceptSavedSettings = (settings: Settings) => {
    setDraft(settings)
    dirtyRef.current = false
    setDirty(false)
  }

  const setDraftIfClean = useCallback((settings: Settings) => {
    if (!dirtyRef.current) setDraft(settings)
  }, [])

  const syncControlPolicy = (settings: Settings) => {
    setDraft(current => current ? {
      ...current,
      companionListeningEnabled: settings.companionListeningEnabled,
      remoteControlsEnabled: settings.remoteControlsEnabled,
      autoShutdownEnabled: settings.autoShutdownEnabled,
      keepAwakeWhileHosting: settings.keepAwakeWhileHosting
    } : current)
  }

  const syncDetectedPublicIp = useCallback((address: string, settings: Settings) => {
    setDraft(current => current ? { ...current, publicGameIp: address,
      publicGameIpCheckedUtc: settings.publicGameIpCheckedUtc } : current)
  }, [])

  const synchronizeHostSnapshot = useCallback((next: HostSnapshot) => {
    if (!initialDraftSet.current) {
      initialDraftSet.current = true
      if (!dirtyRef.current) {
        const restoredProfiles = next.settings.profiles.length === 0
          ? readSetupDraftFrom(() => window.localStorage, setupDraftKey) : null
        if (restoredProfiles?.length) setLegacyDraft(restoredProfiles)
        setDraft(next.settings)
      }
    } else if (!dirtyRef.current) setDraft(next.settings)
  }, [])

  const resetForMode = (next: Snapshot) => {
    initialDraftSet.current = next.mode === 'Host'
    setDraft(next.mode === 'Host' ? next.settings : null)
    clearSetupSecrets()
    setShowSetup(false)
    setPausedSetupProfileId(null)
    dirtyRef.current = false
    setDirty(false)
  }

  const invalidateCustomScriptLoads = () => {
    for (const profileId of Object.keys(customScriptLoadRequestRef.current))
      customScriptLoadRequestRef.current[profileId] = (customScriptLoadRequestRef.current[profileId] ?? 0) + 1
  }

  const clearSetupSecrets = () => {
    invalidateCustomScriptLoads()
    setPasswords({})
    setShowPasswords({})
    setCustomScripts({})
    setCustomScriptsSaved({})
    setCustomScriptsLoading({})
    customScriptEditVersionRef.current = {}
  }

  const hasSavedRconPassword = (profile: Profile) => snapshot?.mode === 'Host' &&
    !!snapshot.templateRconConfigured?.[profile.id] && savedRconBindingMatches(profile, snapshot.settings.profiles.find(saved => saved.id === profile.id))

  const saveSetup = async (startAfterSave = false) => {
    if (!draft) return
    const profile = draft.profiles.find(item => item.id === activeProfileId) ?? draft.profiles[0]
    if (!profile) return
    const unmet = getSetupIssues(profile,
      snapshot?.mode === 'Host' && !!snapshot.passwordConfigured[profile.id], passwords[profile.id] ?? '',
      customScripts[profile.id], !!customScriptsSaved[profile.id])
      .map(message => ({ id: profile.id, message }))
    if (unmet.length) {
      setActiveProfileId(unmet[0].id)
      setSetupStep('review')
      setNotice({ good: false, text: unmet[0].message })
      return
    }
    const password = passwords[profile.id] ?? ''
    if (profile.kind === 'Valheim' && password && !isValidGamePassword(password)) {
      setNotice({ good: false, text: 'Use a server password of 5 to 64 characters without control characters.' })
      return
    }
    const executable = profile.kind === 'Custom' ? profile.customExecutable : null
    const usesRcon = executable?.template.commandTransport === 'Rcon'
    if (startAfterSave && usesRcon && !password && !hasSavedRconPassword(profile)) {
      setNotice({ good: false, text: 'Enter the RCON password in Server app before starting.' })
      return
    }
    setPending('save')
    setNotice(null)
    try {
      let result: ActionResult | null = null
      if (dirty) {
        const settings = executable ? { ...draft, profiles: draft.profiles.map(item => item.id === profile.id
          ? { ...item, customExecutable: { ...executable, workingDirectory: executable.workingDirectory.trim() || item.worldDirectory.trim() } }
          : item) } : draft
        result = await changeAction('/api/local/settings', 'PUT', settings)
        applySnapshot(result.snapshot)
        if (!result.ok) { setNotice({ good: false, text: result.message }); return }
        acceptSavedSettings(result.snapshot.settings)
      }
      if (profile.kind === 'Valheim' && password) {
        result = await changeAction(`/api/local/profiles/${profile.id}/password`, 'POST', { password })
        applySnapshot(result.snapshot)
        if (!result.ok) { setNotice({ good: false, text: result.message }); return }
        setPasswords(current => ({ ...current, [profile.id]: '' }))
      }
      if (profile.kind === 'Custom' && !executable && !customScriptsSaved[profile.id]) {
        const scripts = customScripts[profile.id] ?? { start: '', status: '', stop: '' }
        result = await changeAction(`/api/local/profiles/${profile.id}/custom-scripts`, 'PUT', scripts)
        applySnapshot(result.snapshot)
        if (!result.ok) { setNotice({ good: false, text: result.message }); return }
        setCustomScriptsSaved(current => ({ ...current, [profile.id]: true }))
      }
      if (usesRcon && password) {
        const stored = await changeJson(`/api/local/profiles/${profile.id}/template-rcon-password`, 'PUT', parseBasicResult, { password })
        if (!stored.ok) { setNotice({ good: false, text: stored.message }); return }
        setPasswords(current => ({ ...current, [profile.id]: '' }))
      }
      const passwordWasConfigured = snapshot?.mode === 'Host' && snapshot.passwordConfigured[profile.id]
      const needsPassword = profile.kind === 'Valheim' && !password && !passwordWasConfigured
      if (startAfterSave && !needsPassword) {
        if (dataRecoveryBlocked) {
          setNotice({ good: false, text: 'Resolve the local data recovery warning before starting a server.' })
          return
        }
        const started = await changeAction(`/api/local/profiles/${profile.id}/start`, 'POST')
        applySnapshot(started.snapshot)
        setNotice({ good: started.ok, text: started.message })
        if (!started.ok) return
      } else setNotice({ good: true, text: needsPassword ? 'Add a game password before starting.' : 'Server setup saved.' })
      if (!needsPassword) {
        await protectedSetup.clear()
        removeSetupDraftFrom(() => window.localStorage, setupDraftKey)
        setLegacyDraft(null)
        clearSetupSecrets()
        setShowSetup(false)
        setPausedSetupProfileId(null)
        if (hostProfileCount === 0) setFirstSessionProfileId(profile.id)
        onSetupCompleted?.(profile.id, startAfterSave)
        window.scrollTo({ top: 0, behavior: 'smooth' })
      }
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const updateProfile = (id: string, patch: Partial<Profile>) => {
    if (!draft) return
    setDraft(current => current ? { ...current, profiles: current.profiles.map(profile => profile.id === id ? { ...profile, ...patch } : profile) } : current)
    dirtyRef.current = true
    setDirty(true)
  }

  const editCustomScripts = (id: string, patch: Partial<CustomScriptBundle>) => {
    customScriptEditVersionRef.current[id] = (customScriptEditVersionRef.current[id] ?? 0) + 1
    setCustomScripts(current => {
      const existing = current[id] ?? { start: '', status: '', stop: '' }
      return { ...current, [id]: { ...existing, ...patch } }
    })
    setCustomScriptsSaved(current => ({ ...current, [id]: false }))
  }

  const updateCustomPort = (profile: Profile, index: number, patch: Partial<CustomPort>) => {
    const custom = profile.custom ?? { gameName: 'Custom game', primaryProtocol: 'UDP' as const, shareJoinAddress: true, additionalPorts: [] }
    updateProfile(profile.id, { custom: { ...custom, additionalPorts: custom.additionalPorts.map((port, portIndex) =>
      portIndex === index ? { ...port, ...patch } : port) } })
  }

  const addCustomPort = (profile: Profile) => {
    const custom = profile.custom ?? { gameName: 'Custom game', primaryProtocol: 'UDP' as const, shareJoinAddress: true, additionalPorts: [] }
    updateProfile(profile.id, { custom: { ...custom, additionalPorts: [...custom.additionalPorts,
      { protocol: 'UDP', port: Math.min(65535, profile.gamePort + custom.additionalPorts.length + 1), label: 'Additional', family: 'Any' }] } })
  }

  const removeCustomPort = (profile: Profile, index: number) => {
    const custom = profile.custom
    if (!custom) return
    updateProfile(profile.id, { custom: { ...custom, additionalPorts: custom.additionalPorts.filter((_, portIndex) => portIndex !== index) } })
  }

  const loadCustomScripts = async (profileId: string) => {
    const request = (customScriptLoadRequestRef.current[profileId] ?? 0) + 1
    const editVersion = customScriptEditVersionRef.current[profileId] ?? 0
    customScriptLoadRequestRef.current[profileId] = request
    setCustomScriptsLoading(current => ({ ...current, [profileId]: true }))
    try {
      const result = await changeJson(`/api/local/profiles/${profileId}/custom-scripts/reveal`, 'POST', parseCustomScriptResult)
      if (!result.ok) { setNotice({ good: false, text: result.message }); return }
      if (customScriptLoadRequestRef.current[profileId] !== request ||
          (customScriptEditVersionRef.current[profileId] ?? 0) !== editVersion) return
      setCustomScripts(current => ({ ...current, [profileId]: result.scripts }))
      setCustomScriptsSaved(current => ({ ...current, [profileId]: result.code === 'CustomScriptsLoaded' }))
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally {
      if (customScriptLoadRequestRef.current[profileId] === request)
        setCustomScriptsLoading(current => ({ ...current, [profileId]: false }))
    }
  }

  const browseCustomDirectory = async (profile: Profile, target: 'save' | 'working' = 'save') => {
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/custom/browse-working-directory', 'POST', parseBrowseResult)
      if (result.ok && result.path) updateProfile(profile.id, target === 'working' && profile.customExecutable
        ? { customExecutable: { ...profile.customExecutable, workingDirectory: result.path } }
        : { worldDirectory: result.path })
      if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const browseCustomExecutable = async (profile: Profile) => {
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/server-templates/browse-executable', 'POST', parseBrowseResult)
      if (result.ok && result.path) updateProfile(profile.id, { executablePath: result.path })
      if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const changeCustomMode = (profile: Profile, mode: 'executable' | 'scripts') => {
    if (profile.kind !== 'Custom' || freshWorldsOnly) return
    const useExecutable = mode === 'executable'
    if (!!profile.customExecutable === useExecutable) return
    const options = useExecutable ? newServerTemplate(profile.id, profile.gamePort) : null
    if (options) options.template.name = profile.custom?.gameName ?? ''
    setPasswords(current => ({ ...current, [profile.id]: '' }))
    updateProfile(profile.id, { customExecutable: options, executablePath: '' })
  }

  const importServerTemplate = async (profile: Profile) => {
    if (!profile.customExecutable || freshWorldsOnly) return
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/server-templates/import', 'POST', parseServerTemplateResult)
      if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
      if (!result.ok || !result.template) return
      const template = result.template
      updateProfile(profile.id, { ...updateExecutableTemplate(profile, template),
        customExecutable: { ...profile.customExecutable, template, managementPort: template.defaultManagementPort },
        gamePort: template.defaultGamePort })
      setPasswords(current => ({ ...current, [profile.id]: '' }))
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const exportServerTemplate = async (profile: Profile) => {
    if (!profile.customExecutable || freshWorldsOnly) return
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/server-templates/export', 'POST', parseBasicResult,
        { template: portableTemplate(profile.customExecutable.template) })
      if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const browseFactorio = async (profile: Profile, target: 'executable' | 'save') => {
    setPending(profile.id)
    try {
      if (target === 'save') {
        const result = await changeJson('/api/local/factorio/preview-save', 'POST', parseSetupImportPreview, { profileId: profile.id })
        if (result.preview && (result.preview.profileId !== profile.id || result.preview.kind !== 'Factorio')) throw new Error('The selected save does not match this server.')
        if (result.ok && result.preview) setImportReview(result.preview)
        if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
      } else {
        const result = await changeJson('/api/local/factorio/browse-executable', 'POST', parseBrowseResult)
        if (result.ok && result.path) updateProfile(profile.id, { executablePath: result.path })
        if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
      }
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const browseTerraria = async (profile: Profile, target: 'executable' | 'world') => {
    setPending(profile.id)
    try {
      if (target === 'world') {
        const result = await changeJson('/api/local/terraria/preview-world', 'POST', parseSetupImportPreview, { profileId: profile.id })
        if (result.preview && (result.preview.profileId !== profile.id || result.preview.kind !== 'Terraria')) throw new Error('The selected world does not match this server.')
        if (result.ok && result.preview) setImportReview(result.preview)
        if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
      } else {
        const result = await changeJson('/api/local/terraria/browse-executable', 'POST', parseBrowseResult)
        if (result.ok && result.path) updateProfile(profile.id, { executablePath: result.path })
        if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
      }
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const applyMinecraftInstallation = (profile: Profile, item: MinecraftInstallation, announce = true) => {
    setDraft(current => current ? { ...current, profiles: current.profiles.map(saved =>
      saved.id === profile.id ? minecraftProfile(saved, item) : saved) } : current)
    dirtyRef.current = true
    setDirty(true)
    if (announce) setNotice({ good: true, text: `${item.kind === 'MinecraftJava' ? 'Java' : 'Bedrock'} server selected. Continue to review.` })
  }

  const scanMinecraft = async (folder?: string) => {
    try {
      const path = '/api/local/minecraft/discover' + (folder ? `?folder=${encodeURIComponent(folder)}` : '')
      setMinecraftDiscovery(await getJson(path, parseMinecraftDiscovery))
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
  }

  const installMinecraft = async (profile: Profile) => {
    setPending('install-minecraft')
    setNotice(null)
    try {
      const result = await changeJson('/api/local/minecraft/install', 'POST', parseMinecraftInstallResult, {
        kind: profile.kind, worldName: profile.worldId.trim() || 'world', gamePort: profile.gamePort,
        acceptedTerms: !!minecraftTerms[profile.id]
      })
      setNotice({ good: result.ok, text: result.message })
      if (result.ok && result.installation) {
        applyMinecraftInstallation(profile, result.installation, false)
        setMinecraftTerms(current => ({ ...current, [profile.id]: false }))
        void scanMinecraft(result.installation.serverDirectory)
      }
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const changeGameKind = (profile: Profile, kind: Profile['kind']) => {
    if (profile.kind === kind || snapshot?.mode !== 'Host') return
    setImportReview(null)
    if (freshWorldsOnly && (kind === 'Custom' || kind === 'Factorio' || kind === 'Terraria')) {
      setNotice({ good: false, text: kind === 'Custom'
        ? 'Custom games are unavailable in fresh-world-only staging.'
        : 'This preview needs an existing save, so it is unavailable in fresh-world-only staging.' })
      return
    }
    setPasswords(current => ({ ...current, [profile.id]: '' }))
    setShowPasswords(current => ({ ...current, [profile.id]: false }))
    setMinecraftTerms(current => ({ ...current, [profile.id]: false }))
    setMinecraftSetupMode(current => ({ ...current, [profile.id]: freshWorldsOnly ? 'install' : 'existing' }))
    customScriptLoadRequestRef.current[profile.id] = (customScriptLoadRequestRef.current[profile.id] ?? 0) + 1
    if (kind === 'Custom') {
      setCustomScripts(current => ({ ...current, [profile.id]: current[profile.id] ?? { start: '', status: '', stop: '' } }))
      setCustomScriptsSaved(current => ({ ...current, [profile.id]: false }))
    } else {
      setCustomScripts(current => { const next = { ...current }; delete next[profile.id]; return next })
      setCustomScriptsSaved(current => { const next = { ...current }; delete next[profile.id]; return next })
      setCustomScriptsLoading(current => { const next = { ...current }; delete next[profile.id]; return next })
    }
    const gamePort = kind === 'Valheim' ? (instance?.valheimPort ?? 2456)
      : kind === 'MinecraftJava' ? (instance?.minecraftJavaPort ?? 25565)
        : kind === 'MinecraftBedrock' ? (instance?.minecraftBedrockPort ?? 19132)
          : kind === 'Factorio' ? 34197 : kind === 'Terraria' ? 7777 : (instance?.valheimPort ?? 2456)
    updateProfile(profile.id, { kind, name: '', serverName: '', crossplay: false, publicListing: false,
      worldId: '', worldSource: kind === 'Valheim' ? 'New' : 'Existing',
      worldDirectory: kind === 'Valheim' ? `${snapshot.managedWorldsRoot}\\${profile.id.replaceAll('-', '')}` : '',
      gamePort, executablePath: '', minecraft: kind === 'MinecraftJava' ? { serverJarPath: '' } : null,
      factorio: kind === 'Factorio' ? { rconPort: 27015 } : null,
      custom: kind === 'Custom' ? { gameName: '', primaryProtocol: 'UDP', shareJoinAddress: true, additionalPorts: [] } : null,
      customExecutable: kind === 'Custom' ? newServerTemplate(profile.id, gamePort) : null,
      crashRecovery: { enabled: false }, backups: { enabled: false, retentionCount: 5, minimumFreeSpaceMb: 1024 },
      maintenance: { enabled: false, message: '' } })
  }

  const addProfile = () => {
    if (!draft || snapshot?.mode !== 'Host') return
    if (pausedSetupProfileId) { continueSetup(); setNotice({ good: false, text: 'Resume or discard this unfinished setup before adding another server.' }); return }
    setNotice(null)
    const id = crypto.randomUUID()
    edit({ ...draft, profiles: [...draft.profiles, { id, kind: 'Valheim', name: '', serverName: '', crossplay: false,
      publicListing: false, worldId: '', worldSource: 'New',
      worldDirectory: `${snapshot.managedWorldsRoot}\\${id.replaceAll('-', '')}`,
      gamePort: instance?.valheimPort ?? 2456, executablePath: '', custom: null,
      crashRecovery: { enabled: false }, backups: { enabled: false, retentionCount: 5, minimumFreeSpaceMb: 1024 },
      maintenance: { enabled: false, message: '' } }] })
    setActiveProfileId(id)
    setSetupStep('game')
    setMinecraftSetupMode(current => ({ ...current, [id]: freshWorldsOnly ? 'install' : 'existing' }))
    setShowSetup(true)
    if (!discovery) void scanValheim()
  }

  const reuseProfile = (sourceId: string) => {
    if (!draft || snapshot?.mode !== 'Host') return
    const source = snapshot.settings.profiles.find(profile => profile.id === sourceId)
    if (!source || (freshWorldsOnly && ['Custom', 'Factorio', 'Terraria'].includes(source.kind))) return
    const active = draft.profiles.find(profile => profile.id === activeProfileId)
    const replacing = active && !snapshot.settings.profiles.some(profile => profile.id === active.id)
    const id = replacing ? active.id : crypto.randomUUID()
    const profile = setupTemplate(source, id, snapshot.managedWorldsRoot, draft.profiles)
    edit({ ...draft, profiles: replacing ? draft.profiles.map(current => current.id === id ? profile : current) : [...draft.profiles, profile] })
    clearSetupSecrets()
    setActiveProfileId(id)
    setSetupStep('world')
    setMinecraftSetupMode(current => ({ ...current, [id]: 'install' }))
    setShowSetup(true)
    setNotice({ good: true, text: 'Settings copied with suggested ports. Choose a world and enter passwords and custom scripts separately.' })
  }

  const recoverSetupDraft = () => {
    try {
      const text = protectedSetup.recovered ?? (legacyDraft?.length ? serializeProtectedSetupDraft(legacyDraft, 'world', legacyDraft[0].id) :
        pausedSetupProfileId && draft ? serializeProtectedSetupDraft(draft.profiles, setupStep, pausedSetupProfileId, sourceRoots[pausedSetupProfileId] ?? '') : null)
      if (!text || snapshot?.mode !== 'Host') return
      const recovered = parseProtectedSetupDraft(text)
      const selected = recovered.profiles[0]
      const profiles = snapshot.settings.profiles.some(profile => profile.id === selected.id)
        ? snapshot.settings.profiles.map(profile => profile.id === selected.id ? selected : profile)
        : [...snapshot.settings.profiles, selected]
      edit({ ...snapshot.settings, profiles })
      setActiveProfileId(recovered.activeProfileId)
      setSetupStep(recovered.step)
      setSourceRoots(current => ({ ...current, [selected.id]: recovered.sourceRoot }))
      setLegacyDraft(null)
      setPausedSetupProfileId(null)
      protectedSetup.acceptRecovery()
      setShowSetup(true)
      setNotice({ good: true, text: 'Draft restored. Enter passwords and unsaved custom scripts again. Review and accept any game terms yourself.' })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
  }

  const discardSetupDraft = async () => {
    if (!(await protectedSetup.clear({ keepCurrent: pausedSetupProfileId === null }))) return false
    setLegacyDraft(null)
    if (pausedSetupProfileId && snapshot?.mode === 'Host') {
      acceptSavedSettings(snapshot.settings)
      clearSetupSecrets()
      setActiveProfileId(snapshot.settings.profiles[0]?.id ?? '')
      setPausedSetupProfileId(null)
    }
    removeSetupDraftFrom(() => window.localStorage, setupDraftKey)
    return true
  }

  const removeProfile = async (profile: Profile) => {
    if (!draft || !(await confirmCurrent({ title: 'Remove server?',
      description: `Remove ${profile.name || profile.serverName || 'this server'} from TogetherServer? Its world files are left in place.`,
      confirmLabel: 'Remove server', destructive: true }))) return
    setPending('remove-profile')
    try {
      const profiles = draft.profiles.filter(item => item.id !== profile.id)
      const result = await changeAction('/api/local/settings', 'PUT', { ...draft, profiles,
        companionListeningEnabled: profiles.length > 0 && draft.companionListeningEnabled,
        remoteControlsEnabled: profiles.length > 0 && draft.remoteControlsEnabled })
      const reconciled = reconcileProfileRemoval(draft, result)
      applySnapshot(result.snapshot)
      if (!reconciled.committed) {
        setNotice({ good: false, text: result.message })
        return
      }
      acceptSavedSettings(reconciled.settings)
      await protectedSetup.clear()
      clearSetupSecrets()
      setShowSetup(false)
      setNotice({ good: true, text: 'Server removed from TogetherServer. Its world files were left in place.' })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const cancelSetup = async () => {
    if (snapshot?.mode !== 'Host' || pending) return
    if ((dirty || hasSensitiveSetupDraft(passwords, customScripts, customScriptsSaved)) &&
        !(await confirmCurrent({ title: 'Discard setup changes?',
          description: 'Discard these setup changes, including any entered password or unsaved custom scripts?',
          confirmLabel: 'Discard changes', destructive: true }))) return
    const cleared = await discardSetupDraft()
    acceptSavedSettings(snapshot.settings)
    setActiveProfileId(snapshot.settings.profiles[0]?.id ?? '')
    clearSetupSecrets()
    setMinecraftTerms({})
    setSourceRoots({})
    removeSetupDraftFrom(() => window.localStorage, setupDraftKey)
    setShowSetup(false)
    setPausedSetupProfileId(null)
    setNotice(cleared ? null : { good: false, text: 'Local setup changes were discarded. The protected draft could not be cleared; review it if it appears again.' })
  }

  const finishSetupLater = async () => {
    if (pending) return
    if (hasSensitiveSetupDraft(passwords, customScripts, customScriptsSaved) &&
        !(await confirmCurrent({ title: 'Finish setup later?',
          description: 'Finish later clears the entered game password and unsaved custom scripts from this window. Continue?',
          confirmLabel: 'Finish later' }))) return
    if (dirty && !(await protectedSetup.persistNow())) { setNotice({ good: false, text: 'The draft could not be kept. Keep setup open or review the recovered draft before finishing later.' }); return }
    clearSetupSecrets()
    setPausedSetupProfileId(dirty ? activeProfileId : null)
    setShowSetup(false)
    setNotice({ good: true, text: 'Setup saved for later on this PC. Enter passwords and unsaved custom scripts again when you continue.' })
  }

  const openSetup = (id: string) => {
    if (pausedSetupProfileId && pausedSetupProfileId !== id) { setNotice({ good: false, text: 'Resume or discard the unfinished setup before editing another server.' }); return }
    setNotice(null)
    setActiveProfileId(id)
    if (pausedSetupProfileId !== id) setSetupStep('review')
    setPausedSetupProfileId(null)
    setShowSetup(true)
    if (snapshot?.mode === 'Host' && snapshot.settings.profiles.some(profile => profile.id === id && profile.kind === 'Custom' && !profile.customExecutable))
      void loadCustomScripts(id)
  }

  const continueSetup = () => {
    const selected = draft?.profiles.find(profile => profile.id === (pausedSetupProfileId ?? activeProfileId)) ?? draft?.profiles[0]
    if (!selected) return
    setActiveProfileId(selected.id)
    setPausedSetupProfileId(null)
    setShowSetup(true)
  }

  const scanValheim = async () => {
    setPending('scan')
    try {
      setDiscovery(await getJson('/api/local/valheim/discover', parseDiscovery))
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const copyValheimWorld = async (profile: Profile, sourceSaveRoot: string, worldId: string, sourceFolder = 'worlds_local') => {
    if (sourceFolder === 'worlds' && !(await confirmCurrent({ title: 'Copy cached world?',
      description: 'Close Valheim and wait for Steam Cloud to finish syncing before copying this cached world folder. Continue?',
      confirmLabel: 'Copy world' }))) return false
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/valheim/import', 'POST', parseImportResult, {
        profileId: profile.id, sourceSaveRoot, worldId, sourceFolder
      })
      setNotice({ good: result.ok, text: `${result.message}${result.ok ? ' Save the server next.' : ''}` })
      if (result.ok && result.worldDirectory) updateProfile(profile.id, {
        name: profile.name || worldId, serverName: profile.serverName || worldId,
        worldId, worldSource: 'Existing', worldDirectory: result.worldDirectory
      })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
    return true
  }

  const importWorld = (profile: Profile, sourceSaveRoot: string, worldId: string, sourceFolder = 'worlds_local',
    facts?: { sourceFiles?: SetupSourceFile[] | null; totalBytes?: number | null; modifiedUtc?: string | null }) => {
    if (pending || freshWorldsOnly || profile.kind !== 'Valheim') return
    const known = discovery?.worlds.find(world => world.name === worldId && world.saveRoot === sourceSaveRoot && world.sourceFolder === sourceFolder) as
      (Discovery['worlds'][number] & { sourceFiles?: SetupSourceFile[] | null; totalBytes?: number | null; modifiedUtc?: string | null }) | undefined
    setImportReview({ profileId: profile.id, kind: 'Valheim', worldId, sourceSaveRoot, sourceFolder,
      format: known?.format, sourceFiles: facts?.sourceFiles ?? known?.sourceFiles ?? null,
      totalBytes: facts?.totalBytes ?? known?.totalBytes ?? null, modifiedUtc: facts?.modifiedUtc ?? known?.modifiedUtc ?? null })
  }

  const confirmImport = async () => {
    if (!importReview || pending || freshWorldsOnly) return
    const profile = draft?.profiles.find(item => item.id === importReview.profileId)
    if (!profile || profile.kind !== importReview.kind) { setImportReview(null); return }
    if (importReview.kind === 'Valheim') {
      if (!importReview.sourceSaveRoot) return
      if (!(await copyValheimWorld(profile, importReview.sourceSaveRoot, importReview.worldId, importReview.sourceFolder))) return
      setImportReview(null)
      setSourceRoots(current => ({ ...current, [profile.id]: importReview.sourceSaveRoot! }))
      return
    }
    if (!importReview.selectionId || !importReview.expiresUtc || Date.parse(importReview.expiresUtc) <= Date.now()) {
      setNotice({ good: false, text: 'This source selection expired. Browse again before copying.' }); return
    }
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/setup/import-confirm', 'POST', importReview.kind === 'Factorio' ? parseFactorioImportResult : parseTerrariaImportResult,
        { selectionId: importReview.selectionId, profileId: profile.id, kind: importReview.kind })
      setNotice({ good: result.ok, text: result.message })
      if (result.ok && result.worldId && result.worldDirectory) {
        updateProfile(profile.id, { worldId: result.worldId, worldDirectory: result.worldDirectory })
        setImportReview(null)
      }
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const browseServer = async (profile: Profile) => {
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/valheim/browse-server', 'POST', parseServerBrowseResult)
      if (result.ok && result.executablePath) updateProfile(profile.id, { executablePath: result.executablePath })
      if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const browseMinecraft = async (profile: Profile, target: 'folder' | 'executable' | 'jar') => {
    setPending(profile.id)
    try {
      const result = await changeJson('/api/local/minecraft/browse', 'POST', parseMinecraftBrowseResult, { kind: profile.kind, target })
      if (result.ok && result.path) {
        if (target === 'folder') { updateProfile(profile.id, { worldDirectory: result.path }); void scanMinecraft(result.path) }
        if (target === 'executable') updateProfile(profile.id, { executablePath: result.path,
          worldDirectory: profile.kind === 'MinecraftBedrock' && !profile.worldDirectory
            ? result.path.slice(0, result.path.lastIndexOf('\\')) : profile.worldDirectory })
        if (target === 'jar') updateProfile(profile.id, { minecraft: { serverJarPath: result.path },
          worldDirectory: profile.worldDirectory || result.path.slice(0, result.path.lastIndexOf('\\')) })
        if (target === 'jar') void scanMinecraft(result.path.slice(0, result.path.lastIndexOf('\\')))
      }
      if (result.code !== 'Canceled') setNotice({ good: result.ok, text: result.message })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const browseWorld = async (profile: Profile, folder = false) => {
    setPending(profile.id)
    try {
      const result = await changeJson(folder ? '/api/local/valheim/browse-world-folder' : '/api/local/valheim/browse-world',
        'POST', parseWorldBrowseResult)
      if (result.ok && result.sourceSaveRoot && result.worldId) {
        if (result.sourceFolder === 'worlds_local')
          setSourceRoots(current => ({ ...current, [profile.id]: result.sourceSaveRoot! }))
        // Native selection prepares a review; copying happens only after Confirm copy.
        importWorld(profile, result.sourceSaveRoot, result.worldId, result.sourceFolder, result as typeof result & {
          sourceFiles?: SetupSourceFile[] | null; totalBytes?: number | null; modifiedUtc?: string | null })
      } else if (result.code !== 'Canceled') setNotice({ good: false, text: result.message })
    } catch (error) { setNotice({ good: false, text: errorMessage(error) }) }
    finally { setPending('') }
  }

  const editedProfile = draft?.profiles.find(profile => profile.id === activeProfileId) ?? draft?.profiles[0]
  const setupIssues = editedProfile ? getSetupIssues(editedProfile,
    snapshot?.mode === 'Host' && !!snapshot.passwordConfigured[editedProfile.id], passwords[editedProfile.id] ?? '',
    customScripts[editedProfile.id], !!customScriptsSaved[editedProfile.id]) : []
  const stepIssues = editedProfile ? getStepIssues(setupStep, editedProfile,
    snapshot?.mode === 'Host' && !!snapshot.passwordConfigured[editedProfile.id], passwords[editedProfile.id] ?? '',
    customScripts[editedProfile.id], !!customScriptsSaved[editedProfile.id]) : []
  const customScriptsChanged = !!editedProfile && editedProfile.kind === 'Custom' && !editedProfile.customExecutable && !customScriptsSaved[editedProfile.id] &&
    !!customScripts[editedProfile.id] && Object.values(customScripts[editedProfile.id]).some(value => value.trim().length > 0)
  const templateRconConfigured = !!editedProfile && hasSavedRconPassword(editedProfile)
  const rconStartBlocked = editedProfile?.customExecutable?.template.commandTransport === 'Rcon' &&
    !templateRconConfigured && !passwords[editedProfile.id]

  return {
    draft,
    dirty,
    passwords,
    customScripts,
    customScriptsSaved,
    customScriptsLoading,
    discovery,
    minecraftDiscovery,
    minecraftTerms,
    sourceRoots,
    showSetup,
    setupStep,
    minecraftSetupMode,
    showPasswords,
    editedProfile,
    setupIssues,
    stepIssues,
    customScriptsChanged,
    templateRconConfigured,
    rconStartBlocked,
    setupRef,
    sensitiveDraft: hasSensitiveSetupDraft(passwords, customScripts, customScriptsSaved),
    edit,
    acceptSavedSettings,
    setDraftIfClean,
    syncControlPolicy,
    syncDetectedPublicIp,
    synchronizeHostSnapshot,
    resetForMode,
    saveSetup,
    updateProfile,
    editCustomScripts,
    updateCustomPort,
    addCustomPort,
    removeCustomPort,
    browseCustomDirectory,
    browseCustomExecutable,
    changeCustomMode,
    importServerTemplate,
    exportServerTemplate,
    browseFactorio,
    browseTerraria,
    applyMinecraftInstallation,
    scanMinecraft,
    installMinecraft,
    changeGameKind,
    addProfile,
    reuseProfile,
    removeProfile,
    cancelSetup,
    finishSetupLater,
    openSetup,
    continueSetup,
    scanValheim,
    importWorld,
    browseServer,
    browseMinecraft,
    browseWorld,
    importReview,
    confirmImport,
    cancelImport: () => setImportReview(null),
    setSetupStep,
    setupDraftRecovery: { recovered: protectedSetup.recovered ?? (legacyDraft?.length ? serializeProtectedSetupDraft(legacyDraft, 'world', legacyDraft[0].id) :
      pausedSetupProfileId && draft ? serializeProtectedSetupDraft(draft.profiles, setupStep, pausedSetupProfileId, sourceRoots[pausedSetupProfileId] ?? '') : null), message: protectedSetup.message },
    recoverSetupDraft,
    discardSetupDraft,
    firstSessionProfileId,
    pausedSetupProfileId,
    dismissFirstSessionGuide: () => setFirstSessionProfileId(null),
    setSourceRoot: (profileId: string, value: string) => {
      setSourceRoots(current => ({ ...current, [profileId]: value }))
      dirtyRef.current = true
      setDirty(true)
    },
    setPassword: (profileId: string, value: string) => setPasswords(current => ({ ...current, [profileId]: value })),
    setShowPassword: (profileId: string, value: boolean) => setShowPasswords(current => ({ ...current, [profileId]: value })),
    setMinecraftSetupModeFor: (profileId: string, mode: 'existing' | 'install') =>
      setMinecraftSetupMode(current => ({ ...current, [profileId]: mode })),
    setMinecraftTermsFor: (profileId: string, accepted: boolean) =>
      setMinecraftTerms(current => ({ ...current, [profileId]: accepted }))
  }
}
