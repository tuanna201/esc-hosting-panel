import { computed, onUnmounted, ref, watch } from 'vue';
import { Archive, ArrowUp, ChevronRight, Copy, Download, FileText, Folder, FolderOpen, History, Pencil, Plus, RefreshCw, Search, Trash2, Upload, X } from 'lucide-vue-next';
import { stateLabel } from './feedback.js';

const joinPath = (parent, name) => parent === '.' ? name : parent + '/' + name;
const parentPath = path => path.split('/').slice(0, -1).join('/') || '.';

export default {
  components: { Archive, ArrowUp, ChevronRight, Copy, Download, FileText, Folder, FolderOpen, History, Pencil, Plus, RefreshCw, Search, Trash2, Upload, X },
  props: {
    lang: String, scope: String, hostname: String, listing: Object,
    busy: Boolean, notice: String, error: String, operations: Array,
    readPath: String, readText: String, runOperation: Function, loadHistory: Function, viewResult: Function,
    cancelUpload: Function, uploadProgress: Object
  },
  emits: ['close-preview'],
  setup(props) {
    const t = (vi, en) => props.lang === 'vi' ? vi : en;
    const cache = ref({});
    const search = ref('');
    const selectedName = ref('');
    const showHistory = ref(false);
    const form = ref(null);
    const downloadLink = ref(null);
    const transferLimit = 1024 * 1024;
    const uploadLimit = 1024 * 1024 * 1024;
    const hasDestination = kind => ['rename', 'copy', 'compress', 'extract'].includes(kind);
    const path = computed(() => props.listing?.path || '.');
    const entries = computed(() => props.listing?.entries || []);
    const rows = computed(() => {
      const query = search.value.trim().toLocaleLowerCase();
      return entries.value.filter(entry => entry.name.toLocaleLowerCase().includes(query));
    });
    const selected = computed(() => entries.value.find(entry => entry.name === selectedName.value));
    const crumbs = computed(() => {
      const items = [{ name: t('Gốc website', 'Website root'), path: '.' }];
      if (path.value !== '.') {
        for (const name of path.value.split('/')) items.push({ name, path: joinPath(items.at(-1).path, name) });
      }
      return items;
    });
    const tree = computed(() => {
      const folders = [{ name: t('Gốc website', 'Website root'), path: '.', depth: 0 }];
      function append(parent, depth) {
        for (const entry of cache.value[parent] || []) {
          const child = joinPath(parent, entry.name);
          folders.push({ name: entry.name, path: child, depth });
          if (path.value === child || path.value.startsWith(child + '/')) append(child, depth + 1);
        }
      }
      append('.', 1);
      return folders;
    });
    const contentTooLarge = computed(() => form.value?.kind === 'write' &&
      new TextEncoder().encode(form.value.content).length > 1048576);
    const namingError = computed(() => {
      if (!form.value || form.value.target) return '';
      const name = form.value.name.trim();
      if (!name) return '';
      if (name.includes('/') || name.includes('\\') || name === '.' || name === '..') {
        return t('Nhập tên của một mục trong thư mục hiện tại.', 'Enter a single name in the current folder.');
      }
      if (entries.value.some(entry => entry.name.toLowerCase() === name.toLowerCase())) {
        return t('Tên này đã tồn tại trong thư mục.', 'This name already exists in the folder.');
      }
      return '';
    });
    const actionName = computed(() => ({
      mkdir: t('Thư mục mới', 'New folder'),
      upload: t('Tải tệp lên', 'Upload file'),
      copy: t('Sao chép', 'Copy'),
      compress: t('Nén ZIP', 'Create ZIP'),
      extract: t('Giải nén ZIP', 'Extract ZIP'),
      rename: t('Đổi tên hoặc di chuyển', 'Rename or move'),
      delete: t('Xóa mục đã chọn', 'Delete selected item'),
      write: form.value?.target ? t('Sửa tệp văn bản', 'Edit text file') : t('Tệp văn bản mới', 'New text file')
    })[form.value?.kind]);

    function clearDownload() {
      if (downloadLink.value) URL.revokeObjectURL(downloadLink.value.url);
      downloadLink.value = null;
    }

    onUnmounted(clearDownload);
    // Mở thư mục gốc tự động một lần cho mỗi website; lỗi thì hiện thông báo và nút thử lại.
    let autoOpened = '';
    function autoOpen() {
      if (!props.scope || props.listing || props.busy || autoOpened === props.scope) return;
      autoOpened = props.scope;
      browse('.');
    }
    watch(() => props.scope, () => {
      autoOpened = '';
      clearDownload();
      cache.value = {};
      search.value = '';
      selectedName.value = '';
      showHistory.value = false;
      form.value = null;
      autoOpen();
    });
    watch(() => props.busy, autoOpen);
    watch(() => props.listing, value => {
      if (!value) return;
      cache.value = { ...cache.value, [value.path]: value.entries.filter(entry => entry.type === 'directory') };
      if (!value.entries.some(entry => entry.name === selectedName.value)) selectedName.value = '';
    });
    watch(rows, visible => {
      if (!visible.some(entry => entry.name === selectedName.value)) selectedName.value = '';
    });
    watch(path, () => {
      selectedName.value = '';
      search.value = '';
      form.value = null;
    });

    function browse(folder) {
      if (!props.scope || props.busy) return;
      form.value = null;
      return props.runOperation('list', folder);
    }

    autoOpen();

    function open(entry) {
      if (props.busy) return;
      const target = joinPath(path.value, entry.name);
      form.value = null;
      selectedName.value = entry.name;
      return entry.type === 'directory' ? browse(target) : props.runOperation('read', target);
    }

    function begin(kind) {
      const entry = selected.value;
      const target = entry ? joinPath(path.value, entry.name) : '';
      const name = ({
        rename: target,
        copy: entry && joinPath(path.value, 'copy-' + entry.name),
        compress: target + '.zip',
        extract: target.slice(0, -4) + '-extracted'
      })[kind] || '';
      form.value = { kind, target: hasDestination(kind) || kind === 'delete' ? target : '', name, content: '', file: null };
    }

    function chooseUpload(event) {
      const file = event.target.files?.[0];
      if (form.value?.kind !== 'upload') return;
      form.value.file = file || null;
      form.value.name = file?.name || '';
    }

    async function download() {
      const entry = selected.value;
      if (!entry || entry.type !== 'file' || entry.size > transferLimit || props.busy) return;
      const scope = props.scope;
      const bytes = await props.runOperation('read', joinPath(path.value, entry.name), { download: true });
      if (!(bytes instanceof Uint8Array) || scope !== props.scope) return;
      clearDownload();
      downloadLink.value = { name: entry.name, url: URL.createObjectURL(new Blob([bytes], { type: 'application/octet-stream' })) };
    }

    function editText() {
      if (!props.readPath || props.busy) return;
      form.value = { kind: 'write', target: props.readPath, name: props.readPath, content: props.readText || '' };
    }

    async function submit() {
      if (!form.value || !props.scope || props.busy || contentTooLarge.value || namingError.value) return;
      const draft = form.value;
      const { kind, target, content, file } = draft;
      const name = form.value.name.trim();
      if (!target && !name) return;
      if (hasDestination(kind) && !name) return;
      if (kind === 'upload' && (!file || file.size > uploadLimit)) return;

      const scope = props.scope;
      const folder = path.value;
      const relativePath = target || joinPath(folder, name);
      let bytes = null;
      // Up to 1 MiB still travels inline; bigger files are sent in verified chunks by the page.
      if (kind === 'upload' && file.size <= transferLimit) {
        try { bytes = new Uint8Array(await file.arrayBuffer()); }
        catch { if (form.value === draft) form.value.uploadError = true; return; }
        if (scope !== props.scope || form.value !== draft || props.busy) return;
      }
      const success = await props.runOperation(kind, relativePath, {
        destinationPath: hasDestination(kind) ? name : null, content, bytes, file: kind === 'upload' && !bytes ? file : null
      });
      if (!success || scope !== props.scope) return;
      form.value = null;
      selectedName.value = '';
      if (kind === 'rename' || kind === 'delete') {
        const prefix = relativePath + '/';
        cache.value = Object.fromEntries(Object.entries(cache.value)
          .filter(([key]) => key !== relativePath && !key.startsWith(prefix)));
      }
      await browse(folder);
    }

    function date(value) {
      const parsed = new Date(value);
      return !value || Number.isNaN(parsed.valueOf()) ? '—' : new Intl.DateTimeFormat(props.lang === 'vi' ? 'vi-VN' : 'en',
        { dateStyle: 'short', timeStyle: 'short' }).format(parsed);
    }

    function size(entry) {
      if (entry.type === 'directory' || !Number.isFinite(entry.size)) return '—';
      return new Intl.NumberFormat(props.lang === 'vi' ? 'vi-VN' : 'en', { maximumFractionDigits: 1 })
        .format(entry.size >= 1024 ? entry.size / 1024 : entry.size) + (entry.size >= 1024 ? ' KiB' : ' B');
    }

    return { t, path, entries, rows, selected, selectedName, search, crumbs, tree, showHistory, form,
      contentTooLarge, namingError, actionName, hasDestination, transferLimit, uploadLimit, downloadLink, chooseUpload, download, browse, open, begin, editText, submit, date, size, parentPath, stateLabel };
  },
  template:`
<div class="file-manager">
  <header class="file-manager-header">
    <div><h2>{{ t('Quản lý tệp', 'File manager') }}</h2><p v-if="hostname">{{ hostname }}</p></div>
    <div class="file-manager-site"><slot></slot></div>
  </header>
  <div v-if="!scope" class="file-manager-empty">{{ t('Chọn website để mở thư mục gốc.', 'Select a website to open its root folder.') }}</div>
  <div v-else class="file-manager-layout">
    <aside class="file-manager-folders" :aria-label="t('Cây thư mục', 'Folder tree')">
      <h3>{{ t('Thư mục', 'Folders') }}</h3>
      <ul>
        <li v-for="folder in tree" :key="folder.path">
          <button type="button" class="file-manager-link" :class="{ current: listing && folder.path === path }"
            :style="{ '--folder-level': folder.depth }" :aria-current="listing && folder.path === path ? 'location' : undefined"
            :disabled="busy" @click="browse(folder.path)">
            <FolderOpen v-if="listing && folder.path === path" :size="17" aria-hidden="true" />
            <Folder v-else :size="17" aria-hidden="true" /><span>{{ folder.name }}</span>
          </button>
        </li>
      </ul>
    </aside>

    <div class="file-manager-work" :aria-busy="busy">
      <div class="file-manager-toolbar">
        <button type="button" class="file-manager-primary" :disabled="busy || !listing" @click="begin('mkdir')"><Plus :size="16" aria-hidden="true" />{{ t('Thư mục mới', 'New folder') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || !listing" @click="begin('write')"><FileText :size="16" aria-hidden="true" />{{ t('Tệp văn bản mới', 'New text file') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || !listing" @click="begin('upload')"><Upload :size="16" aria-hidden="true" />{{ t('Tải lên', 'Upload') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || selected?.type !== 'file' || selected.size > transferLimit" @click="download"><Download :size="16" aria-hidden="true" />{{ t('Tải xuống', 'Download') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || !selected" @click="begin('copy')"><Copy :size="16" aria-hidden="true" />{{ t('Sao chép', 'Copy') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || !selected" @click="begin('compress')"><Archive :size="16" aria-hidden="true" />{{ t('Nén ZIP', 'Create ZIP') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || selected?.type !== 'file' || !selected.name.toLowerCase().endsWith('.zip')" @click="begin('extract')">{{ t('Giải nén', 'Extract') }}</button>
        <button type="button" class="file-manager-control" :disabled="busy || !selected" @click="begin('rename')"><Pencil :size="16" aria-hidden="true" />{{ t('Đổi tên / Di chuyển', 'Rename / Move') }}</button>
        <button type="button" class="file-manager-control file-manager-danger" :disabled="busy || !selected" @click="begin('delete')"><Trash2 :size="16" aria-hidden="true" />{{ t('Xóa', 'Delete') }}</button>
        <button type="button" class="file-manager-control file-manager-refresh" :disabled="busy" @click="browse(path)" :aria-label="t('Tải lại thư mục', 'Reload folder')" :title="t('Tải lại thư mục', 'Reload folder')"><RefreshCw :size="16" aria-hidden="true" /></button>
      </div>

      <div class="file-manager-location">
        <nav :aria-label="t('Đường dẫn thư mục', 'Folder path')">
          <button v-if="path !== '.'" type="button" class="file-manager-link file-manager-up" :disabled="busy" @click="browse(parentPath(path))" :aria-label="t('Lên thư mục cha', 'Go to parent folder')"><ArrowUp :size="16" aria-hidden="true" /></button>
          <template v-for="(crumb, i) in crumbs" :key="crumb.path">
            <ChevronRight v-if="i" :size="14" aria-hidden="true" />
            <span v-if="listing && crumb.path === path" aria-current="location">{{ crumb.name }}</span>
            <button v-else type="button" class="file-manager-link" :disabled="busy" @click="browse(crumb.path)">{{ crumb.name }}</button>
          </template>
        </nav>
        <label class="file-manager-search"><Search :size="16" aria-hidden="true" /><input v-model="search" type="search" :disabled="!listing"
          :aria-label="t('Tìm trong thư mục', 'Find in this folder')" :placeholder="t('Tìm trong thư mục', 'Find in this folder')"></label>
      </div>

      <p v-if="notice" class="file-manager-message" role="status">{{ notice }}</p>
      <p v-if="error" class="file-manager-message file-manager-error" role="alert">{{ error }}</p>
      <p v-if="downloadLink" class="file-manager-message"><a :href="downloadLink.url" :download="downloadLink.name">{{ t('Lưu tệp xuống máy', 'Save file to your device') }} · {{ downloadLink.name }}</a></p>

      <form v-if="form" class="file-manager-editor" @submit.prevent="submit">
        <h3>{{ actionName }}</h3>
        <p v-if="form.target"><code>{{ form.target }}</code></p>
        <p v-if="form.kind === 'delete'">{{ t('Xóa tệp hoặc thư mục rỗng đã chọn khỏi website?', 'Delete the selected file or empty folder from the website?') }}</p>
        <label v-if="form.kind === 'upload'">{{ t('Chọn tệp (tối đa 1 GiB)', 'Choose file (up to 1 GiB)') }}
          <input type="file" required :disabled="busy" @change="chooseUpload">
        </label>
        <p v-if="form.kind === 'upload' && form.file?.size > uploadLimit" role="alert">{{ t('Tệp vượt quá 1 GiB.', 'File exceeds 1 GiB.') }}</p>
        <p v-if="form.kind === 'upload' && form.file?.size > transferLimit && !busy">{{ t('Tệp lớn được chia thành từng phần 4 MiB, kiểm tra SHA-256 rồi mới chuyển sang Windows Server. Giữ trang này mở đến khi hoàn tất.', 'Large files are sent in 4 MiB pieces, checked with SHA-256 and then copied to the Windows server. Keep this page open until it finishes.') }}</p>
        <progress v-if="uploadProgress" :value="uploadProgress.percent" max="100" :aria-label="t('Tiến độ tải lên', 'Upload progress')"></progress>
        <p v-if="form.uploadError" role="alert">{{ t('Không đọc được tệp đã chọn.', 'Could not read the selected file.') }}</p>
        <label v-if="form.kind !== 'delete' && form.kind !== 'upload' && !(form.kind === 'write' && form.target)">
          {{ hasDestination(form.kind) ? t('Đường dẫn đích trong gốc website', 'Destination path within the website root') : t('Tên', 'Name') }}
          <input v-model="form.name" :maxlength="form.kind === 'rename' ? 512 : 255" required :disabled="busy">
        </label>
        <label v-if="form.kind === 'write'">{{ t('Nội dung UTF-8 (tối đa 1 MiB)', 'UTF-8 text (up to 1 MiB)') }}
          <textarea v-model="form.content" rows="7" :disabled="busy"></textarea>
        </label>
        <p v-if="namingError" role="alert">{{ namingError }}</p>
        <p v-if="contentTooLarge" role="alert">{{ t('Nội dung vượt quá 1 MiB.', 'The content is larger than 1 MiB.') }}</p>
        <div class="file-manager-toolbar">
          <button type="submit" class="file-manager-primary" :class="{ 'file-manager-delete': form.kind === 'delete' }" :disabled="busy || contentTooLarge || !!namingError || (form.kind === 'upload' && (!form.file || form.file.size > uploadLimit))">{{ form.kind === 'delete' ? t('Xác nhận xóa', 'Confirm delete') : t('Lưu', 'Save') }}</button>
          <button v-if="uploadProgress" type="button" class="file-manager-control" @click="cancelUpload">{{ t('Hủy tải lên', 'Cancel upload') }}</button>
          <button type="button" class="file-manager-control" :disabled="busy" @click="form = null">{{ t('Hủy', 'Cancel') }}</button>
        </div>
      </form>

      <div v-if="!listing" class="file-manager-empty">
        <p v-if="busy" role="status">{{ t('Đang mở thư mục gốc…', 'Opening the root folder…') }}</p>
        <template v-else>
          <p v-if="error" role="alert">{{ t('Không mở được thư mục gốc của website.', 'The website root folder could not be opened.') }}</p>
          <button type="button" class="file-manager-primary" @click="browse('.')"><RefreshCw :size="16" aria-hidden="true" />{{ t('Thử lại', 'Try again') }}</button>
        </template>
      </div>
      <div v-else class="file-manager-table">
        <table>
          <thead><tr><th scope="col"><span class="file-manager-sr">{{ t('Chọn mục', 'Select item') }}</span></th><th scope="col">{{ t('Tên', 'Name') }}</th><th scope="col">{{ t('Dung lượng', 'Size') }}</th><th scope="col">{{ t('Sửa lần cuối', 'Modified') }}</th></tr></thead>
          <tbody>
            <tr v-for="entry in rows" :key="entry.name" :class="{ selected: selectedName === entry.name }">
              <td><input type="radio" name="esc-file-selection" :checked="selectedName === entry.name" :disabled="busy"
                :aria-label="t('Chọn ', 'Select ') + entry.name" @change="selectedName = entry.name"></td>
              <td><button type="button" class="file-manager-link" :disabled="busy" @click="open(entry)"><Folder v-if="entry.type === 'directory'" :size="17" aria-hidden="true" /><FileText v-else :size="17" aria-hidden="true" /><span>{{ entry.name }}</span></button></td>
              <td>{{ size(entry) }}</td><td>{{ date(entry.modifiedUtc) }}</td>
            </tr>
            <tr v-if="!rows.length"><td colspan="4" class="file-manager-empty">{{ entries.length ? t('Không tìm thấy mục phù hợp.', 'No matching items.') : t('Thư mục trống.', 'This folder is empty.') }}</td></tr>
          </tbody>
        </table>
        <div class="file-manager-count">{{ rows.length }}<span v-if="search"> / {{ entries.length }}</span> {{ t('mục', 'items') }}</div>
      </div>

      <div v-if="readPath && !form" class="file-manager-editor">
        <header><h3>{{ readPath }}</h3><div class="file-manager-toolbar"><button type="button" class="file-manager-control" :disabled="busy" @click="editText"><Pencil :size="16" aria-hidden="true" />{{ t('Sửa văn bản', 'Edit text') }}</button><button type="button" class="file-manager-control" :aria-label="t('Đóng xem trước', 'Close preview')" @click="$emit('close-preview')"><X :size="16" aria-hidden="true" /></button></div></header>
        <pre>{{ readText }}</pre>
      </div>

      <div class="file-manager-history">
        <button type="button" class="file-manager-control" :aria-expanded="showHistory" @click="showHistory = !showHistory"><History :size="16" aria-hidden="true" />{{ t('Lịch sử thao tác', 'Operation history') }}</button>
        <button v-if="showHistory" type="button" class="file-manager-link" :disabled="busy" @click="loadHistory">{{ t('Cập nhật trạng thái', 'Refresh status') }}</button>
        <div v-if="showHistory" class="file-manager-table">
          <table v-if="operations.length">
            <thead><tr><th scope="col">{{ t('Thời gian', 'Time') }}</th><th scope="col">{{ t('Thao tác', 'Operation') }}</th><th scope="col">{{ t('Đường dẫn', 'Path') }}</th><th scope="col">{{ t('Trạng thái', 'Status') }}</th><th scope="col">{{ t('Kết quả', 'Result') }}</th></tr></thead>
            <tbody><tr v-for="op in operations" :key="op.operationId"><td>{{ date(op.createdUtc) }}</td><td>{{ stateLabel(op.kind, lang) }}</td><td><code>{{ op.relativePath }}</code></td><td>{{ stateLabel(op.state, lang) }}<small v-if="op.errorCode"> · {{ op.errorCode }}</small></td><td><button v-if="op.state === 'succeeded' && (op.kind === 'list' || op.kind === 'read')" type="button" class="file-manager-link" :disabled="busy" @click="viewResult(op)">{{ t('Xem', 'View') }}</button></td></tr></tbody>
          </table>
          <p v-else class="file-manager-empty">{{ t('Chưa có thao tác.', 'No operations yet.') }}</p>
        </div>
      </div>
    </div>
  </div>
</div>`
};
