import { computed, defineComponent, onMounted, ref } from "vue";
import { Button, CheckBox, Modal, NumberInput, Select, TextInput, showTransactionalDialog } from "@munet/ui";
import { getAllGenres, addGenre, editGenre, deleteGenre, type GenreItem } from "@/api/genre";
import { getAllReleaseTags, addReleaseTag, editReleaseTag, deleteReleaseTag, type ReleaseTagItem } from "@/api/releaseTag";
import { getOptionDirs, type OptionDirInfo } from "@/api/option";
import { notifyGenreChanged, notifyReleaseTagChanged } from "@/store/refs";
import { useI18n } from 'vue-i18n';

type EditType = 'genre' | 'releaseTag';

export default defineComponent({
  setup() {
    const { t } = useI18n();
    const genres = ref<GenreItem[]>([]);
    const releaseTags = ref<ReleaseTagItem[]>([]);
    const optionDirs = ref<OptionDirInfo[]>([]);
    const showBuiltIn = ref(true);
    const activeTab = ref<EditType>('genre');
    const editingId = ref(-1);
    const showCreate = ref(false);
    const newId = ref(0);
    const newAssetDir = ref('');
    const deleteLoad = ref(false);
    const confirmDeleteId = ref(-1);

    const load = async () => {
      const [g, r, o] = await Promise.all([getAllGenres(), getAllReleaseTags(), getOptionDirs()]);
      genres.value = g;
      releaseTags.value = r;
      optionDirs.value = o;
    };
    onMounted(load);

    const list = computed(() =>
      showBuiltIn.value ? genres.value : genres.value.filter(it => it.isCustom)
    );

    const releaseTagList = computed(() =>
      showBuiltIn.value ? releaseTags.value : releaseTags.value.filter(it => it.isCustom)
    );

    const existingIds = computed(() => new Set(genres.value.map(g => g.id)));
    const existingReleaseTagIds = computed(() => new Set(releaseTags.value.map(g => g.id)));

    const openCreate = () => {
      newAssetDir.value = optionDirs.value.find(o => o.dirName !== 'A000')?.dirName || '';
      const ids = activeTab.value === 'genre' ? genres.value.map(g => g.id) : releaseTags.value.map(g => g.id);
      const start = activeTab.value === 'genre' ? 100 : 20;
      for (let i = start; i < 1000; i++) { if (ids.includes(i)) continue; newId.value = i; break; }
      showCreate.value = true;
    };

    const doCreate = async () => {
      if (activeTab.value === 'genre' && existingIds.value.has(newId.value)) {
        showTransactionalDialog(t('common.error'), t('genre.idConflict'), undefined, true);
        return;
      }
      if (activeTab.value === 'releaseTag' && existingReleaseTagIds.value.has(newId.value)) {
        showTransactionalDialog(t('common.error'), t('releaseTag.idConflict'), undefined, true);
        return;
      }
      if (!newAssetDir.value) {
        showTransactionalDialog(t('common.error'), 'Opt 不能为空', undefined, true);
        return;
      }
      try {
        if (activeTab.value === 'genre') {
          await addGenre({ id: newId.value, assetDir: newAssetDir.value, name: 'New Genre' });
          notifyGenreChanged();
        } else {
          await addReleaseTag({ id: newId.value, assetDir: newAssetDir.value });
          notifyReleaseTagChanged();
        }
        showCreate.value = false;
        editingId.value = newId.value;
        await load();
      } catch (e: unknown) {
        showTransactionalDialog(t('common.error'), getErrorMessage(e), undefined, true);
      }
    };

    const saveGenre = async (g: GenreItem) => {
      editingId.value = -1;
      try {
        await editGenre(g.id, { name: g.name, colorR: g.colorR, colorG: g.colorG, colorB: g.colorB });
        await load();
        notifyGenreChanged();
      } catch (e: unknown) {
        showTransactionalDialog(t('common.error'), getErrorMessage(e), undefined, true);
      }
    };

    const saveReleaseTag = async (tag: ReleaseTagItem) => {
      editingId.value = -1;
      try {
        await editReleaseTag(tag.id, { versionStr: tag.versionStr, titleName: tag.titleName });
        await load();
        notifyReleaseTagChanged();
      } catch (e: unknown) {
        showTransactionalDialog(t('common.error'), getErrorMessage(e), undefined, true);
      }
    };

    const del = async (id: number) => {
      deleteLoad.value = true;
      try {
        if (activeTab.value === 'genre') {
          await deleteGenre(id);
          notifyGenreChanged();
        } else {
          await deleteReleaseTag(id);
          notifyReleaseTagChanged();
        }
        editingId.value = -1;
        await load();
      }
      catch (e: unknown) { showTransactionalDialog(t('common.error'), getErrorMessage(e), undefined, true); }
      finally { deleteLoad.value = false; }
    };

    return () => (
      <div class="flex flex-col h-full of-hidden">
        <div class="flex gap-3 items-center px-5 py-3.5 border-b border-solid border-ccm-line bg-ccm-surface shrink-0 flex-wrap">
          <div class="flex gap-1.5">
            <div
              role="button"
              class={[
                'flex items-center gap-1.5 px-3.5 py-1.5 rounded-lg text-sm font-medium border border-solid transition-all cursor-pointer select-none',
                activeTab.value === 'genre'
                  ? 'bg-ccm-accent-soft border-ccm-accent text-ccm-accent'
                  : 'bg-transparent border-ccm-line-strong text-ccm-dim hover:bg-ccm-hover',
              ]}
              onClick={() => { activeTab.value = 'genre'; editingId.value = -1; confirmDeleteId.value = -1; }}
            >
              <span class="i-mdi-tag-multiple text-4" />
              {t('genre.management')}
            </div>
            <div
              role="button"
              class={[
                'flex items-center gap-1.5 px-3.5 py-1.5 rounded-lg text-sm font-medium border border-solid transition-all cursor-pointer select-none',
                activeTab.value === 'releaseTag'
                  ? 'bg-ccm-accent-soft border-ccm-accent text-ccm-accent'
                  : 'bg-transparent border-ccm-line-strong text-ccm-dim hover:bg-ccm-hover',
              ]}
              onClick={() => { activeTab.value = 'releaseTag'; editingId.value = -1; confirmDeleteId.value = -1; }}
            >
              <span class="i-mdi-tag-text-outline text-4" />
              {t('releaseTag.management')}
            </div>
          </div>
          <div class="grow-1" />
          <CheckBox v-model:value={showBuiltIn.value}>{t('genre.showBuiltIn')}</CheckBox>
          <Button onClick={openCreate}>
            <span class="i-mdi-plus text-4.5 mr-1" />
            {t('common.create')}
          </Button>
        </div>

        <div class="of-y-auto cst flex-1 min-h-0 p-5">
          <div class="flex flex-col gap-2 max-w-5xl mx-auto">
            {activeTab.value === 'genre' && (
              list.value.length === 0 ? (
                <div class="text-center op-45 py-12">{t('genre.empty')}</div>
              ) : list.value.map(it => {
                const isEditing = editingId.value === it.id && it.isCustom;
                const disabled = editingId.value >= 0 && editingId.value !== it.id;
                const isConfirming = confirmDeleteId.value === it.id;

                return (
                  <div
                    key={it.id}
                    class={[
                      'rounded-xl px-4 py-2.5 border border-solid transition-all',
                      isEditing
                        ? 'bg-ccm-surface border-ccm-accent/60'
                        : 'bg-ccm-glass border-ccm-line-subtle hover:border-ccm-line-strong',
                      disabled ? 'op-35' : '',
                    ]}
                  >
                    <div class="grid cols-[11em_1fr_7.5em] items-center gap-4">
                      <div class="flex items-center gap-1.5 text-sm font-mono text-ccm-dim">
                        <span class="font-semibold text-ccm-text">{it.id}</span>
                        <span class="op-50">@</span>
                        <span class="truncate">{it.assetDir}</span>
                      </div>

                      <TextInput v-model:value={it.name} disabled={!isEditing} />

                      {it.isCustom ? (
                        isEditing ? (
                          <Button variant="primary" onClick={() => saveGenre(it)}>
                            <span class="i-material-symbols-done text-5" />
                          </Button>
                        ) : isConfirming ? (
                          <div onMouseleave={() => confirmDeleteId.value = -1}>
                            <Button class="w-full" danger={!deleteLoad.value} variant="secondary"
                              onClick={() => del(it.id)} ing={deleteLoad.value}>
                              {!deleteLoad.value && <span class="i-material-symbols-delete-outline text-5" />}
                            </Button>
                          </div>
                        ) : (
                          <div class="flex gap-2">
                            <Button class="w-0 grow-1" variant="secondary" onClick={() => editingId.value = it.id}>
                              <span class="i-material-symbols-edit text-5" />
                            </Button>
                            <Button class="w-0 grow-1" variant="secondary" onClick={() => confirmDeleteId.value = it.id}>
                              <span class="i-material-symbols-delete-outline text-5" />
                            </Button>
                          </div>
                        )
                      ) : (
                        <div class="flex items-center justify-center gap-1 text-xs text-ccm-faint">
                          <span class="i-material-symbols-lock-outline text-4.5" />
                          <span>{t('genre.builtIn')}</span>
                        </div>
                      )}
                    </div>
                  </div>
                );
              })
            )}
            {activeTab.value === 'releaseTag' && releaseTagList.value.map(it => {
              const isEditing = editingId.value === it.id && it.isCustom;
              const disabled = editingId.value >= 0 && editingId.value !== it.id;
              const isConfirming = confirmDeleteId.value === it.id;

              return (
                <div
                  key={it.id}
                  class={[
                    'rounded-xl px-4 py-2.5 border border-solid transition-all',
                    isEditing
                      ? 'bg-ccm-surface border-ccm-accent/60'
                      : 'bg-ccm-glass border-ccm-line-subtle hover:border-ccm-line-strong',
                    disabled ? 'op-35' : '',
                  ]}
                >
                  <div class="grid cols-[11em_1fr_1fr_7.5em] items-center gap-4">
                    <div class="flex items-center gap-1.5 text-sm font-mono text-ccm-dim">
                      <span class="font-semibold text-ccm-text">{it.id}</span>
                      <span class="op-50">@</span>
                      <span class="truncate">{it.assetDir}</span>
                    </div>
                    <TextInput v-model:value={it.versionStr} disabled={!isEditing} />
                    <TextInput v-model:value={it.titleName} disabled={!isEditing} />

                    {it.isCustom ? (
                      isEditing ? (
                        <Button variant="primary" onClick={() => saveReleaseTag(it)}>
                          <span class="i-material-symbols-done text-5" />
                        </Button>
                      ) : isConfirming ? (
                        <div onMouseleave={() => confirmDeleteId.value = -1}>
                          <Button class="w-full" danger={!deleteLoad.value} variant="secondary"
                            onClick={() => del(it.id)} ing={deleteLoad.value}>
                            {!deleteLoad.value && <span class="i-material-symbols-delete-outline text-5" />}
                          </Button>
                        </div>
                      ) : (
                        <div class="flex gap-2">
                          <Button class="w-0 grow-1" variant="secondary" onClick={() => editingId.value = it.id}>
                            <span class="i-material-symbols-edit text-5" />
                          </Button>
                          <Button class="w-0 grow-1" variant="secondary" onClick={() => confirmDeleteId.value = it.id}>
                            <span class="i-material-symbols-delete-outline text-5" />
                          </Button>
                        </div>
                      )
                    ) : (
                      <div class="flex items-center justify-center gap-1 text-xs text-ccm-faint">
                        <span class="i-material-symbols-lock-outline text-4.5" />
                        <span>{t('genre.builtIn')}</span>
                      </div>
                    )}
                  </div>
                </div>
              );
            })}
          </div>
        </div>

        <Modal show={showCreate.value} onUpdateShow={(v: boolean) => showCreate.value = v}
          title={`${t('common.create')}${activeTab.value === 'genre' ? t('genre.management') : t('releaseTag.management')}`} width="min(30vw,25em)">
          {{
            default: () => (
              <div class="flex flex-col gap-3">
                <div>
                  <div class="ml-1 text-sm text-ccm-dim mb-1">ID</div>
                  <NumberInput v-model:value={newId.value} class="w-full" min={1} />
                </div>
                <div>
                  <div class="ml-1 text-sm text-ccm-dim mb-1">Opt</div>
                  <Select
                    v-model:value={newAssetDir.value}
                    options={optionDirs.value.filter(o => o.dirName !== 'A000').map(o => ({ label: o.dirName, value: o.dirName }))}
                  />
                </div>
              </div>
            ),
            actions: () => <Button onClick={doCreate}>{t('common.confirm')}</Button>,
          }}
        </Modal>
      </div>
    );
  },
});

function getErrorMessage(error: unknown): string {
  if (error instanceof Error) return error.message;
  if (typeof error === 'string') return error;
  return String(error);
}
