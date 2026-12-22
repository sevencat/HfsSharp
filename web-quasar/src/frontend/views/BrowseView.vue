<template>
  <q-page padding>
    <div
      class="browser-page"
      @dragenter.prevent="onDragEnter"
      @dragover.prevent
      @dragleave.prevent="onDragLeave"
      @drop.prevent="onDrop"
    >
      <div
        v-if="dragging"
        class="upload-drop-overlay"
      >
        <q-icon
          name="upload_file"
          size="64px"
        />
        <div class="text-h6 q-mt-md">{{ t('dropFiles') }}</div>
      </div>
      <q-breadcrumbs class="q-mb-md">
        <q-breadcrumbs-el
          icon="home"
          :label="t('home')"
          :to="routeForParts([])"
        />
        <q-breadcrumbs-el
          v-for="crumb in crumbs"
          :key="crumb.path"
          :label="crumb.label"
          :to="crumb.path"
        />
      </q-breadcrumbs>

      <div class="row items-center q-gutter-sm q-mb-md">
        <q-btn
          dense
          flat
          icon="arrow_upward"
          :label="t('parentFolder')"
          :disable="isRoot"
          :to="parentPath"
        />
        <div class="text-caption">{{ browsePath }}</div>
        <q-chip
          v-if="folderProps && !folderProps.can_upload"
          dense
          color="grey"
          text-color="white"
          :label="t('readOnly')"
        />
        <q-btn
          v-if="folderProps?.can_upload"
          dense
          flat
          icon="upload_file"
          :label="t('uploadFiles')"
          @click="openFilePicker"
        />
        <q-btn
          v-if="folderProps?.can_upload"
          dense
          flat
          icon="folder"
          :label="t('uploadFolder')"
          @click="openFolderPicker"
        />
        <q-btn
          v-if="folderProps?.can_upload"
          dense
          flat
          icon="create_new_folder"
          :label="t('createFolder')"
          :disable="operationBusy"
          @click="newFolder"
        />
        <input
          ref="fileInput"
          type="file"
          multiple
          class="hidden"
          @change="onFilesSelected"
        >
        <input
          ref="folderInput"
          type="file"
          webkitdirectory
          directory
          multiple
          class="hidden"
          @change="onFilesSelected"
        >
        <q-space />
        <UserPanel />
      </div>

      <q-card
        flat
        bordered
        class="q-mb-md"
      >
        <q-card-section class="row items-center q-gutter-sm">
          <q-btn-toggle
            dense
            no-caps
            :model-value="viewMode"
            :options="viewOptions"
            @update:model-value="setViewMode"
          />
          <q-select
            dense
            emit-value
            map-options
            :label="t('sortBy')"
            :model-value="sortKey"
            :options="sortOptions"
            style="min-width: 140px"
            @update:model-value="setSortKey"
          />
          <q-btn
            dense
            flat
            :icon="sortDesc ? 'sort_descending' : 'sort_ascending'"
            :label="sortDesc ? t('sortDescending') : t('sortAscending')"
            @click="sortDesc = !sortDesc"
          />
          <q-checkbox
            dense
            :label="t('showHiddenFiles')"
            :model-value="showHidden"
            @update:model-value="setShowHidden"
          />
          <q-space />
          <q-select
            dense
            :label="t('pageSize')"
            :model-value="pageSize"
            :options="pageSizeOptions"
            style="min-width: 110px"
            @update:model-value="setPageSize"
          />
          <q-input
            dense
            clearable
            :label="t('search')"
            :model-value="search"
            style="min-width: 180px"
            @update:model-value="setSearch"
          />
        </q-card-section>
      </q-card>

      <q-banner
        v-if="error"
        rounded
        class="bg-negative text-white"
      >
        {{ error }}
      </q-banner>
      <div
        v-else-if="loading"
        class="q-pa-md"
      >
        <q-spinner color="primary" size="32px" />
        <div class="text-caption q-mt-sm">{{ t('loading') }}</div>
      </div>
      <template v-else>
        <div
          v-if="filteredEntries.length === 0"
          class="text-caption text-grey"
        >
          {{ t('noData') }}
        </div>

        <q-list
          v-else-if="viewMode === 'list'"
          bordered
        >
          <q-item
            v-for="entry in pageEntries"
            :key="entry.uri"
            :clickable="entry.isFolder"
            :to="entry.isFolder ? entry.routePath : undefined"
          >
            <q-item-section avatar>
              <q-icon :name="entry.isFolder ? 'folder' : 'insert_drive_file'" />
            </q-item-section>
            <q-item-section>{{ entry.name }}</q-item-section>
            <q-item-section side>
              <div class="row items-center q-gutter-xs">
                <span class="text-caption">{{ entry.isFolder ? '' : formatSize(entry.raw.s) }}</span>
                <span
                  v-if="downloadWhere === 'list' && entry.raw.hits"
                  class="text-caption text-grey"
                >{{ entry.raw.hits }} {{ t('downloads') }}</span>
                <q-btn
                  v-if="!entry.isFolder"
                  dense
                  flat
                  round
                  icon="download"
                  :aria-label="t('download')"
                  :href="entry.downloadUrl"
                  :target="entry.target || '_self'"
                  :rel="entry.target ? 'noopener noreferrer' : undefined"
                  @click.stop
                />
                <q-btn
                  v-if="!entry.isFolder"
                  dense
                  flat
                  round
                  icon="share"
                  :aria-label="t('copyLink')"
                  @click.stop="copyLink(entry)"
                />
                <q-btn
                  dense
                  flat
                  round
                  icon="more_vert"
                  :aria-label="t('actions')"
                  :disable="operationBusy"
                  @click.stop
                >
                  <q-menu @show="onEntryMenuShow(entry)">
                    <q-list
                      dense
                      style="min-width: 180px"
                    >
                      <q-item
                        v-if="previewKindOf(entry)"
                        clickable
                        v-close-popup
                        @click.stop="openPreview(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="visibility" />
                        </q-item-section>
                        <q-item-section>{{ t('preview') }}</q-item-section>
                      </q-item>
                      <q-item
                        clickable
                        v-close-popup
                        @click.stop="openDetails(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="file_search" />
                        </q-item-section>
                        <q-item-section>{{ t('details') }}</q-item-section>
                      </q-item>
                      <q-item
                        clickable
                        v-close-popup
                        @click.stop="copyLink(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="share" />
                        </q-item-section>
                        <q-item-section>{{ t('copyLink') }}</q-item-section>
                      </q-item>
                      <q-item
                        clickable
                        v-close-popup
                        @click.stop="openQrCode(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="qr_code" />
                        </q-item-section>
                        <q-item-section>{{ t('qrCode') }}</q-item-section>
                      </q-item>
                      <q-separator />
                      <q-item
                        v-if="canManageEntry(entry)"
                        clickable
                        v-close-popup
                        @click.stop="renameEntryUi(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="edit" />
                        </q-item-section>
                        <q-item-section>{{ t('rename') }}</q-item-section>
                      </q-item>
                      <q-item
                        v-if="canManageEntry(entry)"
                        clickable
                        v-close-popup
                        @click.stop="moveEntry(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="drive_file_move" />
                        </q-item-section>
                        <q-item-section>{{ t('move') }}</q-item-section>
                      </q-item>
                      <q-item
                        v-if="canCopyEntry(entry)"
                        clickable
                        v-close-popup
                        @click.stop="copyEntry(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="content_copy" />
                        </q-item-section>
                        <q-item-section>{{ t('copy') }}</q-item-section>
                      </q-item>
                      <q-item
                        v-if="canCommentEntry"
                        clickable
                        v-close-popup
                        @click.stop="commentEntry(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="comment" />
                        </q-item-section>
                        <q-item-section>{{ t('comment') }}</q-item-section>
                      </q-item>
                      <q-item
                        v-if="canApproveEntry(entry)"
                        clickable
                        v-close-popup
                        @click.stop="openApprovalDialog(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="verified_user" />
                        </q-item-section>
                        <q-item-section>{{ t('approveUpload') }}</q-item-section>
                      </q-item>
                      <q-separator v-if="canManageEntry(entry)" />
                      <q-item
                        v-if="canManageEntry(entry)"
                        clickable
                        v-close-popup
                        @click.stop="deleteEntryUi(entry)"
                      >
                        <q-item-section avatar>
                          <q-icon name="delete" class="text-negative" />
                        </q-item-section>
                        <q-item-section class="text-negative">
                          {{ t('delete') }}
                        </q-item-section>
                      </q-item>
                    </q-list>
                  </q-menu>
                </q-btn>
              </div>
            </q-item-section>
          </q-item>
        </q-list>

        <div
          v-else
          class="row q-col-gutter-sm"
        >
          <div
            v-for="entry in pageEntries"
            :key="entry.uri"
            class="col-xs-6 col-sm-4 col-md-3 col-lg-2"
          >
            <q-item
              class="q-pa-md"
              :clickable="entry.isFolder"
              :to="entry.isFolder ? entry.routePath : undefined"
            >
              <q-item-section avatar>
                <q-icon
                  size="40px"
                  :name="entry.isFolder ? 'folder' : 'insert_drive_file'"
                />
              </q-item-section>
              <q-item-section>
                <div class="ellipsis">{{ entry.name }}</div>
                <div class="text-caption text-grey">
                  {{ entry.isFolder ? t('folder') : formatSize(entry.raw.s) }}
                </div>
                <div
                  v-if="downloadWhere === 'list' && entry.raw.hits"
                  class="text-caption text-grey"
                >
                  {{ entry.raw.hits }} {{ t('downloads') }}
                </div>
              </q-item-section>
              <q-item-section side>
                <div class="column q-gutter-xs">
                  <q-btn
                    v-if="!entry.isFolder"
                    dense
                    flat
                    round
                    icon="download"
                    :aria-label="t('download')"
                    :href="entry.downloadUrl"
                    :target="entry.target || '_self'"
                    :rel="entry.target ? 'noopener noreferrer' : undefined"
                    @click.stop
                  />
                  <q-btn
                    v-if="!entry.isFolder"
                    dense
                    flat
                    round
                    icon="share"
                    :aria-label="t('copyLink')"
                    @click.stop="copyLink(entry)"
                  />
                  <q-btn
                    dense
                    flat
                    round
                    icon="more_vert"
                    :aria-label="t('actions')"
                    :disable="operationBusy"
                    @click.stop
                  >
                    <q-menu @show="onEntryMenuShow(entry)">
                      <q-list
                        dense
                        style="min-width: 180px"
                      >
                        <q-item
                          v-if="previewKindOf(entry)"
                          clickable
                          v-close-popup
                          @click.stop="openPreview(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="visibility" />
                          </q-item-section>
                          <q-item-section>{{ t('preview') }}</q-item-section>
                        </q-item>
                        <q-item
                          clickable
                          v-close-popup
                          @click.stop="openDetails(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="file_search" />
                          </q-item-section>
                          <q-item-section>{{ t('details') }}</q-item-section>
                        </q-item>
                        <q-item
                          v-if="downloadWhere === 'menu' && entry.raw.hits"
                        >
                          <q-item-section avatar>
                            <q-icon name="download" />
                          </q-item-section>
                          <q-item-section>{{ entry.raw.hits }} {{ t('downloads') }}</q-item-section>
                        </q-item>
                        <q-item
                          v-if="approvalStates[entry.uri]?.uploader"
                        >
                          <q-item-section avatar>
                            <q-icon name="upload_file" />
                          </q-item-section>
                          <q-item-section>
                            <q-item-label>{{ approvalStates[entry.uri]?.uploader?.text }}</q-item-label>
                            <q-item-label
                              v-if="uploaderDisplay === 'tooltip' && approvalStates[entry.uri]?.uploader?.tooltip"
                              caption
                            >
                              {{ approvalStates[entry.uri]?.uploader?.tooltip }}
                            </q-item-label>
                          </q-item-section>
                        </q-item>
                        <q-item
                          clickable
                          v-close-popup
                          @click.stop="copyLink(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="share" />
                          </q-item-section>
                          <q-item-section>{{ t('copyLink') }}</q-item-section>
                        </q-item>
                        <q-item
                          clickable
                          v-close-popup
                          @click.stop="openQrCode(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="qr_code" />
                          </q-item-section>
                          <q-item-section>{{ t('qrCode') }}</q-item-section>
                        </q-item>
                        <q-separator />
                        <q-item
                          v-if="canManageEntry(entry)"
                          clickable
                          v-close-popup
                          @click.stop="renameEntryUi(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="edit" />
                          </q-item-section>
                          <q-item-section>{{ t('rename') }}</q-item-section>
                        </q-item>
                        <q-item
                          v-if="canManageEntry(entry)"
                          clickable
                          v-close-popup
                          @click.stop="moveEntry(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="drive_file_move" />
                          </q-item-section>
                          <q-item-section>{{ t('move') }}</q-item-section>
                        </q-item>
                        <q-item
                          v-if="canCopyEntry(entry)"
                          clickable
                          v-close-popup
                          @click.stop="copyEntry(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="content_copy" />
                          </q-item-section>
                          <q-item-section>{{ t('copy') }}</q-item-section>
                        </q-item>
                        <q-item
                          v-if="canCommentEntry"
                          clickable
                          v-close-popup
                          @click.stop="commentEntry(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="comment" />
                          </q-item-section>
                          <q-item-section>{{ t('comment') }}</q-item-section>
                        </q-item>
                        <q-item
                          v-if="canApproveEntry(entry)"
                          clickable
                          v-close-popup
                          @click.stop="openApprovalDialog(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="verified_user" />
                          </q-item-section>
                          <q-item-section>{{ t('approveUpload') }}</q-item-section>
                        </q-item>
                        <q-separator v-if="canManageEntry(entry)" />
                        <q-item
                          v-if="canManageEntry(entry)"
                          clickable
                          v-close-popup
                          @click.stop="deleteEntryUi(entry)"
                        >
                          <q-item-section avatar>
                            <q-icon name="delete" class="text-negative" />
                          </q-item-section>
                          <q-item-section class="text-negative">
                            {{ t('delete') }}
                          </q-item-section>
                        </q-item>
                      </q-list>
                    </q-menu>
                  </q-btn>
                </div>
              </q-item-section>
            </q-item>
          </div>
        </div>

        <div class="row items-center justify-center q-gutter-sm q-mt-md">
          <q-pagination
            :model-value="page"
            :max="pageCount"
            :max-pages="7"
            boundary-numbers
            direction-links
            @update:model-value="setPage"
          />
          <span class="text-caption">{{ pageEntries.length }} / {{ filteredEntries.length }}</span>
        </div>
      </template>
    </div>

    <q-dialog v-model="uploadDialogOpen">
      <q-card style="min-width: 460px; max-width: 720px">
        <q-card-section class="row items-center q-gutter-sm">
          <div class="text-h6">{{ t('uploadQueue') }}</div>
          <q-space />
          <q-btn
            dense
            flat
            round
            icon="close"
            v-close-popup
          />
        </q-card-section>
        <q-card-section>
          <div class="row items-center q-gutter-sm q-mb-md">
            <q-select
              dense
              emit-value
              map-options
              :label="t('uploadOnExisting')"
              :model-value="uploadExisting"
              :options="existingOptions"
              style="min-width: 140px"
              @update:model-value="setUploadExisting"
            />
            <q-input
              v-model="uploadComment"
              dense
              clearable
              :label="t('uploadComment')"
              class="col"
            />
          </div>
          <div
            v-if="uploadSnapshot.hashing !== undefined"
            class="text-caption q-mb-xs"
          >
            {{ t('uploadHashing') }} {{ Math.round(uploadSnapshot.hashing * 100) }}%
          </div>
          <q-linear-progress
            :value="uploadSnapshot.progress"
            color="primary"
          />
          <div class="row q-gutter-md text-caption q-mt-xs">
            <span v-if="uploadSnapshot.current">
              {{ uploadSnapshot.current.path }} · {{ formatSize(uploadSnapshot.partial) }}
            </span>
            <span v-if="uploadSnapshot.speed > 0">
              {{ t('uploadSpeed') }} {{ formatSize(uploadSnapshot.speed) }}/s
            </span>
            <span v-if="uploadSnapshot.eta > 0">
              {{ t('uploadEta') }} {{ formatTime(uploadSnapshot.eta * 1000) }}
            </span>
          </div>
          <q-list
            dense
            separated
            class="q-mt-md"
          >
            <q-item
              v-for="item in uploadItems"
              :key="item.path"
            >
              <q-item-section>{{ item.path }}</q-item-section>
              <q-item-section side>
                <q-chip
                  dense
                  :color="chipColor(item.state)"
                  text-color="white"
                  :label="chipLabel(item.state)"
                />
              </q-item-section>
            </q-item>
          </q-list>
          <div
            v-for="failure in uploadSnapshot.errors"
            :key="'error-' + failure.path"
            class="text-negative text-caption q-mt-sm"
          >
            {{ failure.path }}: {{ failure.error }}
          </div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn
            flat
            :label="uploadSnapshot.paused ? t('uploadResume') : t('uploadPause')"
            @click="uploadSnapshot.paused ? uploadQueue.resume() : uploadQueue.pause()"
          />
          <q-btn
            flat
            :label="t('uploadRetry')"
            :disable="!uploadSnapshot.errors.length && !uploadSnapshot.interrupted.length"
            @click="uploadQueue.retry()"
          />
          <q-btn
            flat
            color="negative"
            :label="t('uploadCancel')"
            @click="uploadQueue.cancel()"
          />
          <q-btn
            flat
            :label="t('close')"
            v-close-popup
          />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog
      v-model="approvalDialogOpen"
      persistent
    >
      <q-card style="min-width: 360px">
        <q-card-section class="text-h6">
          {{ t('approveUpload') }}
        </q-card-section>
        <q-card-section>
          <div class="text-caption q-mb-sm">{{ approvalTarget?.name }}</div>
          <q-toggle
            v-model="approvalValue"
            :label="approvalValue ? t('approved') : t('notApproved')"
          />
        </q-card-section>
        <q-card-actions align="right">
          <q-btn
            flat
            :label="t('cancel')"
            v-close-popup
          />
          <q-btn
            flat
            color="primary"
            :label="t('ok')"
            :loading="operationBusy"
            @click="submitApproval"
          />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog
      v-model="previewDialogOpen"
      maximized
      @hide="stopPreview"
    >
      <q-card class="preview-dialog column">
        <q-card-section class="row items-center q-py-sm">
          <q-icon
            v-if="previewKindValue"
            :name="previewIcon(previewKindValue)"
            class="q-mr-sm"
          />
          <div class="text-subtitle1 ellipsis">{{ previewEntry?.name }}</div>
          <q-space />
          <q-btn
            dense
            flat
            round
            icon="open_in_new"
            :aria-label="t('openInNewTab')"
            :href="previewEntry?.downloadUrl"
            target="_blank"
            rel="noopener noreferrer"
          />
          <q-btn
            dense
            flat
            round
            icon="close"
            :aria-label="t('close')"
            v-close-popup
          />
        </q-card-section>
        <q-separator />
        <q-card-section class="preview-body flex flex-center q-pa-md col">
          <div
            v-if="previewLoading"
            class="column flex-center q-gutter-sm"
          >
            <q-spinner size="32px" />
            <div class="text-caption">{{ t('loading') }}</div>
          </div>
          <div
            v-else-if="previewError"
            class="text-negative"
          >
            {{ previewError }}
          </div>
          <img
            v-else-if="previewKindValue === 'image'"
            :src="previewEntry?.downloadUrl"
            class="preview-image"
            @load="previewLoading = false"
            @error="onPreviewMediaError"
          >
          <video
            v-else-if="previewKindValue === 'video'"
            ref="previewMedia"
            :src="previewEntry?.downloadUrl"
            class="preview-video"
            controls
            preload="metadata"
            @loadeddata="previewLoading = false"
            @error="onPreviewMediaError"
          />
          <audio
            v-else-if="previewKindValue === 'audio'"
            ref="previewMedia"
            :src="previewEntry?.downloadUrl"
            class="preview-audio"
            controls
            preload="metadata"
            @loadeddata="previewLoading = false"
            @error="onPreviewMediaError"
          />
          <iframe
            v-else-if="previewKindValue === 'pdf'"
            ref="previewFrame"
            :src="previewEntry?.downloadUrl"
            class="preview-frame"
            @load="previewLoading = false"
            @error="onPreviewMediaError"
          />
          <div
            v-else-if="previewKindValue === 'text'"
            class="column full-width"
          >
            <pre class="preview-text">{{ previewText }}</pre>
            <div
              v-if="previewTruncated"
              class="text-caption text-grey q-mt-xs"
            >
              {{ t('textPreviewLimit') }}
            </div>
          </div>
          <div
            v-else
            class="text-grey"
          >
            {{ t('noPreview') }}
          </div>
        </q-card-section>
        <q-card-section v-if="hasId3">
          <div class="text-subtitle2 q-mb-sm">{{ t('id3') }}</div>
          <div class="row q-gutter-sm">
            <q-chip
              v-for="tag in id3Chips"
              :key="tag.key"
              dense
              :label="`${t(tag.key)}: ${tag.value}`"
            />
          </div>
        </q-card-section>
      </q-card>
    </q-dialog>

    <q-dialog
      v-model="detailsDialogOpen"
      @hide="stopDetails"
    >
      <q-card style="min-width: 480px; max-width: 680px">
        <q-card-section class="row items-center q-py-sm">
          <div class="text-h6">{{ t('details') }}</div>
          <q-space />
          <q-btn
            dense
            flat
            round
            icon="close"
            :aria-label="t('close')"
            v-close-popup
          />
        </q-card-section>
        <q-separator />
        <q-card-section>
          <div
            v-if="detailsLoading"
            class="column flex-center q-gutter-sm q-py-lg"
          >
            <q-spinner size="28px" />
            <div class="text-caption">{{ t('loading') }}</div>
          </div>
          <q-list
            v-else
            dense
            separator
          >
            <q-item>
              <q-item-section>
                <q-item-label caption>{{ t('fileName') }}</q-item-label>
                <q-item-label>{{ detailsEntry?.name }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item>
              <q-item-section>
                <q-item-label caption>{{ t('filePath') }}</q-item-label>
                <q-item-label class="text-break">{{ detailsEntry?.uri }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item>
              <q-item-section>
                <q-item-label caption>{{ t('size') }}</q-item-label>
                <q-item-label>{{ formatSize(detailsEntry?.raw.s) }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item>
              <q-item-section>
                <q-item-label caption>{{ t('modified') }}</q-item-label>
                <q-item-label>{{ formatDate(detailsEntry?.raw.m) }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item>
              <q-item-section>
                <q-item-label caption>{{ t('created') }}</q-item-label>
                <q-item-label>{{ formatDate(detailsEntry?.raw.c) }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item>
              <q-item-section>
                <q-item-label caption>{{ t('comment') }}</q-item-label>
                <q-item-label>{{ detailsComment || '—' }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item v-if="detailsEntry?.raw.p">
              <q-item-section>
                <q-item-label caption>{{ t('permissions') }}</q-item-label>
                <q-item-label>{{ detailsEntry.raw.p }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item v-if="detailsAttributes.length">
              <q-item-section>
                <q-item-label caption>{{ t('attributes') }}</q-item-label>
                <q-item-label>{{ detailsAttributes.join(', ') }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-item v-if="detailsUploader">
              <q-item-section>
                <q-item-label caption>{{ t('uploader') }}</q-item-label>
                <q-item-label>
                  {{ detailsUploader.username }} ·
                  {{ detailsUploader.approved ? t('approved') : t('notApproved') }} ·
                  {{ detailsUploader.completed ? t('completed') : t('loading') }}
                </q-item-label>
              </q-item-section>
            </q-item>
            <template v-if="hasId3">
              <q-item
                v-for="tag in id3Chips"
                :key="'details-' + tag.key"
              >
                <q-item-section>
                  <q-item-label caption>{{ t(tag.key) }}</q-item-label>
                  <q-item-label>{{ tag.value }}</q-item-label>
                </q-item-section>
              </q-item>
            </template>
          </q-list>
        </q-card-section>
      </q-card>
    </q-dialog>

    <q-dialog v-model="qrDialogOpen">
      <q-card style="min-width: 320px; max-width: 420px">
        <q-card-section class="row items-center q-py-sm">
          <div class="text-h6">{{ t('qrCode') }}</div>
          <q-space />
          <q-btn
            dense
            flat
            round
            icon="close"
            :aria-label="t('close')"
            v-close-popup
          />
        </q-card-section>
        <q-separator />
        <q-card-section class="column flex-center q-gutter-sm">
          <img
            v-if="qrDataUrl"
            :src="qrDataUrl"
            :alt="t('qrCode')"
            class="qr-image"
          >
          <q-spinner
            v-else
            size="28px"
          />
          <div class="text-caption text-center full-width text-break">{{ qrUrl }}</div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn
            flat
            :label="t('copyLink')"
            @click="copyQrUrl"
          />
          <q-btn
            v-if="qrDataUrl"
            flat
            :label="t('download')"
            :href="qrDataUrl"
            :download="qrFileName"
          />
          <q-btn
            flat
            :label="t('close')"
            v-close-popup
          />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>

<style scoped>
.upload-drop-overlay {
  position: fixed;
  inset: 0;
  z-index: 3000;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  background: rgba(0, 0, 0, .55);
  color: white;
  pointer-events: none;
}

.preview-dialog {
  width: 100%;
}

.preview-body {
  min-height: 65vh;
}

.preview-image {
  max-width: 100%;
  max-height: 75vh;
  object-fit: contain;
}

.preview-video {
  max-width: 100%;
  max-height: 75vh;
}

.preview-audio {
  width: 100%;
  max-width: 640px;
}

.preview-frame {
  width: 100%;
  height: 75vh;
  border: 0;
}

.preview-text {
  width: 100%;
  max-height: 75vh;
  overflow: auto;
  margin: 0;
  white-space: pre-wrap;
  word-break: break-word;
  font-family: monospace;
  font-size: 12px;
}

.text-break {
  overflow-wrap: anywhere;
}

.qr-image {
  width: 240px;
  height: 240px;
  image-rendering: pixelated;
}
</style>

<script setup lang="ts">
import { computed, onUnmounted, reactive, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { t } from '../../admin/i18n'
import { confirmDialog, errorMessage, notifyError, notifySuccess, promptDialog } from '../../admin/ui'
import { resourceFetch } from '../../shared/api'
import { toDataURL } from 'qrcode'
import UserPanel from '../components/UserPanel.vue'
import { filePathOf, formatTime, simulateBrowserAccept, uploadQueue } from '../upload'
import type { UploadEntry, UploadOnExisting, UploadQueueState } from '../upload'
import { notificationRevision } from '../notifications'
import { preferences } from '../preferences'
import { session } from '../session'
import {
  childUri,
  copyEntries as apiCopyEntries,
  createFolder as apiCreateFolder,
  deleteEntry as apiDeleteEntry,
  entryName,
  fetchFileList,
  fileUrl,
  getFileAttr as apiGetFileAttr,
  getFileDetails as apiGetFileDetails,
  isFolderEntry,
  moveEntries as apiMoveEntries,
  renameEntry as apiRenameEntry,
  routePathToUri,
  setComment as apiSetComment,
  setUploadApproved as apiSetUploadApproved,
  uriToRoutePath,
} from '../api'
import type { FileListEntry, FolderProps } from '../api'
import { getBootstrap } from '../../shared/api'

interface BrowseEntry {
  uri: string
  name: string
  isFolder: boolean
  routePath: string
  downloadUrl: string
  target?: string
  raw: FileListEntry
}

type ViewMode = 'list' | 'grid'
type SortKey = 'name' | 'size' | 'modified' | 'type'

const route = useRoute()
const allEntries = ref<BrowseEntry[]>([])
const folderProps = ref<FolderProps | undefined>()
const loading = ref(false)
const error = ref('')
const viewMode = computed<ViewMode>({
  get: () => preferences.viewMode,
  set: value => { preferences.viewMode = value === 'grid' ? 'grid' : 'list' },
})
const sortKey = computed<SortKey>({
  get: () => preferences.sortKey,
  set: value => { preferences.sortKey = value },
})
const sortDesc = computed({
  get: () => preferences.sortDesc,
  set: value => { preferences.sortDesc = Boolean(value) },
})
const showHidden = computed({
  get: () => preferences.showHidden,
  set: value => { preferences.showHidden = Boolean(value) },
})
const pageSize = computed({
  get: () => preferences.pageSize,
  set: value => { preferences.pageSize = Number(value) > 0 ? Number(value) : 50 },
})
const search = ref('')
const page = ref(1)
let controller: AbortController | undefined

const fileInput = ref<HTMLInputElement | null>(null)
const folderInput = ref<HTMLInputElement | null>(null)
const dragging = ref(false)
let dragDepth = 0
const uploadDialogOpen = ref(false)
const uploadExisting = ref<UploadOnExisting>('rename')
const uploadComment = ref('')

interface ApprovalState {
  loading: boolean
  activeContent: boolean
  approved: boolean
  uploader?: {
    text: string
    iconOnly?: boolean
    tooltip?: string
  }
}

function pluginConfig(id: string): Record<string, unknown> | undefined {
  const plugins = getBootstrap()?.plugins as Record<string, Record<string, unknown>> | undefined
  return plugins?.[id]
}

function pluginSetting(id: string, key: string, fallback: string): string {
  const value = pluginConfig(id)?.[key]
  return typeof value === 'string' ? value : fallback
}

const downloadWhere = computed(() => pluginSetting('download-counter', 'where', 'menu'))
const uploaderDisplay = computed(() => pluginSetting('list-uploader', 'display', 'ip+user'))

const operationBusy = ref(false)
const approvalStates = reactive<Record<string, ApprovalState>>({})
const approvalDialogOpen = ref(false)
const approvalTarget = ref<BrowseEntry | undefined>()
const approvalValue = ref(false)

type PreviewKind = 'image' | 'audio' | 'video' | 'text' | 'pdf'

interface Id3Tags {
  title?: string
  artist?: string
  album?: string
  year?: string
  genre?: string
}

const previewDialogOpen = ref(false)
const previewEntry = ref<BrowseEntry | undefined>()
const previewKindValue = ref<PreviewKind | undefined>()
const previewLoading = ref(false)
const previewError = ref('')
const previewText = ref('')
const previewTruncated = ref(false)
const previewMedia = ref<HTMLMediaElement | null>(null)
const previewFrame = ref<HTMLIFrameElement | null>(null)
let previewController: AbortController | undefined
const id3Tags = ref<Id3Tags>({})

const detailsDialogOpen = ref(false)
const detailsEntry = ref<BrowseEntry | undefined>()
const detailsLoading = ref(false)
const detailsComment = ref('')
const detailsAttributes = ref<string[]>([])
const detailsUploader = ref<{
  username: string
  approved: boolean
  completed: boolean
} | null>(null)
let detailsController: AbortController | undefined

const qrDialogOpen = ref(false)
const qrUrl = ref('')
const qrDataUrl = ref('')
const qrFileName = ref('qr.png')

const id3Chips = computed(() => {
  const tags = id3Tags.value
  return [
    { key: 'title', value: tags.title },
    { key: 'artist', value: tags.artist },
    { key: 'album', value: tags.album },
    { key: 'year', value: tags.year },
    { key: 'genre', value: tags.genre },
  ].filter((tag): tag is { key: string, value: string } => Boolean(tag.value))
})
const hasId3 = computed(() => id3Chips.value.length > 0)

function copyUploadState(source: UploadQueueState): UploadQueueState {
  return {
    ...source,
    queue: [...source.queue],
    done: [...source.done],
    errors: [...source.errors],
    interrupted: [...source.interrupted],
  }
}
const uploadSnapshot = ref<UploadQueueState>(copyUploadState(uploadQueue.state))
const stopUploadSubscription = uploadQueue.subscribe(() => {
  uploadSnapshot.value = copyUploadState(uploadQueue.state)
})

type UploadChipState = 'queued' | 'uploading' | 'done' | 'error' | 'interrupted'
interface UploadViewItem { path: string, state: UploadChipState }

const uploadItems = computed<UploadViewItem[]>(() => {
  const state = uploadSnapshot.value
  return [
    ...state.queue.map(entry => ({
      path: entry.path,
      state: entry === state.current ? 'uploading' as const : 'queued' as const,
    })),
    ...state.done.map(entry => ({ path: entry.path, state: 'done' as const })),
    ...state.errors.map(entry => ({ path: entry.path, state: 'error' as const })),
    ...state.interrupted.map(entry => ({ path: entry.path, state: 'interrupted' as const })),
  ]
})

const existingOptions = computed(() => {
  const options = [
    { label: t('uploadRename'), value: 'rename' },
    { label: t('uploadSkip'), value: 'skip' },
  ]
  if (folderProps.value?.can_overwrite)
    options.splice(1, 0, { label: t('uploadOverwrite'), value: 'overwrite' })
  return options
})

function setUploadExisting(value: unknown): void {
  uploadExisting.value = value === 'skip' || value === 'overwrite' ? value : 'rename'
}

function chipColor(state: UploadChipState): string {
  if (state === 'done')
    return 'positive'
  if (state === 'error')
    return 'negative'
  if (state === 'interrupted')
    return 'warning'
  if (state === 'uploading')
    return 'primary'
  return 'grey'
}

function chipLabel(state: UploadChipState): string {
  if (state === 'done')
    return t('uploadDone')
  if (state === 'error')
    return t('uploadErrors')
  if (state === 'interrupted')
    return t('uploadInterrupted')
  if (state === 'uploading')
    return t('uploadQueue')
  return t('loading')
}

const viewOptions = computed(() => [
  { label: t('listView'), value: 'list' },
  { label: t('gridView'), value: 'grid' },
])

const sortOptions = computed(() => [
  { label: t('sortName'), value: 'name' },
  { label: t('sortSize'), value: 'size' },
  { label: t('sortModified'), value: 'modified' },
  { label: t('sortType'), value: 'type' },
])

const pageSizeOptions = [20, 50, 100, 200]

const browsePath = computed(() => {
  const raw = route.params.pathMatch
  const parts = Array.isArray(raw) ? raw : raw ? [raw] : []
  return `/${parts.map(String).join('/')}`
})

const browseParts = computed(() => browsePath.value.split('/').filter(Boolean))
const isRoot = computed(() => browseParts.value.length === 0)

function routeForParts(parts: string[]): string {
  return parts.length ? `/${parts.map(part => encodeURIComponent(part)).join('/')}/` : '/'
}

const crumbs = computed(() => browseParts.value.map((label, index) => {
  const path = routeForParts(browseParts.value.slice(0, index + 1))
  return { label, path }
}))

const parentPath = computed(() => routeForParts(browseParts.value.slice(0, -1)))

function toBrowseEntry(raw: FileListEntry, parentUri: string): BrowseEntry {
  const name = entryName(raw)
  const isFolder = isFolderEntry(raw)
  const uri = childUri(parentUri, name, isFolder)
  const downloadUrl = raw.url && raw.url.length > 0 ? raw.url : fileUrl(uri)
  return {
    uri,
    name,
    isFolder,
    routePath: uriToRoutePath(uri),
    downloadUrl,
    target: raw.target ?? undefined,
    raw,
  }
}

function formatSize(size: number | undefined): string {
  if (typeof size !== 'number')
    return ''
  if (size < 1024)
    return `${size} B`
  if (size < 1024 * 1024)
    return `${(size / 1024).toFixed(1)} KB`
  if (size < 1024 * 1024 * 1024)
    return `${(size / 1024 / 1024).toFixed(1)} MB`
  return `${(size / 1024 / 1024 / 1024).toFixed(1)} GB`
}

function toUploadEntry(file: File, prefix = ''): UploadEntry {
  const relative = filePathOf(file)
  return {
    file,
    path: prefix ? `${prefix}${relative}` : relative,
    comment: uploadComment.value || undefined,
  }
}

function openFilePicker(): void {
  fileInput.value?.click()
}

function openFolderPicker(): void {
  folderInput.value?.click()
}

function onFilesSelected(event: Event): void {
  const input = event.target as HTMLInputElement
  const entries = Array.from(input.files ?? []).map(file => toUploadEntry(file))
  input.value = ''
  enqueueUploads(entries)
}

function enqueueUploads(entries: UploadEntry[]): void {
  if (!entries.length)
    return
  if (!folderProps.value?.can_upload) {
    notifyError(new Error(t('readOnly')))
    return
  }
  const accept = folderProps.value.accept ?? undefined
  if (entries.some(entry => !simulateBrowserAccept(entry.file, accept)))
    notifyError(new Error(t('uploadFileRejected')))
  if (uploadExisting.value === 'overwrite' && !folderProps.value.can_overwrite)
    uploadExisting.value = 'rename'
  uploadQueue.enqueue(entries, routePathToUri(browsePath.value), uploadExisting.value, accept)
  uploadDialogOpen.value = true
}

async function readEntry(entry: FileSystemEntry, prefix: string): Promise<UploadEntry[]> {
  if (entry.isFile)
    return new Promise(resolve => (entry as FileSystemFileEntry).file(
      file => resolve([toUploadEntry(file, prefix)]),
      () => resolve([]),
    ))
  if (!entry.isDirectory)
    return []
  const reader = (entry as FileSystemDirectoryEntry).createReader()
  const result: UploadEntry[] = []
  for (;;) {
    const batch = await new Promise<FileSystemEntry[]>(resolve => reader.readEntries(resolve, () => resolve([])))
    if (!batch.length)
      break
    for (const child of batch)
      result.push(...await readEntry(child, `${prefix}${entry.name}/`))
  }
  return result
}

async function collectDropped(data: DataTransfer | null): Promise<UploadEntry[]> {
  if (!data)
    return []
  const items = Array.from(data.items ?? [])
  if (items.length && typeof items[0].webkitGetAsEntry === 'function') {
    const entries: UploadEntry[] = []
    for (const item of items) {
      const entry = item.webkitGetAsEntry?.()
      if (entry)
        entries.push(...await readEntry(entry, ''))
    }
    if (entries.length)
      return entries
  }
  return Array.from(data.files ?? []).map(file => toUploadEntry(file))
}

function onDragEnter(): void {
  if (!folderProps.value?.can_upload)
    return
  dragDepth++
  dragging.value = true
}

function onDragLeave(): void {
  dragDepth = Math.max(0, dragDepth - 1)
  if (!dragDepth)
    dragging.value = false
}

async function onDrop(event: DragEvent): Promise<void> {
  dragging.value = false
  dragDepth = 0
  if (!folderProps.value?.can_upload)
    return
  enqueueUploads(await collectDropped(event.dataTransfer))
}

function copyWithSelection(text: string): void {
  const area = document.createElement('textarea')
  area.value = text
  area.setAttribute('readonly', '')
  area.style.position = 'fixed'
  area.style.top = '0'
  area.style.left = '-9999px'
  document.body.appendChild(area)
  try {
    area.select()
    area.setSelectionRange(0, text.length)
    if (!document.execCommand('copy'))
      throw new Error('Copy command was rejected')
  }
  finally {
    area.remove()
  }
}

async function copyUrl(url: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(url)
  }
  catch {
    copyWithSelection(url)
  }
}

async function copyLink(entry: BrowseEntry): Promise<void> {
  try {
    await copyUrl(entry.downloadUrl)
    notifySuccess(t('linkCopied'))
  }
  catch (error) {
    notifyError(error)
  }
}

async function openQrCode(entry: BrowseEntry): Promise<void> {
  qrUrl.value = entry.downloadUrl
  qrFileName.value = `${entry.name.replace(/[\\/:*?"<>|]/g, '_') || 'qr'}.png`
  qrDataUrl.value = ''
  qrDialogOpen.value = true
  try {
    qrDataUrl.value = await toDataURL(qrUrl.value, {
      errorCorrectionLevel: 'M',
      margin: 1,
      width: 320,
    })
  }
  catch {
    qrDialogOpen.value = false
    notifyError(new Error(t('qrCodeFailed')))
  }
}

async function copyQrUrl(): Promise<void> {
  try {
    await copyUrl(qrUrl.value)
    notifySuccess(t('linkCopied'))
  }
  catch (error) {
    notifyError(error)
  }
}

function effectivePermission(
  parentAllow: boolean | undefined,
  permissions: string | undefined,
  downgrade: string,
  upgrade: string,
): boolean {
  const flags = permissions ?? ''
  if (flags.includes(upgrade))
    return true
  if (flags.includes(downgrade))
    return false
  return parentAllow === true
}

function canManageEntry(entry: BrowseEntry): boolean {
  return effectivePermission(folderProps.value?.can_delete_children, entry.raw.p, 'd', 'D')
}

function canCopyEntry(entry: BrowseEntry): boolean {
  const flags = entry.raw.p ?? ''
  return !flags.includes('R') && !flags.includes('r')
}

const canCommentEntry = computed(() =>
  folderProps.value?.can_comment === true || folderProps.value?.can_upload === true)

function canApproveEntry(entry: BrowseEntry): boolean {
  return session.isAdmin && approvalStates[entry.uri]?.activeContent === true
}

function onEntryMenuShow(entry: BrowseEntry): void {
  const wantsUploader = Boolean(pluginConfig('list-uploader'))
  if (approvalStates[entry.uri] && !approvalStates[entry.uri].loading)
    return
  if (!session.isAdmin && !wantsUploader)
    return
  void loadApprovalState(entry)
}

async function loadApprovalState(entry: BrowseEntry): Promise<void> {
  approvalStates[entry.uri] = { loading: true, activeContent: false, approved: false }
  try {
    const data = await apiGetFileDetails([entry.uri])
    const detail = data.details[0]
    const active = Boolean(detail && typeof detail === 'object' && detail.activeContent)
    const uploader = detail && typeof detail === 'object' && detail.uploader
      ? {
        text: detail.uploader.text,
        iconOnly: detail.uploader.iconOnly,
        tooltip: detail.uploader.tooltip,
      }
      : undefined
    approvalStates[entry.uri] = {
      loading: false,
      activeContent: active,
      approved: Boolean(active && typeof detail === 'object' && detail.upload?.approved),
      uploader,
    }
  }
  catch {
    delete approvalStates[entry.uri]
  }
}

async function runOperation(action: () => Promise<unknown>): Promise<boolean> {
  if (operationBusy.value)
    return false
  operationBusy.value = true
  try {
    await action()
    notifySuccess(t('operationDone'))
    await load()
    return true
  }
  catch (error) {
    notifyError(error)
    return false
  }
  finally {
    operationBusy.value = false
  }
}

function folderUriFromInput(value: string): string {
  const trimmed = value.trim()
  if (!trimmed)
    throw new Error(t('destinationFolder'))
  const uri = routePathToUri(trimmed)
  return uri.endsWith('/') ? uri : `${uri}/`
}

function checkTransferResult(result: unknown): void {
  const errors = result && typeof result === 'object' && 'errors' in result
    ? (result as { errors?: unknown[] }).errors
    : undefined
  const failed = Array.isArray(errors)
    ? errors.find(status => status !== 200 && status !== 0)
    : undefined
  if (failed !== undefined)
    throw new Error(`${t('operationFailed')}: ${String(failed)}`)
}

async function newFolder(): Promise<void> {
  if (!folderProps.value?.can_upload) {
    notifyError(new Error(t('readOnly')))
    return
  }
  const name = (await promptDialog(t('folderName')))?.trim()
  if (!name)
    return
  await runOperation(() => apiCreateFolder(routePathToUri(browsePath.value), name))
}

async function renameEntryUi(entry: BrowseEntry): Promise<void> {
  if (!canManageEntry(entry)) {
    notifyError(new Error(t('operationFailed')))
    return
  }
  const name = (await promptDialog(t('newName'), entry.name))?.trim()
  if (!name || name === entry.name)
    return
  await runOperation(() => apiRenameEntry(entry.uri, name))
}

async function moveEntry(entry: BrowseEntry): Promise<void> {
  if (!canManageEntry(entry)) {
    notifyError(new Error(t('operationFailed')))
    return
  }
  const input = await promptDialog(t('destinationFolder'), browsePath.value, { title: t('move') })
  if (input === undefined)
    return
  const destination = folderUriFromInput(input)
  await runOperation(async () => checkTransferResult(await apiMoveEntries([entry.uri], destination)))
}

async function copyEntry(entry: BrowseEntry): Promise<void> {
  if (!canCopyEntry(entry)) {
    notifyError(new Error(t('operationFailed')))
    return
  }
  const input = await promptDialog(t('destinationFolder'), browsePath.value, { title: t('copy') })
  if (input === undefined)
    return
  const destination = folderUriFromInput(input)
  await runOperation(async () => checkTransferResult(await apiCopyEntries([entry.uri], destination)))
}

async function deleteEntryUi(entry: BrowseEntry): Promise<void> {
  if (!canManageEntry(entry)) {
    notifyError(new Error(t('operationFailed')))
    return
  }
  const confirmed = await confirmDialog(`${entry.name}: ${t('confirmDelete')}`, { title: t('delete') })
  if (!confirmed)
    return
  await runOperation(() => apiDeleteEntry(entry.uri))
}

async function commentEntry(entry: BrowseEntry): Promise<void> {
  if (!canCommentEntry.value) {
    notifyError(new Error(t('operationFailed')))
    return
  }
  const comment = await promptDialog(t('comment'), entry.raw.comment ?? '')
  if (comment === undefined)
    return
  await runOperation(() => apiSetComment(entry.uri, comment))
}

function openApprovalDialog(entry: BrowseEntry): void {
  if (!canApproveEntry(entry))
    return
  approvalTarget.value = entry
  approvalValue.value = approvalStates[entry.uri]?.approved ?? false
  approvalDialogOpen.value = true
}

async function submitApproval(): Promise<void> {
  const target = approvalTarget.value
  if (!target)
    return
  const succeeded = await runOperation(async () => {
    await apiSetUploadApproved(target.uri, approvalValue.value)
    await loadApprovalState(target)
  })
  if (succeeded)
    approvalDialogOpen.value = false
}

function extensionOf(entry: BrowseEntry): string {
  if (entry.isFolder)
    return ''
  const index = entry.name.lastIndexOf('.')
  return index > 0 ? entry.name.slice(index).toLowerCase() : ''
}

const previewExtensions: Record<PreviewKind, string[]> = {
  image: ['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'svg', 'avif', 'ico'],
  audio: ['mp3', 'wav', 'ogg', 'oga', 'm4a', 'flac', 'aac', 'opus'],
  video: ['mp4', 'm4v', 'webm', 'mkv', 'avi', 'mov', 'ogv'],
  text: ['txt', 'md', 'csv', 'json', 'xml', 'html', 'htm', 'css', 'js', 'ts', 'log', 'ini', 'yaml', 'yml', 'sh', 'sql'],
  pdf: ['pdf'],
}

function previewKindOf(entry: BrowseEntry): PreviewKind | undefined {
  if (entry.isFolder)
    return undefined
  const ext = extensionOf(entry).slice(1)
  if (!ext)
    return undefined
  return (Object.keys(previewExtensions) as PreviewKind[])
    .find(kind => previewExtensions[kind].includes(ext))
}

function previewIcon(kind: PreviewKind | undefined): string {
  if (kind === 'image')
    return 'file_image'
  if (kind === 'audio')
    return 'file_music'
  if (kind === 'video')
    return 'file_video'
  if (kind === 'pdf')
    return 'file_pdf'
  return 'text'
}

function formatDate(value: string | undefined): string {
  if (!value)
    return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime()))
    return value
  return date.toLocaleString()
}

function asciiAt(bytes: Uint8Array, start: number, length: number): string {
  let result = ''
  for (let i = 0; i < length; i++) {
    const code = bytes[start + i] ?? 0
    if (!code)
      break
    result += String.fromCharCode(code)
  }
  return result
}

function syncSafe(bytes: Uint8Array, offset: number): number {
  return ((bytes[offset] & 0x7f) << 21)
    | ((bytes[offset + 1] & 0x7f) << 14)
    | ((bytes[offset + 2] & 0x7f) << 7)
    | (bytes[offset + 3] & 0x7f)
}

function trimTagValue(value: string): string {
  return value.split('\0')[0].replace(/[\s\u0000]+$/g, '').trim()
}

function decodeTagText(bytes: Uint8Array, encoding: number): string {
  if (encoding === 1) {
    const bigEndian = bytes[0] === 0xfe && bytes[1] === 0xff
    return new TextDecoder(bigEndian ? 'utf-16be' : 'utf-16le').decode(bytes).replace(/^\uFEFF/, '')
  }
  if (encoding === 2) {
    try {
      return new TextDecoder('utf-16be').decode(bytes).replace(/^\uFEFF/, '')
    }
    catch {
      let result = ''
      for (let i = 0; i + 1 < bytes.length; i += 2)
        result += String.fromCharCode((bytes[i] << 8) | bytes[i + 1])
      return result.replace(/^\uFEFF/, '')
    }
  }
  return new TextDecoder('utf-8').decode(bytes)
}

const id3FrameMap: Record<string, keyof Id3Tags> = {
  TIT2: 'title',
  TT2: 'title',
  TPE1: 'artist',
  TP1: 'artist',
  TALB: 'album',
  TAL: 'album',
  TYER: 'year',
  TYE: 'year',
  TDRC: 'year',
  TCON: 'genre',
  TCO: 'genre',
}

function applyId3Frame(tags: Id3Tags, id: string, value: string): void {
  const key = id3FrameMap[id]
  if (key && !tags[key])
    tags[key] = value
}

function parseId3v2(buffer: ArrayBuffer): Id3Tags {
  const bytes = new Uint8Array(buffer)
  const tags: Id3Tags = {}
  if (bytes.length < 10 || asciiAt(bytes, 0, 3) !== 'ID3')
    return tags
  const version = bytes[3]
  const end = Math.min(bytes.length, 10 + syncSafe(bytes, 6))
  let offset = 10
  while (offset + (version === 2 ? 6 : 10) <= end) {
    const v2 = version === 2
    const id = asciiAt(bytes, offset, v2 ? 3 : 4)
    if (!id)
      break
    const frameSize = v2
      ? ((bytes[offset + 3] << 16) | (bytes[offset + 4] << 8) | bytes[offset + 5])
      : version === 4
        ? syncSafe(bytes, offset + 4)
        : (((bytes[offset + 4] << 24) | (bytes[offset + 5] << 16)
          | (bytes[offset + 6] << 8) | bytes[offset + 7]) >>> 0)
    const headerSize = v2 ? 6 : 10
    const start = offset + headerSize
    const stop = Math.min(end, start + frameSize)
    if (stop <= start || frameSize <= 0)
      break
    const compressed = v2 ? false
      : version === 3 ? Boolean(bytes[offset + 9] & 0x80)
        : Boolean(bytes[offset + 8] & 0x0c)
    if (!compressed && start < stop) {
      const encoding = bytes[start] ?? 0
      const value = trimTagValue(decodeTagText(bytes.subarray(start + 1, stop), encoding))
      applyId3Frame(tags, id, value)
    }
    offset = stop
  }
  return tags
}

function latin1At(bytes: Uint8Array, start: number, length: number): string {
  let result = ''
  for (let i = 0; i < length; i++)
    result += String.fromCharCode(bytes[start + i] ?? 0)
  return trimTagValue(result)
}

function parseId3v1(bytes: Uint8Array): Id3Tags {
  if (bytes.length < 128 || asciiAt(bytes, 0, 3) !== 'TAG')
    return {}
  return {
    title: latin1At(bytes, 3, 30),
    artist: latin1At(bytes, 33, 30),
    album: latin1At(bytes, 63, 30),
    year: latin1At(bytes, 93, 4),
    genre: `(${bytes[97] ?? 255})`,
  }
}

function mergeId3(primary: Id3Tags, fallback: Id3Tags): Id3Tags {
  return {
    title: primary.title || fallback.title,
    artist: primary.artist || fallback.artist,
    album: primary.album || fallback.album,
    year: primary.year || fallback.year,
    genre: primary.genre || fallback.genre,
  }
}

async function loadId3(entry: BrowseEntry, signal: AbortSignal): Promise<void> {
  try {
    const [head, tail] = await Promise.all([
      resourceFetch(entry.uri, { headers: { Range: 'bytes=0-262143' }, signal }),
      resourceFetch(entry.uri, { headers: { Range: 'bytes=-128' }, signal }),
    ])
    if (signal.aborted)
      return
    const headBytes = head.ok ? await head.arrayBuffer() : new ArrayBuffer(0)
    const tailBytes = tail.ok ? new Uint8Array(await tail.arrayBuffer()) : new Uint8Array()
    if (signal.aborted)
      return
    id3Tags.value = mergeId3(parseId3v2(headBytes), parseId3v1(tailBytes))
  }
  catch {
    if (!signal.aborted)
      id3Tags.value = {}
  }
}

async function loadTextPreview(entry: BrowseEntry, signal: AbortSignal): Promise<void> {
  try {
    const response = await resourceFetch(entry.uri, {
      headers: { Range: 'bytes=0-524287' },
      signal,
    })
    if (!response.ok)
      throw new Error(`${t('previewFailed')}: ${response.status}`)
    const bytes = await response.arrayBuffer()
    if (signal.aborted)
      return
    previewText.value = new TextDecoder().decode(bytes)
    const contentRange = response.headers.get('content-range') ?? ''
    const total = Number(contentRange.split('/').pop())
    previewTruncated.value = Number.isFinite(total) && total > bytes.byteLength
  }
  catch (error) {
    if (!signal.aborted)
      previewError.value = errorMessage(error)
  }
  finally {
    if (!signal.aborted)
      previewLoading.value = false
  }
}

function stopPreview(): void {
  previewController?.abort()
  previewController = undefined
  const media = previewMedia.value
  if (media) {
    media.pause()
    media.removeAttribute('src')
    media.load()
    previewMedia.value = null
  }
  const frame = previewFrame.value
  if (frame) {
    frame.removeAttribute('src')
    previewFrame.value = null
  }
}

function stopDetails(): void {
  detailsController?.abort()
  detailsController = undefined
}

function onPreviewMediaError(): void {
  previewLoading.value = false
  previewError.value = t('previewFailed')
}

function openPreview(entry: BrowseEntry): void {
  stopPreview()
  const kind = previewKindOf(entry)
  if (!kind) {
    notifyError(new Error(t('noPreview')))
    return
  }
  previewEntry.value = entry
  previewKindValue.value = kind
  previewLoading.value = true
  previewError.value = ''
  previewText.value = ''
  previewTruncated.value = false
  id3Tags.value = {}
  previewDialogOpen.value = true
  previewController = new AbortController()
  const signal = previewController.signal
  if (kind === 'text')
    void loadTextPreview(entry, signal)
  if (kind === 'audio')
    void loadId3(entry, signal)
}

function openDetails(entry: BrowseEntry): void {
  stopDetails()
  detailsEntry.value = entry
  detailsComment.value = entry.raw.comment ?? ''
  detailsAttributes.value = []
  detailsUploader.value = null
  detailsLoading.value = true
  id3Tags.value = {}
  detailsDialogOpen.value = true
  detailsController = new AbortController()
  const signal = detailsController.signal
  void (async () => {
    try {
      const attributes = await apiGetFileAttr(entry.uri)
      if (signal.aborted)
        return
      detailsComment.value = attributes.comment ?? entry.raw.comment ?? ''
      detailsAttributes.value = attributes.attributes ?? []
      detailsUploader.value = attributes.uploader ?? null
    }
    catch (error) {
      if (!signal.aborted)
        notifyError(error)
    }
    finally {
      if (!signal.aborted)
        detailsLoading.value = false
    }
  })()
  if (previewKindOf(entry) === 'audio')
    void loadId3(entry, signal)
}

function timeOf(entry: BrowseEntry): number {
  const value = Date.parse(entry.raw.m ?? '')
  return Number.isNaN(value) ? 0 : value
}

const needle = computed(() => search.value.trim().toLowerCase())

const filteredEntries = computed(() => allEntries.value.filter(entry => {
  if (!showHidden.value && entry.name.startsWith('.'))
    return false
  return !needle.value || entry.name.toLowerCase().includes(needle.value)
}))

const sortedEntries = computed(() => {
  const direction = sortDesc.value ? -1 : 1
  const nameCompare = (a: BrowseEntry, b: BrowseEntry) =>
    a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: 'base' })
  return filteredEntries.value.slice().sort((a, b) => {
    if (a.isFolder !== b.isFolder)
      return a.isFolder ? -1 : 1
    let result = 0
    if (sortKey.value === 'size')
      result = (a.raw.s ?? 0) - (b.raw.s ?? 0)
    else if (sortKey.value === 'modified')
      result = timeOf(a) - timeOf(b)
    else if (sortKey.value === 'type')
      result = extensionOf(a).localeCompare(extensionOf(b))
    else
      result = nameCompare(a, b)
    return result === 0 ? nameCompare(a, b) * direction : result * direction
  })
})

const pageCount = computed(() => Math.max(1, Math.ceil(sortedEntries.value.length / pageSize.value)))

const pageEntries = computed(() => sortedEntries.value.slice(
  (page.value - 1) * pageSize.value,
  page.value * pageSize.value,
))

function setViewMode(value: unknown): void {
  viewMode.value = value === 'grid' ? 'grid' : 'list'
}

function setSortKey(value: unknown): void {
  if (value === 'size' || value === 'modified' || value === 'type')
    sortKey.value = value
  else
    sortKey.value = 'name'
}

function setShowHidden(value: unknown): void {
  showHidden.value = Boolean(value)
}

function setSearch(value: unknown): void {
  search.value = value === null || value === undefined ? '' : String(value)
}

function setPageSize(value: unknown): void {
  const size = Number(value)
  pageSize.value = Number.isFinite(size) && size > 0 ? size : 50
}

function setPage(value: unknown): void {
  const next = Number(value)
  page.value = Number.isFinite(next) ? Math.min(Math.max(1, next), pageCount.value) : 1
}

watch([search, showHidden, sortKey, sortDesc, pageSize], () => {
  page.value = 1
})

async function load(): Promise<void> {
  controller?.abort()
  controller = new AbortController()
  const signal = controller.signal
  loading.value = true
  error.value = ''
  allEntries.value = []
  folderProps.value = undefined
  page.value = 1
  try {
    const data = await fetchFileList(browsePath.value, {}, signal)
    if (signal.aborted)
      return
    const parentUri = routePathToUri(browsePath.value)
    folderProps.value = data
    allEntries.value = data.list.map(raw => toBrowseEntry(raw, parentUri))
  }
  catch (cause) {
    if (signal.aborted)
      return
    error.value = `${t('loadFailed')}: ${errorMessage(cause)}`
  }
  finally {
    if (!signal.aborted)
      loading.value = false
  }
}

watch(browsePath, () => { void load() }, { immediate: true })
watch(() => session.revision, () => { void load() })
watch(() => uploadSnapshot.value.done.length, (now, before) => {
  if (now > before)
    void load()
})
watch(notificationRevision, () => { void load() })
onUnmounted(() => {
  controller?.abort()
  stopPreview()
  stopDetails()
  stopUploadSubscription()
})
</script>
