<script setup lang="ts">
import { computed, ref, onMounted } from 'vue'
import { modalShowing, GlobalElementsContainer, theme } from '@munet/ui'
import Sidebar from '@/components/Sidebar.vue'
import StatusBar from '@/components/StatusBar.vue'
import StartupLoadingScreen from '@/components/StartupLoadingScreen.vue'
import StartupErrorDialog from '@/components/StartupErrorDialog'
import ChangelogModal from '@/components/ChangelogModal'
import ErrorDialog from '@/components/ErrorDialog'
import MusicList from '@/views/MusicList.vue'
import ResourceManager from '@/views/ResourceManager/index'
import GenreManager from '@/views/GenreManager/index'
import ModManager from '@/views/ModManager.vue'
import EmoteManager from '@/views/Emote/index'
import MateManager from '@/views/Mate/index'
import BatchAction from '@/views/BatchAction/index'
import Tools from '@/views/Tools/index'
import Settings from '@/views/Settings.vue'
import Oobe from '@/views/Oobe/index'
import { ensureBackendUrl, getStartupLoadStatus, type StartupLoadStatus } from '@/api'
import { loadLocaleFromBackend } from '@/locales'
import { updateOptionDirs, sidebarActive, updateAppVersion } from '@/store/refs'
import { checkAppUpdate } from '@/store/appUpdate'

const hash = window.location.hash.replace('#', '')
const isOobeWindow = hash === 'oobe' || hash === 'mode-select'
const oobeInitStep = hash === 'mode-select' ? 'mode-select' as const : 'welcome' as const

const ready = ref(false)
const themeRoot = computed(() => theme.value.root)
const loadPhase = ref<'connecting' | 'scanning' | 'finalizing'>('connecting')
const loadStatus = ref<StartupLoadStatus | null>(null)
const musicListRef = ref<InstanceType<typeof MusicList> | null>(null)

async function waitForBackendDataReady() {
  loadPhase.value = 'scanning'
  while (true) {
    try {
      const status = await getStartupLoadStatus()
      loadStatus.value = status
      if (status.state !== 'loading') break
    } catch {
      // 后端尚未就绪时短暂重试
    }
    await new Promise(resolve => setTimeout(resolve, 60))
  }
}

onMounted(async () => {
  await ensureBackendUrl()
  await loadLocaleFromBackend()
  if (!isOobeWindow) {
    await waitForBackendDataReady()
  }
  loadPhase.value = 'finalizing'
  updateOptionDirs()
  await updateAppVersion()
  checkAppUpdate()
  ready.value = true
})

const handleRefresh = () => {
  musicListRef.value?.refresh()
}
</script>

<template>
  <!-- 始终挂载主题根标记，确保加载画面在暗色模式下也能正确应用 MuNET-UI 令牌 -->
  <div :class="themeRoot" />
  <Transition name="startup-fade">
    <StartupLoadingScreen v-if="!ready" :phase="loadPhase" :status="loadStatus" />
  </Transition>
  <template v-if="ready">
    <Oobe v-if="isOobeWindow" :initStep="oobeInitStep" />
    <template v-else>
      <div class="content-root" :class="{ 'modal-open': modalShowing }">
        <StartupErrorDialog />
        <ChangelogModal :ready="ready" />
        <ErrorDialog />
        <div class="main-layout">
          <Sidebar v-model:active="sidebarActive" @refresh="handleRefresh" />
          <div class="main-content">
            <!-- 谱面页用显隐切换而不是销毁重建（保留列表滚动与选中），所以它的淡入淡出走 class -->
            <MusicList
              ref="musicListRef"
              class="view-pane"
              :class="{ 'view-pane-hidden': sidebarActive !== 'charts' }"
            />
            <Transition name="view-fade">
              <div v-if="sidebarActive !== 'charts'" :key="sidebarActive" class="view-pane">
                <ResourceManager v-if="sidebarActive === 'resources'" />
                <GenreManager v-else-if="sidebarActive === 'genre'" />
                <ModManager v-else-if="sidebarActive === 'mods'" />
                <EmoteManager v-else-if="sidebarActive === 'emote'" />
                <MateManager v-else-if="sidebarActive === 'mate'" />
                <BatchAction v-else-if="sidebarActive === 'batch'" />
                <Tools v-else-if="sidebarActive === 'tools'" />
                <Settings v-else-if="sidebarActive === 'settings'" />
              </div>
            </Transition>
          </div>
        </div>
        <StatusBar />
      </div>
      <!-- 放在 .content-root 外，避免打开弹窗时 transform/filter 新建层叠上下文把 Toast 压在弹窗下面并模糊 -->
      <GlobalElementsContainer />
    </template>
  </template>
</template>

<style lang="sass">
html, body
  margin: 0
  padding: 0
  width: 100%
  height: 100%
  overflow: hidden

#app
  width: 100%
  height: 100%

.content-root
  display: flex
  flex-direction: column
  height: 100%
  overflow: hidden
  transform-origin: center
  transition: transform 0.2s ease, filter 0.2s ease-in-out

  &.modal-open
    transform: scale(0.9)
    filter: blur(25px)

.main-layout
  display: flex
  flex: 1
  min-height: 0
  overflow: hidden

.main-content
  flex: 1
  min-width: 0
  height: 100%
  overflow: hidden
  // 所有页面叠在同一格里，切换时才能交叉淡入淡出
  display: grid
  grid-template-areas: "pane"

  > *
    grid-area: pane
    min-width: 0
    min-height: 0

.view-pane
  transition: opacity 0.2s cubic-bezier(0.4, 0, 0.2, 1)

.view-pane-hidden
  opacity: 0
  pointer-events: none

.view-fade-enter-active,
.view-fade-leave-active
  transition: opacity 0.2s cubic-bezier(0.4, 0, 0.2, 1), transform 0.2s cubic-bezier(0.4, 0, 0.2, 1)

.view-fade-enter-from,
.view-fade-leave-to
  opacity: 0
  transform: translateY(6px)

.startup-fade-leave-active
  transition: opacity 0.28s cubic-bezier(0.4, 0, 0.2, 1), transform 0.28s cubic-bezier(0.4, 0, 0.2, 1)

.startup-fade-leave-to
  opacity: 0
  transform: scale(1.02)
</style>
