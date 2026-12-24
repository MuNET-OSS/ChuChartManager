<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { TextInput, TransitionVertical } from '@munet/ui'
import { locale } from '@/locales'
import type {
  AppleChuConfigState,
  AppleChuEnvironment,
  AppleChuSchema,
  MetaCard,
  MetaEntry,
} from '@/client/mod'
import ModField from './ModField.vue'

const props = defineProps<{
  schema: AppleChuSchema
  state: AppleChuConfigState
  values: Record<string, unknown>
  environment: AppleChuEnvironment
  aimeCard: string
}>()

const emit = defineEmits<{
  'update:value': [path: string, value: unknown]
  'update:aimeCard': [card: string]
  'refresh-environment': []
  'recording-change': [recording: boolean]
}>()

const { t } = useI18n()
const language = computed(() => (locale.value.startsWith('zh') ? 'zh' : 'en'))
const selectedPageId = ref(props.schema.pages[0]?.id ?? '')
const search = ref('')
const expandedCards = reactive<Record<string, boolean>>({})

const pageIcons: Record<string, string> = {
  server: 'i-mdi-server-network-outline',
  cabinet: 'i-mdi-desktop-tower',
  input: 'i-mdi-controller-classic-outline',
  display: 'i-mdi-monitor',
  audio: 'i-mdi-volume-high',
  gameplay: 'i-mdi-gamepad-variant-outline',
  unlocker: 'i-mdi-lock-open-variant-outline',
  debug: 'i-mdi-bug-outline',
  advanced: 'i-mdi-tune-variant',
  do_not_disable: 'i-mdi-shield-alert-outline',
}

function getPageIcon(pageId: string): string {
  return pageIcons[pageId] ?? 'i-mdi-cog-outline'
}

const entriesByPath = computed(() => {
  const map = new Map<string, { sectionId: string; entry: MetaEntry }>()
  for (const section of props.schema.sections) {
    for (const entry of section.entries) {
      map.set(`${section.id}.${entry.key}`, { sectionId: section.id, entry })
    }
  }
  return map
})

const sectionsById = computed(() => new Map(props.schema.sections.map(s => [s.id, s])))

const selectedPage = computed(() =>
  props.schema.pages.find(p => p.id === selectedPageId.value) ?? props.schema.pages[0],
)

const errors = computed(() => props.state.diagnostics.filter(d => d.level === 'error'))
const warnings = computed(() => props.state.diagnostics.filter(d => d.level === 'warning'))

function getCardFields(card: MetaCard): string[] {
  if (card.fields?.length) return card.fields
  if (card.section) {
    const sec = sectionsById.value.get(card.section)
    if (sec) return sec.entries.map(e => `${sec.id}.${e.key}`)
  }
  return []
}

function isEntryDisabled(entry: MetaEntry): boolean {
  if (!entry.enabledWhen) return false
  return props.values[entry.enabledWhen.path] !== entry.enabledWhen.equals
}

function cardKey(pageId: string, card: MetaCard, idx: number): string {
  return `${pageId}:${card.section ?? idx}`
}

function toggleCard(key: string) {
  expandedCards[key] = !expandedCards[key]
}

const searchResults = computed(() => {
  const q = search.value.trim().toLowerCase()
  if (!q) return []
  const hits: { path: string; entry: MetaEntry }[] = []
  for (const section of props.schema.sections) {
    for (const entry of section.entries) {
      // ChuniIo32/64 已内联在 Cabinet.Controller 的 split 模式中编辑，避免搜索结果重复
      if (section.id === 'Cabinet' && (entry.key === 'ChuniIo32' || entry.key === 'ChuniIo64'))
        continue
      const path = `${section.id}.${entry.key}`
      const text = [
        path,
        entry.key,
        entry.label?.zh ?? '',
        entry.label?.en ?? '',
        entry.description?.zh ?? '',
        entry.description?.en ?? '',
        entry.comment ?? '',
      ].join(' ').toLowerCase()
      if (text.includes(q))
        hits.push({ path, entry })
    }
  }
  return hits
})
</script>

<template>
  <div class="configurator-layout">
    <aside class="nav-panel cst">
      <div
        v-for="page in schema.pages"
        :key="page.id"
        class="nav-item"
        :class="{ active: selectedPage?.id === page.id && !search.trim() }"
        @click="selectedPageId = page.id; search = ''"
      >
        <div v-if="selectedPage?.id === page.id && !search.trim()" class="nav-indicator" />
        <span :class="getPageIcon(page.id)" class="text-4.5 shrink-0 op-85" />
        <span class="truncate">{{ page.label?.[language] || page.id }}</span>
      </div>
    </aside>

    <main class="content-area">
      <div class="content-header">
        <div class="page-title">
          {{ search.trim() ? t('mods.search') : (selectedPage?.label?.[language] || selectedPage?.id) }}
        </div>
        <TextInput v-model:value="search" :placeholder="t('mods.search')" class="w-full sm:w-64" />
      </div>

      <div
        v-if="state.migratedFromV1 || state.migratedFromSegatools || errors.length || warnings.length"
        class="flex flex-col gap-2 shrink-0"
      >
        <div v-if="state.migratedFromV1" class="banner banner-info">
          <span class="i-mdi-information-outline shrink-0 text-4 mt-0.5" />
          <span>{{ t('mods.v1MigrationNotice') }}</span>
        </div>
        <div v-if="state.migratedFromSegatools" class="banner banner-info">
          <span class="i-mdi-information-outline shrink-0 text-4 mt-0.5" />
          <span>{{ t('mods.segatoolsMigrationNotice') }}</span>
        </div>
        <div v-for="(err, idx) in errors" :key="`err-${idx}`" class="banner banner-error">
          <span class="i-mdi-alert-circle-outline shrink-0 text-4 mt-0.5" />
          <span>{{ err.message }}</span>
        </div>
        <div v-for="(warn, idx) in warnings" :key="`warn-${idx}`" class="banner banner-warn">
          <span class="i-mdi-alert-outline shrink-0 text-4 mt-0.5" />
          <span>{{ warn.message }}</span>
        </div>
      </div>

      <div class="of-y-auto cst flex-1 pr-1 pb-4">
        <Transition name="fade" mode="out-in">
          <div v-if="search.trim()" key="search" class="glass-card">
            <template v-if="searchResults.length">
              <div class="field-list">
                <ModField
                  v-for="item in searchResults"
                  :key="item.path"
                  :path="item.path"
                  :entry="item.entry"
                  :values="values"
                  :derived="state.derived"
                  :diagnostics="state.diagnostics"
                  :environment="environment"
                  :aime-card="aimeCard"
                  :disabled="isEntryDisabled(item.entry)"
                  @update:value="(p, v) => emit('update:value', p, v)"
                  @update:aime-card="emit('update:aimeCard', $event)"
                  @refresh-environment="emit('refresh-environment')"
                  @recording-change="emit('recording-change', $event)"
                />
              </div>
            </template>
            <div v-else class="text-sm c-ccm-text-dim py-6 text-center">{{ t('mods.noMods') }}</div>
          </div>

          <div v-else-if="selectedPage" :key="selectedPage.id" class="flex flex-col gap-3.5">
            <div
              v-for="(card, idx) in selectedPage.cards"
              :key="cardKey(selectedPage.id, card, idx)"
              class="glass-card"
            >
              <template v-if="card.collapsible">
                <button
                  type="button"
                  class="collapse-header"
                  @click="toggleCard(cardKey(selectedPage.id, card, idx))"
                >
                  <span
                    class="i-mdi-chevron-down collapse-chevron"
                    :class="{ expanded: expandedCards[cardKey(selectedPage.id, card, idx)] }"
                  />
                  <span class="font-semibold text-sm">{{ card.title?.[language] || card.section }}</span>
                  <span class="count-badge">{{ getCardFields(card).length }}</span>
                </button>
                <TransitionVertical :duration="200">
                  <div
                    v-if="expandedCards[cardKey(selectedPage.id, card, idx)]"
                    class="collapse-body"
                  >
                    <div class="field-list">
                      <template v-for="fieldPath in getCardFields(card)" :key="fieldPath">
                        <ModField
                          v-if="entriesByPath.has(fieldPath)"
                          :path="fieldPath"
                          :entry="entriesByPath.get(fieldPath)!.entry"
                          :values="values"
                          :derived="state.derived"
                          :diagnostics="state.diagnostics"
                          :environment="environment"
                          :aime-card="aimeCard"
                          :disabled="isEntryDisabled(entriesByPath.get(fieldPath)!.entry)"
                          @update:value="(p, v) => emit('update:value', p, v)"
                          @update:aime-card="emit('update:aimeCard', $event)"
                          @refresh-environment="emit('refresh-environment')"
                          @recording-change="emit('recording-change', $event)"
                        />
                      </template>
                    </div>
                  </div>
                </TransitionVertical>
              </template>

              <template v-else>
                <div v-if="card.title" class="card-title">
                  {{ card.title[language] }}
                </div>
                <div class="field-list">
                  <template v-for="fieldPath in getCardFields(card)" :key="fieldPath">
                    <ModField
                      v-if="entriesByPath.has(fieldPath)"
                      :path="fieldPath"
                      :entry="entriesByPath.get(fieldPath)!.entry"
                      :values="values"
                      :derived="state.derived"
                      :diagnostics="state.diagnostics"
                      :environment="environment"
                      :aime-card="aimeCard"
                      :disabled="isEntryDisabled(entriesByPath.get(fieldPath)!.entry)"
                      @update:value="(p, v) => emit('update:value', p, v)"
                      @update:aime-card="emit('update:aimeCard', $event)"
                      @refresh-environment="emit('refresh-environment')"
                      @recording-change="emit('recording-change', $event)"
                    />
                  </template>
                </div>
              </template>
            </div>
          </div>
        </Transition>
      </div>
    </main>
  </div>
</template>

<style lang="sass" scoped>
.configurator-layout
  display: flex
  flex-direction: column
  gap: 12px
  min-height: 0
  flex: 1

  @media (min-width: 768px)
    display: grid
    grid-template-columns: 12.5rem minmax(0, 1fr)
    gap: 14px

.nav-panel
  display: flex
  gap: 4px
  padding: 8px
  border-radius: 12px
  background: var(--ccm-glass)
  backdrop-filter: blur(12px)
  border: 1px solid var(--ccm-line)
  overflow-x: auto
  flex-shrink: 0

  @media (min-width: 768px)
    flex-direction: column
    overflow-y: auto
    overflow-x: hidden
    height: 100%

.nav-item
  position: relative
  display: flex
  align-items: center
  gap: 8px
  padding: 8px 12px
  border-radius: 8px
  font-size: 0.875rem
  color: var(--ccm-text-dim)
  cursor: pointer
  white-space: nowrap
  transition: background-color 0.2s, color 0.2s

  &:hover
    background: var(--ccm-hover)
    color: var(--ccm-text)

  &.active
    background: var(--ccm-accent-soft)
    color: var(--ccm-accent)
    font-weight: 600

.nav-indicator
  display: none

  @media (min-width: 768px)
    display: block
    position: absolute
    left: 0
    top: 7px
    bottom: 7px
    width: 3px
    border-radius: 0 3px 3px 0
    background: var(--ccm-accent)

.content-area
  display: flex
  flex-direction: column
  gap: 10px
  min-width: 0
  min-height: 0

.content-header
  display: flex
  align-items: center
  justify-content: space-between
  flex-wrap: wrap
  gap: 10px
  flex-shrink: 0

.page-title
  font-size: 1.125rem
  font-weight: 600
  color: var(--ccm-accent)

.glass-card
  padding: 16px
  border-radius: 12px
  background: var(--ccm-glass)
  backdrop-filter: blur(12px)
  border: 1px solid var(--ccm-line)
  transition: border-color 0.2s

  &:hover
    border-color: var(--ccm-line-strong)

.card-title
  font-size: 0.9375rem
  font-weight: 600
  color: var(--ccm-accent)
  margin-bottom: 12px
  padding-bottom: 8px
  border-bottom: 1px solid var(--ccm-line-subtle)

.field-list
  display: flex
  flex-direction: column

.collapse-header
  display: flex
  align-items: center
  gap: 8px
  width: 100%
  padding: 0
  border: 0
  background: transparent
  color: var(--ccm-text)
  cursor: pointer
  text-align: left

.collapse-chevron
  font-size: 1.15rem
  color: var(--ccm-text-dim)
  transition: transform 0.2s ease

  &.expanded
    transform: rotate(180deg)
    color: var(--ccm-accent)

.count-badge
  margin-left: auto
  padding: 1px 8px
  border-radius: 999px
  font-size: 0.75rem
  background: var(--ccm-surface-2)
  color: var(--ccm-text-dim)
  border: 1px solid var(--ccm-line-subtle)

.collapse-body
  margin-top: 12px
  padding-top: 12px
  border-top: 1px solid var(--ccm-line-subtle)

.banner
  display: flex
  align-items: flex-start
  gap: 8px
  padding: 8px 12px
  border-radius: 10px
  font-size: 0.8125rem
  line-height: 1.45

.banner-error
  background: var(--ccm-danger-soft)
  color: var(--ccm-danger)
  border: 1px solid color-mix(in oklch, var(--ccm-danger) 28%, transparent)

.banner-warn
  background: oklch(0.75 0.14 75 / 0.14)
  color: oklch(0.65 0.15 65)
  border: 1px solid oklch(0.75 0.14 75 / 0.32)

.banner-info
  background: var(--ccm-accent-soft)
  color: var(--ccm-accent)
  border: 1px solid color-mix(in oklch, var(--ccm-accent) 26%, transparent)
</style>
