<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import type { StartupLoadStatus } from '@/api'

const props = defineProps<{
  phase: 'connecting' | 'scanning' | 'finalizing'
  status: StartupLoadStatus | null
}>()

const { t } = useI18n()

const progressPercent = computed(() => {
  const s = props.status
  if (!s) return null
  if (s.totalTracks > 0) {
    return Math.min(100, Math.max(0, Math.round((s.scannedCount / s.totalTracks) * 100)))
  }
  if (s.totalSources > 0) {
    return Math.min(100, Math.max(0, Math.round((s.completedSources / s.totalSources) * 100)))
  }
  return null
})

const detailText = computed(() => {
  if (props.phase === 'connecting') return t('startup.connecting')
  if (props.phase === 'finalizing') return t('startup.finalizing')

  const s = props.status
  if (!s || s.stage === 'initializing') return t('startup.initializing')
  if (s.currentSource && s.totalTracks > 0) {
    return t('startup.scanningTracks', {
      source: s.currentSource,
      scanned: Math.min(s.scannedCount, s.totalTracks),
      total: s.totalTracks,
    })
  }
  if (s.currentSource && s.totalSources > 0) {
    return t('startup.scanningSource', {
      source: s.currentSource,
      tracks: s.scannedCount,
      done: Math.min(s.completedSources + (s.state === 'loading' ? 1 : 0), s.totalSources),
      total: s.totalSources,
    })
  }
  if (s.scannedCount > 0) {
    return t('startup.scannedTracks', { tracks: s.scannedCount })
  }
  return t('startup.initializing')
})
</script>

<template>
  <div class="startup-screen">
    <div class="startup-content">
      <img src="/logo-wide.png" alt="ChuChartManager" class="startup-logo" />

      <div class="win11-ring" role="status" :aria-label="t('startup.loadingTitle')">
        <svg viewBox="0 0 48 48" class="win11-ring-svg">
          <circle class="win11-ring-track" cx="24" cy="24" r="19" />
          <circle class="win11-ring-arc" cx="24" cy="24" r="19" />
        </svg>
      </div>

      <div class="startup-title">{{ t('startup.loadingTitle') }}</div>
      <div class="startup-detail">{{ detailText }}</div>

      <div class="startup-bar-wrap" :class="{ 'is-visible': progressPercent !== null }">
        <div class="startup-bar-track">
          <div class="startup-bar-fill" :style="{ width: `${progressPercent ?? 0}%` }" />
        </div>
      </div>
    </div>
  </div>
</template>

<style lang="sass" scoped>
.startup-screen
  position: fixed
  inset: 0
  z-index: 999
  display: flex
  align-items: center
  justify-content: center
  background: var(--ccm-bg)
  color: var(--ccm-text)
  overflow: hidden

.startup-content
  display: flex
  flex-direction: column
  align-items: center
  gap: 12px
  padding: 24px
  max-width: 90vw

.startup-logo
  width: min(320px, 60vw)
  height: auto
  object-fit: contain
  margin-bottom: 18px

.win11-ring
  width: 40px
  height: 40px
  margin-bottom: 4px

.win11-ring-svg
  width: 100%
  height: 100%
  animation: win11-spin 1.8s linear infinite

.win11-ring-track
  fill: none
  stroke: var(--ccm-track)
  stroke-width: 3.5

.win11-ring-arc
  fill: none
  stroke: var(--ccm-accent)
  stroke-width: 3.5
  stroke-linecap: round
  stroke-dasharray: 1 120
  stroke-dashoffset: 0
  animation: win11-dash 1.8s cubic-bezier(0.4, 0, 0.2, 1) infinite

.startup-title
  font-size: 1rem
  font-weight: 500
  color: var(--ccm-text)

.startup-detail
  font-size: 0.82rem
  color: var(--ccm-text-dim)
  min-height: 1.25rem
  text-align: center
  font-variant-numeric: tabular-nums

.startup-bar-wrap
  width: 220px
  margin-top: 2px
  opacity: 0
  transition: opacity 0.25s ease

  &.is-visible
    opacity: 1

.startup-bar-track
  width: 100%
  height: 3px
  border-radius: 999px
  background: var(--ccm-track)
  overflow: hidden

.startup-bar-fill
  height: 100%
  border-radius: 999px
  background: var(--ccm-accent)
  transition: width 0.2s ease

@keyframes win11-spin
  0%
    transform: rotate(-90deg)
  100%
    transform: rotate(270deg)

@keyframes win11-dash
  0%
    stroke-dasharray: 4, 120
    stroke-dashoffset: 0
  50%
    stroke-dasharray: 76, 120
    stroke-dashoffset: -24
  100%
    stroke-dasharray: 4, 120
    stroke-dashoffset: -118
</style>
