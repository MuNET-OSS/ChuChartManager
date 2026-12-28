<script lang="ts">
import type { LatestVersions, ModStatus } from '@/client/mod'

// 跨切页缓存 切回免闪烁
let cachedStatus: ModStatus | null = null
let cachedVersions: LatestVersions | null = null
</script>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Button, addToast, modalShowing } from '@munet/ui'
import { ensureBackendUrl, isWebView } from '@/api'
import {
  ensureAppleChuGui,
  getLatestVersions,
  getModStatus,
  installAppleChu,
  postAppleChuGuiMessage,
  subscribeAppleChuGuiState,
} from '@/client/mod'
import type {
  AppleChuChannel,
  AppleChuGuiState,
  GuiBounds,
} from '@/client/mod'

const { t } = useI18n()

const loading = ref(cachedStatus === null)
const installing = ref(false)
const repairingGui = ref(false)
const selectedChannel = ref<AppleChuChannel>('release')
const error = ref('')
const status = ref<ModStatus | null>(cachedStatus)
const versions = ref<LatestVersions | null>(cachedVersions)
const guiState = ref<AppleChuGuiState>('idle')
const showStartingOverlay = ref(false)
const guiMessage = ref('')
const guiHostRef = ref<HTMLElement | null>(null)

let resizeObserver: ResizeObserver | null = null
let unsubscribeGuiState: (() => void) | null = null
let rafId: number | null = null
let postUpdateRefreshTimer: number | null = null
let startingOverlayTimer: number | null = null
let autoRepairAttempted = false

const winhttpOk = computed(() => status.value?.installed ?? false)
const amdaemonOk = computed(() => status.value?.amdaemonInstalled ?? false)
const guiOk = computed(() => status.value?.guiInstalled ?? false)
const dllsComplete = computed(() => winhttpOk.value && amdaemonOk.value)
const busy = computed(() => installing.value || repairingGui.value)

const displayVersion = computed(() => {
  const s = status.value
  if (!s) return ''
  return s.version || s.guiVersion || ''
})

const latestReleaseVersion = computed(() => versions.value?.applechu.latest ?? '')
const latestCiVersion = computed(() => versions.value?.ci?.version ?? '')

const updateRecommended = computed(() => {
  if (!status.value) return false
  if (status.value.isLegacyVersion) return true
  return versions.value?.updateRecommended ?? false
})

const hasMismatch = computed(() => {
  const s = status.value
  if (!s) return false
  if (s.installed && s.amdaemonInstalled && !s.dllConsistent) return true
  if (s.installed && s.guiInstalled && !s.guiConsistent) return true
  return false
})

const selectedChannelAvailable = computed(() =>
  selectedChannel.value === 'ci' ? !!latestCiVersion.value : !!latestReleaseVersion.value,
)

const primaryActionLabel = computed(() => {
  if (installing.value) return t('mods.installing')
  if (updateRecommended.value || hasMismatch.value) return t('mods.updateNow')
  if (dllsComplete.value && guiOk.value) return t('mods.reinstall')
  return t('mods.install')
})

const showStageOverlay = computed(() =>
  loading.value
  || repairingGui.value
  || installing.value
  || !guiOk.value
  || !isWebView
  || (guiState.value === 'starting' && showStartingOverlay.value)
  || guiState.value === 'exited'
  || guiState.value === 'detached'
  || guiState.value === 'error',
)

function formatVersion(ver?: string): string {
  if (!ver) return ''
  return ver.startsWith('v') || ver.startsWith('V') ? ver : `v${ver}`
}

function getErrorMessage(e: unknown): string {
  if (typeof e === 'object' && e && 'response' in e) {
    const r = (e as { response?: { data?: unknown } }).response
    if (typeof r?.data === 'string' && r.data.trim()) return r.data
  }
  return e instanceof Error ? e.message : String(e)
}

function measureHostBounds(): GuiBounds | null {
  const el = guiHostRef.value
  if (!el) return null
  const rect = el.getBoundingClientRect()
  const dpr = window.devicePixelRatio || 1
  const width = Math.round(rect.width * dpr)
  const height = Math.round(rect.height * dpr)
  if (width <= 0 || height <= 0) return null
  return {
    x: Math.round(rect.left * dpr),
    y: Math.round(rect.top * dpr),
    width,
    height,
  }
}

function syncBounds(show = false) {
  if (!isWebView || !guiOk.value || modalShowing.value || busy.value) return
  if (guiState.value !== 'running' && guiState.value !== 'starting') return
  const bounds = measureHostBounds()
  if (!bounds) return
  postAppleChuGuiMessage({ action: 'resize', bounds, show })
}

function scheduleBoundsSync(show = false) {
  if (rafId !== null) cancelAnimationFrame(rafId)
  rafId = requestAnimationFrame(() => {
    rafId = null
    syncBounds(show)
  })
}

function clearStartingTimer() {
  if (startingOverlayTimer !== null) {
    window.clearTimeout(startingOverlayTimer)
    startingOverlayTimer = null
  }
}

async function embedGui(options?: {
  postUpdateDlls?: boolean
  useInstallerSelectDir?: boolean
  preserveStandalone?: boolean
}) {
  if (!isWebView || !status.value?.guiInstalled || !status.value.guiPath) return
  await nextTick()
  const bounds = measureHostBounds()
  if (!bounds) return

  guiMessage.value = ''
  guiState.value = 'starting'
  clearStartingTimer()
  // 延迟显示遮罩 避免热复用切回闪一下
  startingOverlayTimer = window.setTimeout(() => {
    startingOverlayTimer = null
    if (guiState.value === 'starting')
      showStartingOverlay.value = true
  }, 160)

  postAppleChuGuiMessage({
    action: 'embed',
    exePath: status.value.guiPath,
    targetDir: status.value.targetBinDir,
    bounds,
    postUpdateDlls: !!options?.postUpdateDlls,
    useInstallerSelectDir: !!options?.useInstallerSelectDir,
    preserveStandalone: !!options?.preserveStandalone,
  })

  if (options?.postUpdateDlls) {
    if (postUpdateRefreshTimer !== null) window.clearTimeout(postUpdateRefreshTimer)
    postUpdateRefreshTimer = window.setTimeout(() => {
      postUpdateRefreshTimer = null
      void refreshVersionsOnly()
    }, 1800)
  }
}

async function refreshVersionsOnly() {
  try {
    const [s, v] = await Promise.all([getModStatus(), getLatestVersions()])
    status.value = s
    versions.value = v
    cachedStatus = s
    cachedVersions = v
    scheduleBoundsSync(false)
  }
  catch {
  }
}

async function doEnsureGui(channel: AppleChuChannel = selectedChannel.value, silentToast = false) {
  if (busy.value) return
  repairingGui.value = true
  error.value = ''
  let shouldEmbed = false
  try {
    postAppleChuGuiMessage({ action: 'hide' })
    status.value = await ensureAppleChuGui(channel)
    cachedStatus = status.value
    versions.value = await getLatestVersions()
    cachedVersions = versions.value
    if (!silentToast)
      addToast({ message: t('mods.guiRestored'), type: 'success' })
    shouldEmbed = true
  }
  catch (e: unknown) {
    const msg = getErrorMessage(e)
    error.value = msg
    addToast({ message: msg, type: 'error' })
  }
  finally {
    repairingGui.value = false
  }

  if (shouldEmbed)
    await embedGui()
}

async function doInstallOrUpdate(channel: AppleChuChannel = selectedChannel.value) {
  if (busy.value) return
  installing.value = true
  error.value = ''
  let embedOpts: { postUpdateDlls: boolean; useInstallerSelectDir: boolean } | null = null
  try {
    postAppleChuGuiMessage({ action: 'hide' })
    const res = await installAppleChu(channel)
    status.value = res.status
    cachedStatus = res.status
    versions.value = await getLatestVersions()
    cachedVersions = versions.value
    addToast({ message: t('mods.installSuccess'), type: 'success' })
    embedOpts = {
      postUpdateDlls: res.postUpdateDlls,
      useInstallerSelectDir: res.useInstallerSelectDir,
    }
  }
  catch (e: unknown) {
    const msg = getErrorMessage(e)
    addToast({ message: msg, type: 'error' })
    if (status.value?.guiInstalled)
      scheduleBoundsSync(true)
  }
  finally {
    installing.value = false
  }

  if (embedOpts)
    await embedGui(embedOpts)
}

function openStandalone() {
  if (busy.value || guiState.value === 'detached' || guiState.value === 'starting') return
  if (!status.value?.guiInstalled || !status.value.guiPath) return
  postAppleChuGuiMessage({
    action: 'openStandalone',
    exePath: status.value.guiPath,
    targetDir: status.value.targetBinDir,
  })
}

async function refreshAll() {
  if (!cachedStatus)
    loading.value = true
  error.value = ''
  try {
    await ensureBackendUrl()
    const s = await getModStatus()
    status.value = s
    cachedStatus = s
    loading.value = false

    const latestPromise = getLatestVersions().then((v) => {
      versions.value = v
      cachedVersions = v
      scheduleBoundsSync(false)
    })

    if (!s.targetBinDir) {
      await latestPromise
      return
    }

    if (!s.guiInstalled && !autoRepairAttempted) {
      autoRepairAttempted = true
      await doEnsureGui('release', true)
      await latestPromise
      return
    }

    if (s.guiInstalled && isWebView) {
      await embedGui({
        useInstallerSelectDir: !s.installed && !s.amdaemonInstalled,
        preserveStandalone: true,
      })
    }
    await latestPromise
  }
  catch (e: unknown) {
    error.value = getErrorMessage(e)
  }
  finally {
    loading.value = false
  }
}

function handleWindowResize() {
  scheduleBoundsSync(false)
}

watch(modalShowing, (open) => {
  if (!isWebView) return
  if (open) {
    postAppleChuGuiMessage({ action: 'hide' })
  }
  else if (guiOk.value && (guiState.value === 'running' || guiState.value === 'starting')) {
    scheduleBoundsSync(true)
  }
})

watch([updateRecommended, hasMismatch, error], () => {
  scheduleBoundsSync(false)
})

onMounted(() => {
  unsubscribeGuiState = subscribeAppleChuGuiState((evt) => {
    if (evt.state === 'reloaded') {
      guiState.value = 'running'
      guiMessage.value = ''
      clearStartingTimer()
      showStartingOverlay.value = false
      addToast({ message: t('mods.guiHotReloaded'), type: 'success' })
      void refreshVersionsOnly()
      scheduleBoundsSync(true)
      return
    }

    guiState.value = evt.state
    guiMessage.value = evt.message === 'reloaded' || evt.message === 'standaloneClosed' ? '' : (evt.message ?? '')
    if (evt.state !== 'starting') {
      clearStartingTimer()
      showStartingOverlay.value = false
    }
    if (evt.state === 'running') {
      scheduleBoundsSync(true)
    }
    else if (evt.state === 'detached') {
      if (evt.message === 'reloaded')
        addToast({ message: t('mods.guiHotReloaded'), type: 'success' })
      void refreshVersionsOnly()
    }
    else if (evt.state === 'exited' && evt.message === 'standaloneClosed') {
      void refreshVersionsOnly()
      if (!busy.value && status.value?.guiInstalled && isWebView)
        void embedGui()
    }
    else if (evt.state === 'exited' || evt.state === 'missing') {
      void refreshVersionsOnly()
    }
  })

  if (guiHostRef.value) {
    resizeObserver = new ResizeObserver(() => scheduleBoundsSync(false))
    resizeObserver.observe(guiHostRef.value)
  }
  window.addEventListener('resize', handleWindowResize)
  void refreshAll()
})

watch(guiHostRef, (el, prev) => {
  if (prev && resizeObserver) resizeObserver.unobserve(prev)
  if (el) {
    if (!resizeObserver)
      resizeObserver = new ResizeObserver(() => scheduleBoundsSync(false))
    resizeObserver.observe(el)
    scheduleBoundsSync(false)
  }
})

onBeforeUnmount(() => {
  clearStartingTimer()
  if (rafId !== null) cancelAnimationFrame(rafId)
  if (postUpdateRefreshTimer !== null) window.clearTimeout(postUpdateRefreshTimer)
  resizeObserver?.disconnect()
  resizeObserver = null
  window.removeEventListener('resize', handleWindowResize)
  unsubscribeGuiState?.()
  unsubscribeGuiState = null
  // 切页仅隐藏窗口 保留进程与未保存状态
  postAppleChuGuiMessage({ action: 'hide' })
})
</script>

<template>
  <div class="mod-page">
    <div class="mod-header">
      <div class="status-pills">
        <div class="status-pill" :class="{ ok: winhttpOk }">
          <span :class="winhttpOk ? 'i-mdi-check-circle c-green-6' : 'i-mdi-alert-circle c-orange-5'" class="text-6 shrink-0" />
          <div class="pill-meta">
            <span class="pill-name">AppleChu</span>
            <span class="pill-ver">
              {{ winhttpOk ? (formatVersion(status?.version) || t('mods.versionUnknown')) : t('mods.notInstalled') }}
            </span>
          </div>
        </div>

        <div class="status-pill" :class="{ ok: amdaemonOk }">
          <span :class="amdaemonOk ? 'i-mdi-check-circle c-green-6' : 'i-mdi-alert-circle c-orange-5'" class="text-6 shrink-0" />
          <div class="pill-meta">
            <span class="pill-name">{{ t('mods.amdaemonProxy') }}</span>
            <span class="pill-ver">
              {{ amdaemonOk ? (formatVersion(status?.amdaemonVersion) || t('mods.versionUnknown')) : t('mods.notInstalled') }}
            </span>
          </div>
        </div>

        <div class="status-pill" :class="{ ok: guiOk }">
          <span :class="guiOk ? 'i-mdi-check-circle c-green-6' : 'i-mdi-alert-circle c-orange-5'" class="text-6 shrink-0" />
          <div class="pill-meta">
            <span class="pill-name">{{ t('mods.configGui') }}</span>
            <span class="pill-ver">
              {{ guiOk ? (formatVersion(status?.guiVersion) || t('mods.installed')) : t('mods.guiMissing') }}
            </span>
          </div>
        </div>
      </div>

      <div class="header-actions">
        <div class="channel-group" role="group">
          <button
            type="button"
            class="channel-btn noTransform"
            :class="{ active: selectedChannel === 'release' }"
            :disabled="busy"
            @click="selectedChannel = 'release'"
          >
            <span class="channel-name">{{ t('mods.channelRelease') }}</span>
            <span v-if="latestReleaseVersion" class="channel-ver">{{ latestReleaseVersion }}</span>
          </button>
          <button
            type="button"
            class="channel-btn noTransform"
            :class="{ active: selectedChannel === 'ci' }"
            :disabled="busy || !latestCiVersion"
            @click="selectedChannel = 'ci'"
          >
            <span class="channel-name">{{ t('mods.channelCi') }}</span>
            <span v-if="latestCiVersion" class="channel-ver">{{ latestCiVersion }}</span>
          </button>
        </div>

        <Button
          class="header-action-btn"
          :disabled="busy || !selectedChannelAvailable"
          @click="doInstallOrUpdate(selectedChannel)"
        >
          {{ primaryActionLabel }}
        </Button>

        <Button
          v-if="!guiOk"
          class="header-action-btn"
          variant="secondary"
          :disabled="busy"
          @click="doEnsureGui(selectedChannel)"
        >
          {{ repairingGui ? t('mods.restoringGui') : t('mods.restoreGui') }}
        </Button>

        <Button
          v-if="guiOk && isWebView && guiState === 'detached'"
          class="header-action-btn"
          variant="secondary"
          :disabled="busy"
          @click="embedGui()"
        >
          <span class="i-mdi-dock-window text-5 mr-1.5" />
          {{ t('mods.reembedGui') }}
        </Button>
        <Button
          v-else-if="guiOk && isWebView"
          class="header-action-btn"
          variant="secondary"
          :disabled="busy || guiState === 'starting'"
          @click="openStandalone"
        >
          <span class="i-mdi-open-in-new text-5 mr-1.5" />
          {{ t('mods.openStandalone') }}
        </Button>
      </div>
    </div>

    <div v-if="!loading && updateRecommended" class="notice-bar warn">
      <span class="i-mdi-update text-6 shrink-0" />
      <div class="notice-text">
        <span class="font-semibold">{{ t('mods.outdatedTitle') }}</span>
        <span class="op-80">
          {{
            status?.isLegacyVersion
              ? t('mods.legacyVersionHint', { latest: latestReleaseVersion || 'v2+' })
              : t('mods.outdatedDetail', {
                current: formatVersion(displayVersion) || t('mods.versionUnknown'),
                latest: latestReleaseVersion,
              })
          }}
        </span>
      </div>
      <Button
        :disabled="busy || !latestReleaseVersion"
        @click="doInstallOrUpdate('release')"
      >
        {{ installing ? t('mods.installing') : t('mods.updateNow') }}
      </Button>
    </div>

    <div v-else-if="!loading && hasMismatch" class="notice-bar warn">
      <span class="i-mdi-alert-outline text-6 shrink-0" />
      <div class="notice-text">
        {{ t('mods.versionMismatchHint') }}
      </div>
      <Button
        :disabled="busy || !selectedChannelAvailable"
        @click="doInstallOrUpdate(selectedChannel)"
      >
        {{ installing ? t('mods.installing') : t('mods.syncVersion') }}
      </Button>
    </div>

    <div class="gui-stage-wrapper">
      <div ref="guiHostRef" class="gui-host-slot" />

      <div v-if="showStageOverlay" class="stage-overlay">
        <template v-if="loading || repairingGui || installing">
          <span class="i-mdi-loading animate-spin text-8 c-ccm-accent" />
          <div class="text-base font-medium">
            {{
              repairingGui
                ? t('mods.restoringGuiHint')
                : installing
                  ? t('mods.installing')
                  : t('mods.wip')
            }}
          </div>
        </template>

        <template v-else-if="!guiOk">
          <span class="i-mdi-package-variant-closed-remove text-10 op-50" />
          <div class="text-lg font-medium">{{ t('mods.guiMissingTitle') }}</div>
          <div class="text-sm op-65 max-w-120 text-center">
            {{ error || t('mods.guiMissingHint') }}
          </div>
          <div class="flex gap-2 mt-2">
            <Button :disabled="busy" @click="doEnsureGui(selectedChannel)">
              {{ t('mods.restoreGui') }}
            </Button>
            <Button
              variant="secondary"
              :disabled="busy || !selectedChannelAvailable"
              @click="doInstallOrUpdate(selectedChannel)"
            >
              {{ t('mods.install') }}
            </Button>
          </div>
        </template>

        <template v-else-if="!isWebView">
          <span class="i-mdi-monitor-dashboard text-10 op-50" />
          <div class="text-lg font-medium">{{ t('mods.desktopOnlyTitle') }}</div>
          <div class="text-sm op-65 max-w-120 text-center">{{ t('mods.desktopOnlyHint') }}</div>
        </template>

        <template v-else-if="guiState === 'starting' && showStartingOverlay">
          <span class="i-mdi-loading animate-spin text-8 c-ccm-accent" />
          <div class="text-sm op-70">{{ t('mods.launchingGui') }}</div>
        </template>

        <template v-else-if="guiState === 'detached'">
          <span class="i-mdi-application-outline text-10 op-50" />
          <div class="text-base font-medium">{{ t('mods.guiDetachedTitle') }}</div>
          <div class="flex gap-2 mt-2">
            <Button :disabled="busy" @click="embedGui()">{{ t('mods.reembedGui') }}</Button>
          </div>
        </template>

        <template v-else-if="guiState === 'exited'">
          <span class="i-mdi-application-outline text-10 op-50" />
          <div class="text-base font-medium">{{ t('mods.guiExitedTitle') }}</div>
          <div class="flex gap-2 mt-2">
            <Button :disabled="busy" @click="embedGui()">{{ t('mods.reembedGui') }}</Button>
            <Button variant="secondary" :disabled="busy" @click="openStandalone">
              {{ t('mods.openStandalone') }}
            </Button>
          </div>
        </template>

        <template v-else-if="guiState === 'error'">
          <span class="i-mdi-alert-circle-outline text-10 c-red-5" />
          <div class="text-base font-medium">{{ t('mods.guiEmbedError') }}</div>
          <div v-if="guiMessage" class="text-sm op-65 max-w-120 text-center">{{ guiMessage }}</div>
          <div class="flex gap-2 mt-2">
            <Button :disabled="busy" @click="embedGui()">{{ t('mods.reembedGui') }}</Button>
            <Button variant="secondary" :disabled="busy" @click="openStandalone">
              {{ t('mods.openStandalone') }}
            </Button>
          </div>
        </template>
      </div>
    </div>
  </div>
</template>

<style lang="sass" scoped>
.mod-page
  display: flex
  flex-direction: column
  height: 100%
  padding: 16px 20px 18px
  gap: 14px
  overflow: hidden
  box-sizing: border-box

.mod-header
  display: flex
  align-items: center
  justify-content: space-between
  flex-wrap: wrap
  gap: 14px 20px
  padding: 16px 20px
  border-radius: 14px
  border: 1px solid var(--ccm-line)
  background: var(--ccm-glass)
  backdrop-filter: blur(12px)
  flex-shrink: 0

.status-pills
  display: grid
  grid-template-columns: repeat(3, 1fr)
  gap: 10px

.status-pill
  display: flex
  align-items: center
  gap: 10px
  height: 46px
  padding: 0 14px
  border-radius: 12px
  border: 1px solid var(--ccm-line)
  background: var(--ccm-surface-2)
  box-sizing: border-box

.pill-meta
  display: flex
  flex-direction: column
  gap: 2px
  min-width: 0

.pill-name
  font-size: 14px
  font-weight: 600
  line-height: 1.2
  color: var(--ccm-text)
  white-space: nowrap

.pill-ver
  color: var(--ccm-text-dim)
  font-size: 12.5px
  line-height: 1.2
  font-family: "JetBrains Mono", ui-monospace, SFMono-Regular, Consolas, monospace
  white-space: nowrap

.header-actions
  display: flex
  align-items: center
  flex-wrap: wrap
  gap: 10px

.header-action-btn
  height: 46px !important
  min-width: 112px

.channel-group
  display: grid
  grid-template-columns: 1fr 1fr
  align-items: center
  gap: 4px
  height: 46px
  padding: 4px
  border-radius: 12px
  border: 1px solid var(--ccm-line)
  background: var(--ccm-bg)
  box-sizing: border-box

.channel-btn
  display: inline-flex
  align-items: center
  justify-content: center
  gap: 8px
  height: 36px
  padding: 0 14px
  border: 1px solid transparent
  border-radius: 9px
  background: transparent
  color: var(--ccm-text-dim)
  font-size: 14px
  font-weight: 500
  line-height: 1
  white-space: nowrap
  cursor: pointer
  opacity: 1
  transition: background 0.15s ease, color 0.15s ease, border-color 0.15s ease

  &:hover:not(:disabled)
    color: var(--ccm-text)
    background: var(--ccm-hover)

  &.active
    background: var(--ccm-accent-soft)
    border-color: var(--ccm-accent)
    color: var(--ccm-text)
    font-weight: 600

  &:disabled
    opacity: 0.45
    cursor: not-allowed

.channel-name
  font-size: 14px

.channel-ver
  font-size: 12.5px
  color: var(--ccm-text-dim)
  font-family: "JetBrains Mono", ui-monospace, SFMono-Regular, Consolas, monospace
  max-width: 145px
  overflow: hidden
  text-overflow: ellipsis

.channel-btn.active .channel-ver
  color: var(--ccm-accent)

.notice-bar
  display: flex
  align-items: center
  gap: 14px
  padding: 12px 18px
  border-radius: 12px
  font-size: 14.5px
  flex-shrink: 0

  &.warn
    background: rgba(245, 158, 11, 0.12)
    border: 1px solid rgba(245, 158, 11, 0.32)
    color: var(--ccm-text)

.notice-text
  display: flex
  flex-wrap: wrap
  align-items: center
  gap: 8px
  flex: 1
  min-width: 0

.gui-stage-wrapper
  position: relative
  flex: 1
  min-height: 0
  border-radius: 14px
  border: 1px solid var(--ccm-line)
  background: var(--ccm-surface)
  overflow: hidden

.gui-host-slot
  width: 100%
  height: 100%

.stage-overlay
  position: absolute
  inset: 0
  z-index: 2
  display: flex
  flex-direction: column
  align-items: center
  justify-content: center
  gap: 10px
  padding: 20px
  color: var(--ccm-text)
  background: var(--ccm-surface)
</style>
