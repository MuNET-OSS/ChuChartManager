import { apiClient } from '@/api'
import axios from 'axios'

export interface ModStatus {
  installed: boolean
  version: string
  buildId: string
  amdaemonInstalled: boolean
  amdaemonVersion: string
  amdaemonBuildId: string
  dllConsistent: boolean
  hasConfigMeta: boolean
}

export interface LocalizedText {
  zh: string
  en: string
}

export interface MetaCondition {
  path: string
  equals: unknown
}

export interface MetaOption {
  value: string
  label: LocalizedText
}

export interface MetaEntry {
  key: string
  type: 'string' | 'bool' | 'int' | 'vk' | 'string_array' | 'enum' | 'aime_mode' | 'controller_mode'
  optional?: boolean
  alwaysEmit?: boolean
  default: unknown
  initialValue?: unknown
  example?: unknown
  enableDefault?: unknown
  min?: number
  max?: number
  widget?: string
  unit?: LocalizedText
  validation?: string
  derivedRule?: string
  requiredWhen?: MetaCondition
  enabledWhen?: MetaCondition
  comment?: string
  commentBefore?: string
  label?: LocalizedText
  description?: LocalizedText
  placeholder?: LocalizedText
  options?: MetaOption[]
}

export interface MetaSection {
  id: string
  comment: string
  subtable: boolean
  entries: MetaEntry[]
}

export interface MetaCard {
  title?: LocalizedText
  collapsible?: boolean
  section?: string
  fields?: string[]
}

export interface MetaPage {
  id: string
  label: LocalizedText
  cards: MetaCard[]
}

export interface AppleChuSchema {
  schemaVersion: number
  configVersion: number
  exampleKeychip: string
  header: string
  sections: MetaSection[]
  pages: MetaPage[]
}

export interface ConfigDiagnostic {
  level: 'warning' | 'error'
  message: string
  field?: string | null
}

export interface AppleChuConfigState {
  values: Record<string, unknown>
  explicit: string[]
  derived: Record<string, unknown>
  diagnostics: ConfigDiagnostic[]
  valid: boolean
  migratedFromV1: boolean
  migratedFromSegatools: boolean
  createdNew: boolean
  effectiveAimedb: string
  effectiveAimePath: string
}

export interface AppleChuConfigPayload {
  state: AppleChuConfigState
  aimeCard: string
}

export interface AppleChuSaveResponse {
  state: AppleChuConfigState
  aimeCard: string
  backupPath?: string | null
  segatoolsBackupDir?: string | null
}

export interface ComPortInfo {
  port: number
  name?: string | null
  label: string
}

export interface MonitorInfo {
  index: number
  label: string
}

export interface AppleChuEnvironment {
  comPorts: ComPortInfo[]
  monitors: MonitorInfo[]
  localDlls: string[]
}

export interface VersionInfo {
  latest: string
  installed: string
  downloadUrl: string
}

export interface LatestVersions {
  applechu: VersionInfo
  amdaemon: VersionInfo
  ci?: {
    version: string
    commit: string
    createdAt: string
  }
}

export type AppleChuChannel = 'release' | 'ci'

export async function getModStatus(): Promise<ModStatus> {
  const { data } = await apiClient.get('/api/mod/status')
  return data
}

export async function getLatestVersions(): Promise<LatestVersions | null> {
  try {
    const { data } = await apiClient.get('/api/mod/latest-versions')
    return data
  } catch {
    return null
  }
}

function isNotFoundOrUnsupported(error: unknown): boolean {
  return axios.isAxiosError(error) && (error.response?.status === 404 || error.response?.status === 422)
}

export async function getAppleChuSchema(): Promise<AppleChuSchema | null> {
  try {
    const { data } = await apiClient.get<AppleChuSchema>('/api/mod/applechu/schema')
    return data
  } catch (error) {
    if (isNotFoundOrUnsupported(error)) return null
    throw error
  }
}

export async function getAppleChuConfig(): Promise<AppleChuConfigPayload | null> {
  try {
    const { data } = await apiClient.get<AppleChuConfigPayload>('/api/mod/applechu/config')
    return data
  } catch (error) {
    if (isNotFoundOrUnsupported(error)) return null
    throw error
  }
}

export async function validateAppleChuConfig(values: Record<string, unknown>): Promise<AppleChuConfigState> {
  const { data } = await apiClient.post<AppleChuConfigState>('/api/mod/applechu/validate', { values })
  return data
}

export async function saveAppleChuConfig(
  values: Record<string, unknown>,
  aimeCard: string,
  aimeCardDirty: boolean,
): Promise<AppleChuSaveResponse> {
  const { data } = await apiClient.put<AppleChuSaveResponse>('/api/mod/applechu/config', {
    values,
    aimeCard,
    aimeCardDirty,
  })
  return data
}

export async function getAppleChuEnvironment(): Promise<AppleChuEnvironment> {
  const { data } = await apiClient.get<AppleChuEnvironment>('/api/mod/applechu/environment')
  return data
}

export async function generateRandomAimeCard(): Promise<string> {
  const { data } = await apiClient.post<{ card: string }>('/api/mod/applechu/random-aime-card')
  return data.card
}

export async function installAppleChu(channel: AppleChuChannel): Promise<void> {
  await apiClient.post('/api/mod/install-applechu', { channel })
}
