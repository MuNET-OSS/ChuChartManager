<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { useI18n } from 'vue-i18n'
import { Button, Select } from '@munet/ui'
import { selectedThemeHue, selectedThemeName, UIThemes } from '@munet/ui'
import type { SelectOption } from '@munet/ui'
import { apiClient } from '@/api'
import { setStatus } from '@/store/status'
import { updateOptionDirs, updateAppVersion } from '@/store/refs'
import { availableLocales, localeLabels, setLocale, locale } from '@/locales'
import type { Locale } from '@/locales'

const { t } = useI18n()

const gamePath = ref('')
const historyPaths = ref<string[]>([])
const switching = ref(false)
const error = ref('')

const themeOptions = computed<SelectOption[]>(() => [
  { label: t('settings.themeAuto'), value: UIThemes.Auto },
  { label: t('settings.themeLight'), value: UIThemes.DynamicLight },
  { label: t('settings.themeDark'), value: UIThemes.Dark },
])

const localeOptions = computed(() =>
  availableLocales.map(l => ({ label: localeLabels[l], value: l }))
)

// useStorage 返回的是 RemovableRef，直接 v-model 绑给 Select / range 类型对不上，转一手
const themeName = computed<number>({
  get: () => selectedThemeName.value ?? UIThemes.Auto,
  set: v => { selectedThemeName.value = v as UIThemes },
})

const themeHue = computed<number>({
  get: () => selectedThemeHue.value ?? 353,
  set: v => { selectedThemeHue.value = Number(v) },
})

onMounted(async () => {
  try {
    const { data } = await apiClient.get('/api/Config/GetConfig')
    gamePath.value = data.gamePath || ''
    historyPaths.value = data.historyPaths || []
  } catch {}
})

function resetHue() {
  selectedThemeHue.value = 353
}

async function handleChangeDirectory() {
  error.value = ''
  try {
    const { data: selected } = await apiClient.post('/api/Config/OpenFolderDialog')
    if (!selected) return
    switching.value = true
    await apiClient.post('/api/Config/SetGamePath', JSON.stringify(selected), {
      headers: { 'Content-Type': 'application/json' }
    })
    gamePath.value = selected
    if (!historyPaths.value.includes(selected))
      historyPaths.value.push(selected)
    await Promise.all([updateOptionDirs(), updateAppVersion()])
    setStatus(t('settings.switchedTo', { path: selected }))
  } catch (e: any) {
    error.value = t('settings.changeDirectoryFailed')
  } finally {
    switching.value = false
  }
}

async function switchToHistory(path: string) {
  if (path === gamePath.value) return
  error.value = ''
  switching.value = true
  try {
    await apiClient.post('/api/Config/SetGamePath', JSON.stringify(path), {
      headers: { 'Content-Type': 'application/json' }
    })
    gamePath.value = path
    await Promise.all([updateOptionDirs(), updateAppVersion()])
    setStatus(t('settings.switchedTo', { path }))
  } catch {
    error.value = t('settings.changeDirectoryFailed')
  } finally {
    switching.value = false
  }
}

async function deleteHistory(path: string) {
  try {
    await apiClient.post('/api/Config/DeleteHistoryPath', JSON.stringify(path), {
      headers: { 'Content-Type': 'application/json' }
    })
    historyPaths.value = historyPaths.value.filter(p => p !== path)
  } catch {}
}
</script>

<template>
  <div class="h-full p-6 of-y-auto cst">
    <div class="mb-6">
      <div class="text-lg font-semibold mb-3 section-title">{{ t('settings.appearance') }}</div>
      <div class="section-card">
        <div class="flex items-center gap-3">
          <span class="shrink-0 op-60">{{ t('settings.theme') }}</span>
          <Select :options="themeOptions" v-model:value="themeName" />
        </div>
        <div class="flex items-center gap-2">
          <input
            type="range" min="0" max="360" step="1"
            v-model.number="themeHue"
            class="hue-slider flex-1"
          />
          <Button @click="resetHue" class="shrink-0">{{ t('settings.reset') }}</Button>
        </div>
        <div class="flex items-center gap-3">
          <span class="shrink-0 op-60">{{ t('settings.language') }}</span>
          <Select :options="localeOptions" :value="locale" @change="(v: any) => setLocale(v as Locale)" />
        </div>
      </div>
    </div>

    <div class="mb-6">
      <div class="text-lg font-semibold mb-3 section-title">{{ t('settings.gameDirectory') }}</div>
      <div class="section-card">
        <div class="flex items-center gap-3">
          <span class="shrink-0 op-60">{{ t('settings.currentPath') }}</span>
          <span class="text-sm break-all select-text">{{ gamePath || '--' }}</span>
        </div>
        <div class="flex items-center gap-3">
          <Button :ing="switching" :disabled="switching" @click="handleChangeDirectory">{{ t('settings.changeDirectory') }}</Button>
          <Button @click="apiClient.post('/api/Config/SwitchToSetMode')">{{ t('settings.switchMode') }}</Button>
          <span v-if="error" class="text-ccm-danger text-sm">{{ error }}</span>
        </div>
        <div v-if="historyPaths.length > 0" class="flex flex-col gap-1 mt-2">
          <div class="text-sm op-50 mb-1">{{ t('settings.historyPath') }}</div>
          <div
            v-for="path in historyPaths" :key="path"
            class="flex items-center gap-2 px-3 py-1.5 rounded-lg cursor-pointer hover:bg-ccm-hover transition-colors"
            :class="{ 'bg-ccm-active': path === gamePath }"
            @click="switchToHistory(path)"
          >
            <span class="i-material-symbols:folder-outline-rounded text-lg op-70 shrink-0" />
            <span class="text-sm break-all grow">{{ path }}</span>
            <span
              role="button"
              class="p-1 rounded op-50 hover:op-100 hover:text-ccm-danger cursor-pointer shrink-0 transition-colors"
              @click.stop="deleteHistory(path)"
            >
              <span class="i-tabler:trash text-base block" />
            </span>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>

<style lang="sass" scoped>
.section-title
  color: var(--ccm-accent)

.section-card
  border-radius: 12px
  background: var(--ccm-glass)
  padding: 16px
  display: flex
  flex-direction: column
  gap: 16px
  border: 1px solid var(--ccm-line)

.hue-slider
  outline: none
  border-radius: 0.5rem
  appearance: none
  height: 2.5rem
  background: linear-gradient(to right, oklch(85% 0.2 0), oklch(85% 0.2 60), oklch(85% 0.2 120), oklch(85% 0.2 180), oklch(85% 0.2 240), oklch(85% 0.2 300), oklch(85% 0.2 360))

  &::-webkit-slider-thumb
    width: 0.25rem
    height: 3rem
    appearance: none
    border-radius: 0.375rem
    background-color: #525252
    box-shadow: 0 10px 15px -3px rgb(0 0 0 / 0.1)
    border: 2px solid #737373
</style>
