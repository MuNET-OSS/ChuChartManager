<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { addToast, Button, DropMenu } from '@munet/ui'
import { debounce } from 'lodash-es'
import { ensureBackendUrl } from '@/api'
import {
  getAppleChuConfig,
  getAppleChuEnvironment,
  getAppleChuSchema,
  getLatestVersions,
  getModStatus,
  installAppleChu,
  saveAppleChuConfig,
  validateAppleChuConfig,
} from '@/client/mod'
import type {
  AppleChuChannel,
  AppleChuConfigState,
  AppleChuEnvironment,
  AppleChuSchema,
  LatestVersions,
  ModStatus,
} from '@/client/mod'
import ModConfigurator from './ModManager/ModConfigurator.vue'

const { t } = useI18n()
const loading = ref(true)
const saving = ref(false)
const installing = ref(false)
const error = ref('')
const status = ref<ModStatus | null>(null)
const versions = ref<LatestVersions | null>(null)
const schema = ref<AppleChuSchema | null>(null)
const configState = ref<AppleChuConfigState | null>(null)
const values = ref<Record<string, unknown>>({})
const aimeCard = ref('')
const aimeCardDirty = ref(false)
const dirty = ref(false)
const recordingKey = ref(false)
const environment = ref<AppleChuEnvironment>({
  comPorts: [],
  monitors: [],
  localDlls: [],
})

const modOk = computed(() => status.value?.installed ?? false)
const amdaemonOk = computed(() => status.value?.amdaemonInstalled ?? false)
const installationOk = computed(() => modOk.value && amdaemonOk.value)
const showMismatchWarning = computed(() =>
  installationOk.value && status.value != null && !status.value.dllConsistent,
)
const hasMeta = computed(() => status.value?.hasConfigMeta ?? false)
const configOk = computed(() => !!schema.value && !!configState.value)
const hasPendingChanges = computed(() =>
  dirty.value
  || aimeCardDirty.value
  || !!configState.value?.migratedFromV1
  || !!configState.value?.migratedFromSegatools
  || !!configState.value?.createdNew,
)
const canSave = computed(() =>
  configOk.value
  && !saving.value
  && hasPendingChanges.value
  && (configState.value?.valid ?? false),
)

const installOptions = computed(() => {
  const release = versions.value?.applechu.latest
  const ci = versions.value?.ci
  return [
    {
      label: t('mods.releaseChannel'),
      desc: release || t('mods.channelUnavailable'),
      icon: 'i-mdi-tag-outline',
      disabled: installing.value || !release,
      action: () => doInstall('release'),
    },
    {
      label: t('mods.ciChannel'),
      desc: ci
        ? `${ci.version} · ${ci.commit.slice(0, 7)} · ${new Date(ci.createdAt).toLocaleDateString()}`
        : t('mods.channelUnavailable'),
      icon: 'i-mdi-source-branch',
      disabled: installing.value || !ci,
      action: () => doInstall('ci'),
    },
  ]
})

const runValidation = debounce(async () => {
  if (!schema.value) return
  try {
    const validated = await validateAppleChuConfig(values.value)
    if (configState.value) {
      configState.value = {
        ...validated,
        migratedFromV1: configState.value.migratedFromV1,
        migratedFromSegatools: configState.value.migratedFromSegatools,
        createdNew: configState.value.createdNew,
      }
    }
    else {
      configState.value = validated
    }
  }
  catch {
    // 编辑中防抖校验失败时不打断用户输入
  }
}, 200)

function onValueChange(path: string, value: unknown) {
  values.value = { ...values.value, [path]: value }
  dirty.value = true
  runValidation()
}

function onAimeCardChange(card: string) {
  aimeCard.value = card
  aimeCardDirty.value = true
  dirty.value = true
}

async function refreshEnvironment() {
  try {
    environment.value = await getAppleChuEnvironment()
  }
  catch {
    // 刷新失败时保留现有环境枚举结果
  }
}

async function refreshModState() {
  loading.value = true
  error.value = ''
  dirty.value = false
  aimeCardDirty.value = false
  try {
    await ensureBackendUrl()
    const [s, v] = await Promise.all([getModStatus(), getLatestVersions()])
    status.value = s
    versions.value = v

    if (!s.installed || !s.hasConfigMeta) {
      schema.value = null
      configState.value = null
      values.value = {}
      return
    }

    const [sc, cfg, env] = await Promise.all([
      getAppleChuSchema(),
      getAppleChuConfig(),
      getAppleChuEnvironment().catch(() => ({ comPorts: [], monitors: [], localDlls: [] })),
    ])
    schema.value = sc
    configState.value = cfg?.state ?? null
    values.value = cfg ? { ...cfg.state.values } : {}
    aimeCard.value = cfg?.aimeCard ?? ''
    environment.value = env
  }
  catch (e: unknown) {
    error.value = getErrorMessage(e)
  }
  finally {
    loading.value = false
  }
}

async function doSave() {
  if (!configOk.value || saving.value) return
  runValidation.cancel()
  saving.value = true
  try {
    const res = await saveAppleChuConfig(values.value, aimeCard.value, aimeCardDirty.value)
    configState.value = res.state
    values.value = { ...res.state.values }
    aimeCard.value = res.aimeCard
    dirty.value = false
    aimeCardDirty.value = false
    if (res.segatoolsBackupDir) {
      addToast({ message: t('mods.migratedSegatoolsSuccess', { dir: res.segatoolsBackupDir }), type: 'success' })
    }
    else if (res.backupPath) {
      addToast({ message: t('mods.migratedV1Success'), type: 'success' })
    }
    else {
      addToast({ message: t('mods.saveSuccess'), type: 'success' })
    }
  }
  catch (e: unknown) {
    addToast({ message: getErrorMessage(e) || t('mods.saveFailed'), type: 'error' })
  }
  finally {
    saving.value = false
  }
}

async function doInstall(channel: AppleChuChannel) {
  installing.value = true
  try {
    await installAppleChu(channel)
    await refreshModState()
    addToast({ message: t('mods.installSuccess'), type: 'success' })
  }
  catch (e: unknown) {
    addToast({ message: getErrorMessage(e), type: 'error' })
  }
  finally {
    installing.value = false
  }
}

function getErrorMessage(e: unknown): string {
  if (typeof e === 'object' && e && 'response' in e) {
    const r = (e as { response?: { data?: unknown } }).response
    if (typeof r?.data === 'string') return r.data
  }
  return e instanceof Error ? e.message : String(e)
}

function onGlobalKeydown(e: KeyboardEvent) {
  if (recordingKey.value) return
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
    e.preventDefault()
    if (canSave.value) doSave()
  }
}

onMounted(() => {
  window.addEventListener('keydown', onGlobalKeydown)
  refreshModState()
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onGlobalKeydown)
  runValidation.cancel()
})
</script>

<template>
  <div class="mod-page h-full flex flex-col of-hidden p-5 gap-3">
    <div v-if="!loading" class="status-bar">
      <div class="status-pills">
        <div class="status-pill" :class="modOk ? 'ok' : 'bad'">
          <span :class="modOk ? 'i-mdi-check-circle c-ccm-success' : 'i-mdi-alert-circle c-ccm-danger'" class="text-5 shrink-0" />
          <div class="min-w-0">
            <div class="text-sm font-semibold leading-tight">AppleChu</div>
            <div class="text-xs c-ccm-text-dim leading-tight mt-0.5">
              {{ modOk ? t('mods.installed') : t('mods.notInstalled') }}
              <template v-if="status?.version"> · v{{ status.version }}</template>
              <template v-else-if="modOk"> · {{ t('mods.versionUnknown') }}</template>
              <template v-if="versions?.applechu.latest"> · {{ t('mods.latestVersion') }} {{ versions.applechu.latest }}</template>
            </div>
          </div>
        </div>

        <div class="status-pill" :class="amdaemonOk ? 'ok' : 'bad'">
          <span :class="amdaemonOk ? 'i-mdi-check-circle c-ccm-success' : 'i-mdi-alert-circle c-ccm-danger'" class="text-5 shrink-0" />
          <div class="min-w-0">
            <div class="text-sm font-semibold leading-tight">{{ t('mods.amdaemonProxy') }}</div>
            <div class="text-xs c-ccm-text-dim leading-tight mt-0.5">
              {{ amdaemonOk ? t('mods.installed') : t('mods.notInstalled') }}
              <template v-if="status?.amdaemonVersion"> · v{{ status.amdaemonVersion }}</template>
              <template v-else-if="amdaemonOk"> · {{ t('mods.versionUnknown') }}</template>
              <template v-if="versions?.amdaemon.latest"> · {{ t('mods.latestVersion') }} {{ versions.amdaemon.latest }}</template>
            </div>
          </div>
        </div>
      </div>

      <div class="status-actions">
        <DropMenu
          :button-text="installing ? t('mods.installing') : installationOk ? t('mods.reinstall') : t('mods.install')"
          :options="installOptions"
          align="left"
        />

        <template v-if="configOk">
          <Button variant="ghost" size="small" :disabled="saving" @click="refreshModState">
            <span class="i-mdi-refresh mr-1 text-4" />{{ t('mods.reload') }}
          </Button>
          <Button
            :variant="hasPendingChanges ? 'primary' : 'secondary'"
            size="small"
            :disabled="!canSave"
            :ing="saving"
            @click="doSave"
          >
            <span class="i-mdi-content-save-outline mr-1 text-4" />
            {{ saving ? t('mods.saving') : t('mods.save') }}
          </Button>
        </template>
      </div>
    </div>

    <div v-if="!loading && showMismatchWarning" class="alert-strip alert-danger">
      <span class="i-mdi-alert-outline shrink-0 text-4" />
      <span>{{ t('mods.dllMismatchWarning') }}</span>
    </div>

    <div v-if="loading" class="empty-state">
      <span class="i-mdi-loading animate-spin text-8 c-ccm-accent" />
      <div class="text-sm c-ccm-text-dim">{{ t('mods.wip') }}</div>
    </div>
    <div v-else-if="error" class="empty-state">
      <div class="empty-card">
        <span class="i-mdi-alert-circle-outline text-10 c-ccm-danger" />
        <div class="text-lg font-semibold">{{ t('common.error') }}</div>
        <div class="c-ccm-text-dim text-sm">{{ error }}</div>
      </div>
    </div>
    <div v-else-if="!modOk" class="empty-state">
      <div class="empty-card">
        <span class="i-mdi-puzzle-outline text-10 c-ccm-accent" />
        <div class="text-lg font-semibold">{{ t('mods.needInstall') }}</div>
        <div class="c-ccm-text-dim text-sm">{{ t('mods.installHint') }}</div>
      </div>
    </div>
    <div v-else-if="!hasMeta" class="empty-state">
      <div class="empty-card">
        <span class="i-mdi-package-variant-closed text-10 c-ccm-accent" />
        <div class="text-lg font-semibold">{{ t('mods.metaMissingTitle') }}</div>
        <div class="c-ccm-text-dim text-sm">{{ t('mods.metaMissingHint') }}</div>
      </div>
    </div>
    <div v-else-if="!configOk" class="empty-state">
      <div class="empty-card">
        <span class="i-mdi-file-cog-outline text-10 c-ccm-accent" />
        <div class="text-lg font-semibold">{{ t('mods.configMissingTitle') }}</div>
        <div class="c-ccm-text-dim text-sm">{{ t('mods.configMissingHint') }}</div>
      </div>
    </div>
    <ModConfigurator
      v-else
      :schema="schema!"
      :state="configState!"
      :values="values"
      :environment="environment"
      :aime-card="aimeCard"
      class="flex-1 min-h-0"
      @update:value="onValueChange"
      @update:aime-card="onAimeCardChange"
      @refresh-environment="refreshEnvironment"
      @recording-change="recordingKey = $event"
    />
  </div>
</template>

<style lang="sass" scoped>
.status-bar
  display: flex
  align-items: center
  justify-content: space-between
  flex-wrap: wrap
  gap: 12px 16px
  padding: 12px 16px
  border-radius: 12px
  background: var(--ccm-glass)
  backdrop-filter: blur(12px)
  border: 1px solid var(--ccm-line)
  flex-shrink: 0

.status-pills
  display: flex
  align-items: center
  flex-wrap: wrap
  gap: 10px 20px
  min-width: 0

.status-pill
  display: flex
  align-items: center
  gap: 8px
  min-width: 0

.status-actions
  display: flex
  align-items: center
  flex-wrap: wrap
  gap: 8px
  margin-left: auto

.alert-strip
  display: flex
  align-items: center
  gap: 8px
  padding: 8px 12px
  border-radius: 10px
  font-size: 0.8125rem
  flex-shrink: 0

.alert-danger
  background: var(--ccm-danger-soft)
  color: var(--ccm-danger)
  border: 1px solid color-mix(in oklch, var(--ccm-danger) 28%, transparent)

.empty-state
  flex: 1
  display: flex
  flex-direction: column
  align-items: center
  justify-content: center
  gap: 10px
  min-height: 0

.empty-card
  display: flex
  flex-direction: column
  align-items: center
  text-align: center
  gap: 8px
  max-width: 420px
  padding: 28px 32px
  border-radius: 14px
  background: var(--ccm-glass)
  backdrop-filter: blur(12px)
  border: 1px solid var(--ccm-line)
</style>
