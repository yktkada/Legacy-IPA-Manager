import {
  buildSearchText,
  decodeCompactRepo,
  encodeCompactRepo,
  parseDpkgStatusText,
  parsePackagesTextToRows,
  serializePackagesControl,
} from '../core/compactIndex.ts';
import { type ExportFormat, buildDownloadItems, formatBytes, formatExportText } from '../core/exportFormats.ts';
import { type GroupedPackageEntry, buildDisplayEntries, groupPackagesById } from '../core/grouping.ts';
import { isMinIosCompatible } from '../core/minIos.ts';
import { PackageIndex, type ResolutionResult, resolveDependencies } from '../core/resolver.ts';
import {
  buildDebUrl,
  buildIndexCandidateUrls,
  deriveRepoName,
  makeUniqueRepoName,
  normalizeSourceUrl,
} from '../core/sourceUrl.ts';
import { BasePackageProvider, buildPseudoPackages, cloneBuiltInTargets } from '../core/targets.ts';
import { topologicalSort } from '../core/topoSort.ts';
import { type CompactRepoFile, type PackageRow, type RepoLayout, type RepoMeta, type TargetProfile } from '../core/types.ts';
import { decodeIndexBytes } from '../data/decompress.ts';
import { clearIndexCache, loadManifest, loadRepoChunk } from '../data/indexLoader.ts';
import {
  type Lang,
  type Theme,
  applyTheme,
  loadActiveTargetId,
  loadLang,
  loadTargets,
  loadTheme,
  saveActiveTargetId,
  saveLang,
  saveTargets,
  saveTheme,
} from '../data/storage.ts';
import { type StringKey, t } from '../i18n/strings.ts';
import { VirtualList } from './virtualList.ts';

function el<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  attrs?: Record<string, string | boolean | undefined>,
  children?: Array<Node | string | null | undefined>,
): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v === undefined || v === false) continue;
      if (k === 'class') node.className = String(v);
      else if (v === true) node.setAttribute(k, '');
      else node.setAttribute(k, v);
    }
  }
  if (children) {
    for (const child of children) {
      if (child === null || child === undefined) continue;
      node.appendChild(typeof child === 'string' ? document.createTextNode(child) : child);
    }
  }
  return node;
}

async function copyToClipboard(text: string): Promise<boolean> {
  if (!text) return false;
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // fallback below
  }
  try {
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    const ok = document.execCommand('copy');
    document.body.removeChild(ta);
    return ok;
  } catch {
    return false;
  }
}

function downloadTextFile(filename: string, content: string, mime = 'text/plain;charset=utf-8'): void {
  const blob = new Blob([content], { type: mime });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  document.body.removeChild(a);
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export class CyDownloadApp {
  private readonly root: HTMLElement;
  private lang: Lang = loadLang();
  private theme: Theme = loadTheme();
  private targets: TargetProfile[] = loadTargets();
  private activeTargetId: string = loadActiveTargetId(this.targets);

  private repos = new Map<string, RepoMeta>();
  private allPackages: PackageRow[] = [];
  private packageGroups = new Map<string, PackageRow[]>();
  private filtered: GroupedPackageEntry[] = [];
  private pkgIndex: PackageIndex = new PackageIndex([], new Map());

  private searchQuery = '';
  private repoFilter = '';
  private onlyCompatible = false;
  private groupDuplicates = true;
  private loading = true;
  private loadError: string | null = null;
  private failedRepos: string[] = [];
  private loadGeneration = 0;

  private activePkg: PackageRow | null = null;
  private queueIds: string[] = [];
  private queueSet = new Set<string>();
  private pinnedTargets: Record<string, string> = {};
  private solveResult: ResolutionResult | null = null;
  private orderedInstall: readonly PackageRow[] = [];
  private topoCycles: readonly string[] = [];

  private vlist: VirtualList<GroupedPackageEntry> | null = null;
  private searchTimer: number | null = null;
  private toastTimer: number | null = null;
  private modalEl: HTMLElement | null = null;

  // Dynamic UI refs
  private listContainer!: HTMLElement;
  private statusEl!: HTMLElement;
  private detailCard!: HTMLElement;
  private queueCard!: HTMLElement;
  private repoSelect!: HTMLSelectElement;
  private deviceSelect!: HTMLSelectElement;

  constructor(root: HTMLElement) {
    this.root = root;
    applyTheme(this.theme);
    window.matchMedia?.('(prefers-color-scheme: dark)').addEventListener('change', () => {
      if (this.theme === 'system') applyTheme('system');
    });
  }

  private tr(key: StringKey, vars?: Record<string, string | number>): string {
    return t(this.lang, key, vars);
  }

  private get activeTarget(): TargetProfile {
    return this.targets.find((d) => d.id === this.activeTargetId) ?? this.targets[0];
  }

  private showToast(msg: string): void {
    document.querySelector('.toast')?.remove();
    const toast = el('div', { class: 'toast' }, [msg]);
    document.body.appendChild(toast);
    if (this.toastTimer !== null) window.clearTimeout(this.toastTimer);
    this.toastTimer = window.setTimeout(() => toast.remove(), 2200);
  }

  mount(): void {
    this.renderShell();
    void this.loadBuiltInIndex();
  }

  private renderShell(): void {
    document.documentElement.lang = this.lang === 'zh' ? 'zh-CN' : 'en';
    document.title = `${this.tr('appTitle')} — ${this.tr('appSubtitle')}`;

    const deviceSelect = el('select', { class: 'select', 'aria-label': this.tr('targetDevice') });
    this.deviceSelect = deviceSelect;
    this.refreshDeviceSelect();
    deviceSelect.addEventListener('change', () => {
      this.activeTargetId = deviceSelect.value;
      saveActiveTargetId(this.activeTargetId);
      this.applyFilter(false);
      this.reSolve();
    });

    const btnDevices = el('button', { class: 'btn', type: 'button' }, [this.tr('editDevices')]);
    btnDevices.addEventListener('click', () => this.openDeviceModal());

    const btnAddRepo = el('button', { class: 'btn', type: 'button' }, [this.tr('addRepo')]);
    btnAddRepo.addEventListener('click', () => this.openRepoModal());

    const btnExport = el('button', { class: 'btn', type: 'button' }, [this.tr('exportIndex')]);
    btnExport.addEventListener('click', () => this.openExportModal());

    const linkRelease = el(
      'a',
      {
        class: 'btn',
        href: 'https://github.com/yktkada/Legacy-IPA-Manager/releases',
        target: '_blank',
        rel: 'noopener noreferrer',
      },
      [this.tr('desktopRelease')],
    );

    const langBtn = el('button', { class: 'btn', type: 'button' }, [this.lang === 'zh' ? 'EN' : '中文']);
    langBtn.addEventListener('click', () => {
      this.lang = this.lang === 'zh' ? 'en' : 'zh';
      saveLang(this.lang);
      this.renderShell();
      this.applyFilter(false);
      this.renderDetails();
      this.renderQueue();
    });

    const themeSelect = el('select', { class: 'select', 'aria-label': 'Theme' }, [
      el('option', { value: 'system', selected: this.theme === 'system' }, [this.tr('themeSystem')]),
      el('option', { value: 'light', selected: this.theme === 'light' }, [this.tr('themeLight')]),
      el('option', { value: 'dark', selected: this.theme === 'dark' }, [this.tr('themeDark')]),
    ]);
    themeSelect.addEventListener('change', () => {
      this.theme = themeSelect.value as Theme;
      saveTheme(this.theme);
      applyTheme(this.theme);
    });

    const topbar = el('header', { class: 'topbar' }, [
      el('div', { class: 'brand' }, [el('h1', {}, [this.tr('appTitle')]), el('span', {}, [this.tr('appSubtitle')])]),
      el('div', { class: 'topbar-controls' }, [
        deviceSelect,
        btnDevices,
        btnAddRepo,
        btnExport,
        linkRelease,
        langBtn,
        themeSelect,
      ]),
    ]);

    const searchInput = el('input', {
      class: 'input search-input',
      type: 'search',
      placeholder: this.tr('searchPlaceholder'),
      value: this.searchQuery,
    }) as HTMLInputElement;
    searchInput.addEventListener('input', () => {
      if (this.searchTimer !== null) window.clearTimeout(this.searchTimer);
      this.searchTimer = window.setTimeout(() => {
        this.searchQuery = searchInput.value;
        this.applyFilter(true);
      }, 80);
    });

    const repoSelect = el('select', { class: 'select', 'aria-label': 'Repository filter' });
    this.repoSelect = repoSelect;
    this.refreshRepoSelect();
    repoSelect.addEventListener('change', () => {
      this.repoFilter = repoSelect.value;
      this.applyFilter(true);
    });

    const compatCheck = el('input', { type: 'checkbox', checked: this.onlyCompatible }) as HTMLInputElement;
    compatCheck.addEventListener('change', () => {
      this.onlyCompatible = compatCheck.checked;
      this.applyFilter(true);
    });

    const groupCheck = el('input', { type: 'checkbox', checked: this.groupDuplicates }) as HTMLInputElement;
    groupCheck.addEventListener('change', () => {
      this.groupDuplicates = groupCheck.checked;
      this.applyFilter(true);
    });

    this.statusEl = el('span', { class: 'status-pill' });

    const filterbar = el('div', { class: 'filterbar' }, [
      searchInput,
      repoSelect,
      el('label', { class: 'check-label' }, [groupCheck, el('span', {}, [this.tr('groupDuplicates')])]),
      el('label', { class: 'check-label' }, [compatCheck, el('span', {}, [this.tr('onlyCompatible')])]),
      this.statusEl,
    ]);

    const listHeader = el('div', { class: 'list-header' }, [
      el('span', {}, ['']),
      el('span', {}, [this.tr('colName')]),
      el('span', { class: 'col-hide-sm' }, [this.tr('colId')]),
      el('span', {}, [this.tr('colVersion')]),
      el('span', {}, [this.tr('colRepo')]),
      el('span', { class: 'col-hide-sm' }, [this.tr('colMinIos')]),
      el('span', { class: 'col-hide-sm cell-right' }, [this.tr('colSize')]),
    ]);

    this.listContainer = el('div', { class: 'vlist' });
    this.vlist?.destroy();
    this.vlist = new VirtualList<GroupedPackageEntry>(this.listContainer, 44, (entry) => this.renderPackageRow(entry), 8);

    const listPane = el('section', { class: 'list-pane' }, [listHeader, this.listContainer]);

    this.detailCard = el('div', { class: 'card' });
    this.queueCard = el('div', { class: 'card' });
    const sidePane = el('aside', { class: 'side-pane' }, [this.detailCard, this.queueCard]);

    const workspace = el('main', { class: 'workspace' }, [listPane, sidePane]);
    const shell = el('div', { class: 'app' }, [topbar, filterbar, workspace]);
    this.root.replaceChildren(shell);

    this.updateStatusText();
    this.renderPartialRetryButton();
    this.renderDetails();
    this.renderQueue();
  }

  private refreshDeviceSelect(): void {
    this.deviceSelect.replaceChildren(
      ...this.targets.map((d) =>
        el('option', { value: d.id, selected: d.id === this.activeTargetId }, [`${d.name} (iOS ${d.iosVersion})`]),
      ),
    );
  }

  private refreshRepoSelect(): void {
    const opts: HTMLElement[] = [
      el('option', { value: '', selected: this.repoFilter === '' }, [this.tr('allRepos')]),
    ];
    const sorted = [...this.repos.values()].sort((a, b) => a.priority - b.priority || a.name.localeCompare(b.name));
    for (const r of sorted) {
      opts.push(
        el('option', { value: r.name, selected: this.repoFilter === r.name }, [
          `${r.name} (${r.pkgCount})${r.custom ? ` [${this.tr('customBadge')}]` : ''}`,
        ]),
      );
    }
    this.repoSelect.replaceChildren(...opts);
  }

  private async loadBuiltInIndex(): Promise<void> {
    const gen = ++this.loadGeneration;
    this.loading = true;
    this.loadError = null;
    this.failedRepos = [];
    this.updateStatusText();
    try {
      const manifest = await loadManifest('./data');
      if (gen !== this.loadGeneration) return;

      const entries = [...manifest.repos].sort((a, b) => (a.bytes ?? 0) - (b.bytes ?? 0));
      const results = await Promise.allSettled(entries.map((entry) => loadRepoChunk(entry, './data')));
      if (gen !== this.loadGeneration) return;

      const nextRepos = new Map<string, RepoMeta>();
      // Preserve custom repos if reloading
      for (const [k, v] of this.repos) {
        if (v.custom) nextRepos.set(k, v);
      }
      const nextPackages = this.allPackages.filter((p) => nextRepos.has(p.repo));
      const failed: string[] = manifest.missingRepos ? [...manifest.missingRepos] : [];

      for (let i = 0; i < results.length; i++) {
        const res = results[i];
        if (res.status === 'fulfilled') {
          nextRepos.set(res.value.meta.name, res.value.meta);
          for (const pkg of res.value.packages) nextPackages.push(pkg);
        } else {
          failed.push(entries[i].name);
        }
      }

      this.repos = nextRepos;
      this.allPackages = nextPackages;
      this.failedRepos = [...new Set(failed)];
      this.loading = false;
      this.loadError =
        this.allPackages.length === 0 && this.failedRepos.length > 0
          ? this.tr('partialLoadWarn', { repos: this.failedRepos.join(', ') })
          : null;

      // W-4: rebuild index & filter once after all chunks settle (instead of 5x full rebuilds)
      this.rebuildIndex();
      this.refreshRepoSelect();
      this.applyFilter(false);
      if (this.queueIds.length > 0) this.reSolve();
      this.renderEmptyOrError();
    } catch (err) {
      if (gen !== this.loadGeneration) return;
      this.loading = false;
      this.loadError = err instanceof Error ? err.message : String(err);
      this.updateStatusText();
      this.renderEmptyOrError();
    }
  }

  private rebuildIndex(): void {
    const priorities = new Map<string, number>();
    for (const [name, meta] of this.repos) priorities.set(name, meta.priority);
    this.pkgIndex = new PackageIndex(this.allPackages, priorities);
    this.packageGroups = groupPackagesById(this.allPackages, priorities);
  }

  private updateStatusText(): void {
    if (this.loading) {
      this.statusEl.textContent = `${this.tr('loadingIndex')} (${this.allPackages.length})`;
      return;
    }
    if (this.loadError && this.allPackages.length === 0) {
      this.statusEl.textContent = `${this.tr('loadError')}: ${this.loadError}`;
      return;
    }
    const loaded = this.tr('packagesLoaded', { n: this.allPackages.length });
    const showing = this.tr('showingCount', { n: this.filtered.length });
    const warn = this.failedRepos.length > 0 ? ` · ${this.tr('partialLoadWarn', { repos: this.failedRepos.join(', ') })}` : '';
    this.statusEl.textContent = `${loaded} · ${showing}${warn}`;
  }

  private renderPartialRetryButton(): void {
    document.querySelector('.partial-retry-btn')?.remove();
    if (!this.loading && this.allPackages.length > 0 && this.failedRepos.length > 0 && this.statusEl.parentElement) {
      const retry = el('button', { class: 'btn btn-sm partial-retry-btn', type: 'button' }, [this.tr('retry')]);
      retry.addEventListener('click', () => void this.loadBuiltInIndex());
      this.statusEl.parentElement.appendChild(retry);
    }
  }

  private renderEmptyOrError(): void {
    if (!this.vlist) return;
    if (this.loadError && this.allPackages.length === 0) {
      document.querySelector('.partial-retry-btn')?.remove();
      this.vlist.setItems([], true);
      const box = el('div', { class: 'empty-state' }, [
        el('div', {}, [`${this.tr('loadError')}: ${this.loadError}`]),
      ]);
      const retry = el('button', { class: 'btn btn-primary', style: 'margin-top:10px' }, [this.tr('retry')]);
      retry.addEventListener('click', () => void this.loadBuiltInIndex());
      box.appendChild(retry);
      this.listContainer.querySelector('.vlist-viewport')?.replaceChildren(box);
      return;
    }
    this.renderPartialRetryButton();
  }

  private applyFilter(resetScroll: boolean): void {
    const query = this.searchQuery.trim().toLowerCase();
    const terms = query ? query.split(/\s+/).filter(Boolean) : [];
    const targetIos = this.activeTarget.iosVersion;

    const out = buildDisplayEntries(this.allPackages, this.packageGroups, {
      groupDuplicates: this.groupDuplicates,
      onlyCompatible: this.onlyCompatible,
      targetIos,
      repoFilter: this.repoFilter,
      terms,
    });

    this.filtered = out;
    this.vlist?.setItems(out, resetScroll);
    this.updateStatusText();
  }

  private renderPackageRow(entry: GroupedPackageEntry): HTMLElement {
    const pkg = entry.pkg;
    const inQueue = this.queueSet.has(pkg.packageId);
    const isSelected = this.activePkg?.packageId === pkg.packageId && (this.groupDuplicates || this.activePkg === pkg);
    const compat = isMinIosCompatible(pkg.minIos, this.activeTarget.iosVersion);

    const row = el('div', {
      class: `pkg-row${isSelected ? ' selected' : ''}${compat ? '' : ' incomp'}`,
    });

    const addBtn = el(
      'button',
      {
        class: `btn btn-icon${inQueue ? ' btn-primary' : ''}`,
        type: 'button',
        title: inQueue ? this.tr('removeFromQueue') : this.tr('addToQueue'),
      },
      [inQueue ? '✓' : '+'],
    );
    addBtn.addEventListener('click', (ev) => {
      ev.stopPropagation();
      this.toggleQueuePackage(pkg.packageId);
    });

    const extraCount = entry.totalVersions - 1;
    const verCell = el('div', { class: 'ver-cell' }, [
      el('span', { class: 'cell-ellipsis cell-mono', title: pkg.version }, [pkg.version]),
      this.groupDuplicates && extraCount > 0 ? el('span', { class: 'ver-more' }, [`+${extraCount}`]) : null,
    ]);

    row.appendChild(addBtn);
    row.appendChild(el('span', { class: 'cell-ellipsis', title: pkg.name }, [pkg.name]));
    row.appendChild(el('span', { class: 'cell-ellipsis cell-mono col-hide-sm', title: pkg.packageId }, [pkg.packageId]));
    row.appendChild(verCell);
    row.appendChild(el('span', { class: 'badge', title: pkg.repo }, [pkg.repo]));
    row.appendChild(
      el('span', { class: `cell-mono col-hide-sm${compat ? '' : ' badge-warn'}` }, [pkg.minIos || '—']),
    );
    row.appendChild(el('span', { class: 'cell-right col-hide-sm' }, [pkg.size > 0 ? formatBytes(pkg.size) : '—']));

    row.addEventListener('click', () => {
      this.activePkg = pkg;
      this.renderDetails();
      this.vlist?.refresh();
    });

    return row;
  }

  private toggleQueuePackage(packageId: string): void {
    if (this.queueSet.has(packageId)) {
      this.queueSet.delete(packageId);
      this.queueIds = this.queueIds.filter((x) => x !== packageId);
      delete this.pinnedTargets[packageId];
    } else {
      this.queueSet.add(packageId);
      this.queueIds = [...this.queueIds, packageId];
    }
    this.vlist?.refresh();
    this.renderDetails();
    this.reSolve();
  }

  private pinVersion(packageId: string, version: string): void {
    if (!this.queueSet.has(packageId)) {
      this.queueSet.add(packageId);
      this.queueIds = [...this.queueIds, packageId];
    }
    this.pinnedTargets[packageId] = version;
    this.vlist?.refresh();
    this.renderDetails();
    this.reSolve();
  }

  private unpinVersion(packageId: string): void {
    delete this.pinnedTargets[packageId];
    this.renderDetails();
    this.reSolve();
  }

  private reSolve(): void {
    if (this.queueIds.length === 0) {
      this.solveResult = null;
      this.orderedInstall = [];
      this.topoCycles = [];
      this.renderQueue();
      return;
    }

    const base = new BasePackageProvider(this.activeTarget);
    const hasPinned = Object.keys(this.pinnedTargets).length > 0;
    const res = resolveDependencies(
      this.pkgIndex,
      base,
      this.queueIds,
      hasPinned ? { pinnedTargets: this.pinnedTargets } : undefined,
    );
    this.solveResult = res;
    if (res.ok) {
      const sorted = topologicalSort(
        res.toDownload.map((d) => d.pkg),
        this.pkgIndex,
      );
      this.orderedInstall = sorted.ordered;
      this.topoCycles = sorted.cycles;
    } else {
      this.orderedInstall = [];
      this.topoCycles = [];
    }
    this.renderQueue();
  }

  private renderDetails(): void {
    const pkg = this.activePkg;
    if (!pkg) {
      this.detailCard.replaceChildren(
        el('div', { class: 'card-head' }, [el('h2', { class: 'card-title' }, [this.tr('detailsTitle')])]),
        el('div', { class: 'status-pill' }, [this.tr('selectPrompt')]),
      );
      return;
    }

    const inQueue = this.queueSet.has(pkg.packageId);
    const pinnedVer = this.pinnedTargets[pkg.packageId];
    const isPinnedThis = pinnedVer === pkg.version;
    const allVers = this.packageGroups.get(pkg.packageId) ?? [pkg];
    const repo = this.repos.get(pkg.repo);
    const debUrl = repo ? buildDebUrl(repo.baseUrl, pkg.filename) : pkg.filename;

    const btnToggle = el(
      'button',
      { class: `btn btn-sm${inQueue ? '' : ' btn-primary'}`, type: 'button' },
      [inQueue ? this.tr('removeFromQueue') : this.tr('addToQueue')],
    );
    btnToggle.addEventListener('click', () => this.toggleQueuePackage(pkg.packageId));

    const btnPin = el(
      'button',
      { class: `btn btn-sm${isPinnedThis ? ' btn-primary' : ''}`, type: 'button' },
      [isPinnedThis ? this.tr('unpinVersion') : this.tr('pinThisVersion')],
    );
    btnPin.addEventListener('click', () => {
      if (isPinnedThis) this.unpinVersion(pkg.packageId);
      else this.pinVersion(pkg.packageId, pkg.version);
    });

    const btnCopyUrl = el('button', { class: 'btn btn-sm', type: 'button' }, [this.tr('copyDebUrl')]);
    btnCopyUrl.addEventListener('click', async () => {
      const ok = await copyToClipboard(debUrl);
      this.showToast(this.tr(ok ? 'copied' : 'copyFailed'));
    });

    const kv = el('div', { class: 'kv-grid' });
    const addKv = (k: string, v: string, cls = '') => {
      if (!v) return;
      kv.appendChild(el('div', { class: 'kv-key' }, [k]));
      kv.appendChild(el('div', { class: `kv-val ${cls}` }, [v]));
    };

    addKv(this.tr('colId'), pkg.packageId, 'cell-mono');
    addKv(this.tr('colVersion'), `${pkg.version} (${pkg.repo})`, 'cell-mono');
    addKv(this.tr('section'), pkg.section);
    addKv(this.tr('colMinIos'), pkg.minIos || '—');
    addKv(this.tr('colSize'), pkg.size > 0 ? formatBytes(pkg.size) : '—');
    addKv(this.tr('preDepends'), pkg.preDepends, 'cell-mono');
    addKv(this.tr('depends'), pkg.depends, 'cell-mono');
    addKv(this.tr('provides'), pkg.provides, 'cell-mono');
    addKv(this.tr('filename'), debUrl, 'cell-mono');
    addKv(this.tr('sha256'), pkg.sha256, 'cell-mono');
    addKv(this.tr('description'), pkg.description, 'kv-desc');

    const headBtns = allVers.length > 1 ? [btnCopyUrl, btnPin, btnToggle] : [btnCopyUrl, btnToggle];
    const children: Node[] = [
      el('div', { class: 'card-head' }, [
        el('h2', { class: 'card-title cell-ellipsis' }, [pkg.name]),
        el('div', { class: 'btn-row' }, headBtns),
      ]),
      kv,
    ];

    if (allVers.length > 1) {
      const verList = el('div', { class: 'version-list' });
      for (const v of allVers) {
        const active = v === pkg;
        const compat = isMinIosCompatible(v.minIos, this.activeTarget.iosVersion);
        const isPinnedRow = pinnedVer === v.version;
        const item = el(
          'button',
          { class: `version-item${active ? ' active' : ''}`, type: 'button' },
          [
            el('span', { class: 'cell-mono cell-ellipsis' }, [
              v.version,
              isPinnedRow ? ` [${this.tr('pinnedBadge')}]` : '',
            ]),
            el('span', { class: `badge${compat ? '' : ' badge-warn'}` }, [v.minIos ? `≥${v.minIos}` : v.repo]),
            el('span', { class: 'status-pill' }, [
              v.size > 0 ? `${v.repo} · ${formatBytes(v.size)}` : v.repo,
            ]),
          ],
        );
        item.addEventListener('click', () => {
          this.activePkg = v;
          this.renderDetails();
        });
        verList.appendChild(item);
      }
      children.push(
        el('div', { class: 'status-pill', style: 'margin-top:2px' }, [this.tr('allVersions', { n: allVers.length })]),
        verList,
      );
    }

    this.detailCard.replaceChildren(...children);
  }

  private renderQueue(): void {
    const clearBtn = el('button', { class: 'btn btn-sm', type: 'button' }, [this.tr('clearQueue')]);
    clearBtn.addEventListener('click', () => {
      this.queueIds = [];
      this.queueSet.clear();
      this.pinnedTargets = {};
      this.vlist?.refresh();
      this.renderDetails();
      this.reSolve();
    });

    const head = el('div', { class: 'card-head' }, [
      el('h2', { class: 'card-title' }, [`${this.tr('queueTitle')} (${this.queueIds.length})`]),
      this.queueIds.length > 0 ? clearBtn : null,
    ]);

    if (this.queueIds.length === 0) {
      this.queueCard.replaceChildren(head, el('div', { class: 'status-pill' }, [this.tr('emptyQueue')]));
      return;
    }

    const chips = el(
      'div',
      { class: 'chips' },
      this.queueIds.map((id) => {
        const rm = el('button', { type: 'button', 'aria-label': 'Remove' }, ['×']);
        rm.addEventListener('click', () => this.toggleQueuePackage(id));
        const pin = this.pinnedTargets[id];
        return el('span', { class: 'chip' }, [pin ? `${id}=${pin}` : id, rm]);
      }),
    );

    const nodes: Node[] = [head, chips];
    const res = this.solveResult;
    if (res) {
      if (!res.ok) {
        nodes.push(
          el('div', { class: 'notice notice-err' }, [
            this.tr('solveFailed', { reason: res.failureReason ?? 'unknown' }),
          ]),
        );
        if (res.unresolved.length > 0) {
          const list = el('div', { class: 'order-list' });
          for (const u of res.unresolved) {
            list.appendChild(
              el('div', { class: 'order-item' }, [
                el('span', { class: 'order-idx' }, ['!']),
                el('span', { class: 'cell-mono' }, [`${u.parent ? `${u.parent} → ` : ''}${u.dependency}`]),
                el('span', { class: 'badge badge-warn' }, [u.reason]),
              ]),
            );
          }
          nodes.push(list);
        }
      } else {
        nodes.push(
          el('div', { class: 'notice notice-ok' }, [
            this.tr('solveSummary', {
              n: this.orderedInstall.length,
              size: formatBytes(res.totalBytes),
              ms: res.elapsedMs.toFixed(1),
            }),
          ]),
        );

        const allCycles = [...new Set([...res.cycles, ...this.topoCycles])];
        if (allCycles.length > 0) {
          nodes.push(
            el('div', { class: 'notice' }, [this.tr('cyclesWarn', { cycles: allCycles.join(', ') })]),
          );
        }

        const makeCopyBtn = (format: ExportFormat, labelKey: StringKey, primary = false) => {
          const b = el('button', { class: `btn btn-sm${primary ? ' btn-primary' : ''}`, type: 'button' }, [
            this.tr(labelKey),
          ]);
          b.addEventListener('click', async () => {
            const txt = formatExportText(format, this.orderedInstall, this.repos);
            const ok = await copyToClipboard(txt);
            this.showToast(this.tr(ok ? 'copied' : 'copyFailed'));
          });
          return b;
        };

        nodes.push(
          el('div', { class: 'btn-row' }, [
            makeCopyBtn('aria2c', 'copyAria2', true),
            makeCopyBtn('urls', 'copyUrls'),
            makeCopyBtn('curl', 'copyCurl'),
            makeCopyBtn('powershell', 'copyPs'),
          ]),
        );
        nodes.push(el('div', { class: 'notice' }, [this.tr('httpNotice')]));

        const items = buildDownloadItems(this.orderedInstall, this.repos);
        const orderList = el('div', { class: 'order-list' });
        items.forEach((item, idx) => {
          orderList.appendChild(
            el('div', { class: 'order-item' }, [
              el('span', { class: 'order-idx' }, [String(idx + 1)]),
              el('div', {}, [
                el('div', { class: 'cell-mono' }, [`${item.pkg.packageId} (${item.pkg.version})`]),
                el('a', { href: item.url, target: '_blank', rel: 'noopener noreferrer' }, [item.url]),
              ]),
              el('span', { class: 'badge' }, [item.pkg.repo]),
            ]),
          );
        });
        nodes.push(el('div', { class: 'status-pill' }, [this.tr('installOrder')]), orderList);

        if (res.satisfied.length > 0) {
          const det = el('details', {}, [
            el('summary', {}, [this.tr('satisfiedByBase', { n: res.satisfied.length })]),
            el(
              'div',
              { class: 'code-block', style: 'margin-top:6px;max-height:140px;overflow-y:auto;' },
              [res.satisfied.map((s) => `${s.parent} -> ${s.name}${s.version ? ` (${s.version})` : ''} [${s.source}]`).join('\n')],
            ),
          ]);
          nodes.push(det);
        }
      }
    }

    this.queueCard.replaceChildren(...nodes);
  }

  private closeModal(): void {
    this.modalEl?.remove();
    this.modalEl = null;
  }

  private openModal(title: string, body: HTMLElement, footerButtons: HTMLElement[]): void {
    this.closeModal();
    const closeBtn = el('button', { class: 'btn btn-sm', type: 'button' }, ['×']);
    closeBtn.addEventListener('click', () => this.closeModal());

    const backdrop = el('div', { class: 'modal-backdrop' }, [
      el('div', { class: 'modal' }, [
        el('div', { class: 'modal-head' }, [el('h2', {}, [title]), closeBtn]),
        el('div', { class: 'modal-body' }, [body]),
        el('div', { class: 'modal-foot' }, footerButtons),
      ]),
    ]);
    backdrop.addEventListener('click', (ev) => {
      if (ev.target === backdrop) this.closeModal();
    });
    document.body.appendChild(backdrop);
    this.modalEl = backdrop;
  }

  // ── Device Profiles Modal ───────────────────────────────────────────────

  private openDeviceModal(): void {
    let working: TargetProfile[] = this.targets.map((d) => ({
      ...d,
      arches: [...d.arches],
      extraInstalled: { ...d.extraInstalled },
    }));
    let selectedId = this.activeTargetId;

    const container = el('div', { class: 'device-layout' });

    const renderBody = () => {
      const current = working.find((d) => d.id === selectedId) ?? working[0];
      if (!current) return;
      selectedId = current.id;

      const listCol = el('div', { class: 'device-list' });
      for (const d of working) {
        const item = el('button', { class: `device-item${d.id === selectedId ? ' active' : ''}`, type: 'button' }, [
          el('div', {}, [d.name]),
          el('small', {}, [`${d.productType} · iOS ${d.iosVersion}`]),
        ]);
        item.addEventListener('click', () => {
          selectedId = d.id;
          renderBody();
        });
        listCol.appendChild(item);
      }

      const btnNew = el('button', { class: 'btn btn-sm', type: 'button' }, [this.tr('newDevice')]);
      btnNew.addEventListener('click', () => {
        const created: TargetProfile = {
          id: `custom-${Date.now().toString(36)}`,
          name: 'Custom Device',
          productType: 'iPhone5,2',
          iosVersion: '7.1.2',
          buildVersion: '11D257',
          cfVersion: '847.27',
          kernelVersion: '14.0.0',
          arches: ['iphoneos-arm'],
          usePreset31: true,
          extraInstalled: {},
          builtIn: false,
        };
        working.push(created);
        selectedId = created.id;
        renderBody();
      });

      const btnDup = el('button', { class: 'btn btn-sm', type: 'button' }, [this.tr('duplicateDevice')]);
      btnDup.addEventListener('click', () => {
        const copy: TargetProfile = {
          ...current,
          id: `custom-${Date.now().toString(36)}`,
          name: `${current.name} (copy)`,
          arches: [...current.arches],
          extraInstalled: { ...current.extraInstalled },
          builtIn: false,
        };
        working.push(copy);
        selectedId = copy.id;
        renderBody();
      });

      const btnDel = el('button', { class: 'btn btn-sm btn-danger', type: 'button' }, [this.tr('deleteDevice')]);
      btnDel.disabled = working.length <= 1;
      btnDel.addEventListener('click', () => {
        if (working.length <= 1) return;
        working = working.filter((d) => d.id !== current.id);
        selectedId = working[0].id;
        renderBody();
      });

      const btnReset = el('button', { class: 'btn btn-sm', type: 'button' }, [this.tr('resetDevices')]);
      btnReset.addEventListener('click', () => {
        working = cloneBuiltInTargets();
        selectedId = working[0].id;
        renderBody();
      });

      listCol.appendChild(el('div', { class: 'btn-row', style: 'margin-top:6px' }, [btnNew, btnDup, btnDel, btnReset]));

      const updateField = (patch: Partial<TargetProfile>) => {
        const idx = working.findIndex((d) => d.id === current.id);
        if (idx >= 0) working[idx] = { ...working[idx], ...patch };
      };

      const makeInput = (labelKey: StringKey, value: string, onChange: (val: string) => void, full = false) => {
        const inp = el('input', { class: 'input', type: 'text', value }) as HTMLInputElement;
        inp.addEventListener('input', () => {
          onChange(inp.value);
          previewEl.textContent = [...buildPseudoPackages(working.find((d) => d.id === current.id)!).entries()]
            .map(([k, v]) => `${k} = ${v}`)
            .join('\n');
        });
        return el('div', { class: `field${full ? ' field-full' : ''}` }, [el('label', {}, [this.tr(labelKey)]), inp]);
      };

      const presetChk = el('input', { type: 'checkbox', checked: current.usePreset31 }) as HTMLInputElement;
      presetChk.addEventListener('change', () => updateField({ usePreset31: presetChk.checked }));

      const extraText = Object.entries(current.extraInstalled)
        .map(([k, v]) => `${k}=${v}`)
        .join('\n');
      const extraTa = el('textarea', { class: 'textarea', rows: '4' }, [extraText]) as HTMLTextAreaElement;
      extraTa.addEventListener('input', () => {
        const map: Record<string, string> = {};
        for (const line of extraTa.value.split(/\r?\n/)) {
          const trimmed = line.trim();
          if (!trimmed) continue;
          const eq = trimmed.indexOf('=');
          if (eq > 0) map[trimmed.slice(0, eq).trim()] = trimmed.slice(eq + 1).trim();
          else map[trimmed] = '0';
        }
        updateField({ extraInstalled: map });
      });

      const statusFileInput = el('input', { type: 'file', accept: '*/*', style: 'display:none' }) as HTMLInputElement;
      statusFileInput.addEventListener('change', async () => {
        const file = statusFileInput.files?.[0];
        if (!file) return;
        const parsed = parseDpkgStatusText(await file.text());
        const merged = { ...working.find((d) => d.id === current.id)!.extraInstalled, ...parsed };
        updateField({ extraInstalled: merged });
        renderBody();
      });
      const btnImportStatus = el('button', { class: 'btn btn-sm', type: 'button' }, [this.tr('importStatus')]);
      btnImportStatus.addEventListener('click', () => statusFileInput.click());

      const previewEl = el('div', { class: 'code-block' }, [
        [...buildPseudoPackages(current).entries()].map(([k, v]) => `${k} = ${v}`).join('\n'),
      ]);

      const editorCol = el('div', { class: 'form-grid' }, [
        makeInput('deviceName', current.name, (v) => updateField({ name: v }), true),
        makeInput('productType', current.productType, (v) => updateField({ productType: v })),
        makeInput('iosVersion', current.iosVersion, (v) => updateField({ iosVersion: v })),
        makeInput('buildVersion', current.buildVersion, (v) => updateField({ buildVersion: v })),
        makeInput('cfVersion', current.cfVersion, (v) => updateField({ cfVersion: v })),
        makeInput('kernelVersion', current.kernelVersion, (v) => updateField({ kernelVersion: v })),
        makeInput('arches', current.arches.join(', '), (v) =>
          updateField({ arches: v.split(',').map((s) => s.trim()).filter(Boolean) }),
        ),
        el('div', { class: 'field field-full' }, [
          el('label', { class: 'check-label' }, [presetChk, el('span', {}, [this.tr('usePreset31')])]),
        ]),
        el('div', { class: 'field field-full' }, [
          el('div', { class: 'card-head' }, [el('label', {}, [this.tr('extraInstalled')]), btnImportStatus, statusFileInput]),
          extraTa,
        ]),
        el('div', { class: 'field field-full' }, [el('label', {}, [this.tr('pseudoPreview')]), previewEl]),
      ]);

      container.replaceChildren(listCol, editorCol);
    };

    renderBody();

    const saveBtn = el('button', { class: 'btn btn-primary', type: 'button' }, [this.tr('save')]);
    saveBtn.addEventListener('click', () => {
      this.targets = working;
      if (!this.targets.some((d) => d.id === this.activeTargetId)) {
        this.activeTargetId = this.targets[0].id;
      }
      saveTargets(this.targets);
      saveActiveTargetId(this.activeTargetId);
      this.refreshDeviceSelect();
      this.applyFilter(false);
      this.reSolve();
      this.closeModal();
    });

    const cancelBtn = el('button', { class: 'btn', type: 'button' }, [this.tr('close')]);
    cancelBtn.addEventListener('click', () => this.closeModal());

    this.openModal(this.tr('devicesModalTitle'), container, [cancelBtn, saveBtn]);
  }

  // ── Add Temporary Repo / Import Modal ───────────────────────────────────

  private openRepoModal(): void {
    let tab: 'url' | 'file' = 'url';
    const body = el('div', { style: 'display:flex;flex-direction:column;gap:10px' });

    const renderRepoList = () => {
      const wrap = el('div', { style: 'display:flex;flex-direction:column;gap:4px' }, [
        el('label', { style: 'font-size:11.5px;color:var(--text-muted)' }, [this.tr('customReposList')]),
      ]);
      const sorted = [...this.repos.values()].sort((a, b) => a.priority - b.priority || a.name.localeCompare(b.name));
      for (const r of sorted) {
        const right = el('div', { class: 'btn-row' }, [el('span', { class: 'badge' }, [`${r.pkgCount}`])]);
        if (r.custom) {
          const rm = el('button', { class: 'btn btn-sm btn-danger', type: 'button' }, [this.tr('remove')]);
          rm.addEventListener('click', () => {
            this.repos.delete(r.name);
            this.allPackages = this.allPackages.filter((p) => p.repo !== r.name);
            if (this.repoFilter === r.name) this.repoFilter = '';
            this.rebuildIndex();
            this.refreshRepoSelect();
            this.applyFilter(false);
            this.reSolve();
            renderBody();
          });
          right.appendChild(rm);
        }
        wrap.appendChild(
          el('div', { class: 'repo-item' }, [
            el('div', {}, [
              el('strong', {}, [r.name]),
              r.custom ? el('span', { class: 'badge badge-custom', style: 'margin-left:6px' }, [this.tr('customBadge')]) : null,
              el('div', { class: 'status-pill cell-mono' }, [r.baseUrl]),
            ]),
            right,
          ]),
        );
      }
      return wrap;
    };

    const renderBody = () => {
      const tabUrlBtn = el('button', { class: `tab-btn${tab === 'url' ? ' active' : ''}`, type: 'button' }, [
        this.tr('repoTabUrl'),
      ]);
      const tabFileBtn = el('button', { class: `tab-btn${tab === 'file' ? ' active' : ''}`, type: 'button' }, [
        this.tr('repoTabFile'),
      ]);
      tabUrlBtn.addEventListener('click', () => {
        tab = 'url';
        renderBody();
      });
      tabFileBtn.addEventListener('click', () => {
        tab = 'file';
        renderBody();
      });

      const content = el('div', { style: 'display:flex;flex-direction:column;gap:8px' });
      const msgBox = el('div');

      if (tab === 'url') {
        const urlInp = el('input', { class: 'input', type: 'text', placeholder: 'https://example.github.io/repo' }) as HTMLInputElement;
        const nameInp = el('input', { class: 'input', type: 'text', placeholder: 'auto' }) as HTMLInputElement;
        const layoutSel = el('select', { class: 'select' }, [
          el('option', { value: 'flat', selected: true }, ['flat']),
          el('option', { value: 'dists' }, ['dists']),
        ]) as HTMLSelectElement;
        const suiteInp = el('input', { class: 'input', type: 'text', value: 'stable' }) as HTMLInputElement;
        const compInp = el('input', { class: 'input', type: 'text', value: 'main' }) as HTMLInputElement;
        const archInp = el('input', { class: 'input', type: 'text', value: 'iphoneos-arm' }) as HTMLInputElement;

        const fetchBtn = el('button', { class: 'btn btn-primary', type: 'button' }, [this.tr('fetchRepoBtn')]);
        fetchBtn.addEventListener('click', async () => {
          const norm = normalizeSourceUrl(urlInp.value);
          if (!norm.ok) {
            msgBox.replaceChildren(el('div', { class: 'notice notice-err' }, [norm.error ?? 'Invalid URL']));
            return;
          }
          const layout = layoutSel.value as RepoLayout;
          const suite = suiteInp.value.trim();
          const comp = compInp.value.trim();
          const arch = archInp.value.trim() || 'iphoneos-arm';
          const candidates = buildIndexCandidateUrls(norm.normalized, layout, suite, comp, arch);
          const repoName = makeUniqueRepoName(nameInp.value.trim() || deriveRepoName(norm.normalized), new Set(this.repos.keys()));

          fetchBtn.disabled = true;
          msgBox.replaceChildren(el('div', { class: 'status-pill' }, [this.tr('fetching')]));

          let succeeded = false;
          for (const url of candidates) {
            try {
              const resp = await fetch(url);
              if (!resp.ok) continue;
              const bytes = new Uint8Array(await resp.arrayBuffer());
              const text = await decodeIndexBytes(bytes, url);
              const rows = parsePackagesTextToRows(text, repoName, arch);
              if (rows.length === 0) continue;
              this.addCustomRepo(
                {
                  name: repoName,
                  baseUrl: norm.normalized,
                  layout,
                  suite: layout === 'dists' ? suite : undefined,
                  component: layout === 'dists' ? comp : undefined,
                  architecture: arch,
                  priority: 50,
                  pkgCount: rows.length,
                  fetchedAt: new Date().toISOString(),
                  custom: true,
                  enabled: true,
                },
                rows,
              );
              this.showToast(this.tr('repoImported', { name: repoName, n: rows.length }));
              succeeded = true;
              renderBody();
              break;
            } catch {
              // continue to next candidate
            }
          }
          fetchBtn.disabled = false;
          if (!succeeded) {
            const cmds = candidates.map((u) => `curl -fL -A "Telesphoreo APT-HTTP/1.0.592" -O "${u}"`).join('\n');
            msgBox.replaceChildren(
              el('div', { class: 'notice' }, [this.tr('fetchCorsHelp')]),
              el('div', { class: 'code-block', style: 'margin-top:6px' }, [cmds]),
            );
          }
        });

        content.appendChild(
          el('div', { class: 'form-grid' }, [
            el('div', { class: 'field field-full' }, [el('label', {}, [this.tr('repoUrlLabel')]), urlInp]),
            el('div', { class: 'field' }, [el('label', {}, [this.tr('repoNameLabel')]), nameInp]),
            el('div', { class: 'field' }, [el('label', {}, [this.tr('repoLayoutLabel')]), layoutSel]),
            el('div', { class: 'field' }, [el('label', {}, [this.tr('repoSuiteLabel')]), suiteInp]),
            el('div', { class: 'field' }, [el('label', {}, [this.tr('repoComponentLabel')]), compInp]),
            el('div', { class: 'field' }, [el('label', {}, [this.tr('repoArchLabel')]), archInp]),
          ]),
        );
        content.appendChild(el('div', { class: 'btn-row' }, [fetchBtn]));
        content.appendChild(msgBox);
      } else {
        const baseInp = el('input', { class: 'input', type: 'text', placeholder: 'http://example.com/repo' }) as HTMLInputElement;
        const nameInp = el('input', { class: 'input', type: 'text', placeholder: 'auto' }) as HTMLInputElement;
        const fileInp = el('input', { type: 'file', accept: '.gz,.bz2,.json,.txt,*/*' }) as HTMLInputElement;

        const importBtn = el('button', { class: 'btn btn-primary', type: 'button' }, [this.tr('importFileBtn')]);
        importBtn.addEventListener('click', async () => {
          const file = fileInp.files?.[0];
          if (!file) return;
          try {
            const bytes = new Uint8Array(await file.arrayBuffer());
            const text = await decodeIndexBytes(bytes, file.name);
            if (file.name.toLowerCase().endsWith('.json') || text.trimStart().startsWith('{')) {
              const parsed = JSON.parse(text) as CompactRepoFile;
              if (!parsed.packages || !Array.isArray(parsed.packages)) {
                throw new Error('Invalid compact JSON index');
              }
              const decoded = decodeCompactRepo(parsed);
              const repoName = makeUniqueRepoName(nameInp.value.trim() || decoded.meta.name, new Set(this.repos.keys()));
              const norm = normalizeSourceUrl(baseInp.value.trim() || decoded.meta.baseUrl);
              const baseUrl = norm.ok ? norm.normalized : decoded.meta.baseUrl;
              const rows = decoded.packages.map((p) => ({ ...p, repo: repoName, searchText: buildSearchText({ ...p, repo: repoName }) }));
              this.addCustomRepo(
                { ...decoded.meta, name: repoName, baseUrl, pkgCount: rows.length, custom: true },
                rows,
              );
              this.showToast(this.tr('repoImported', { name: repoName, n: rows.length }));
              renderBody();
              return;
            }
            const norm = normalizeSourceUrl(baseInp.value);
            const baseUrl = norm.ok ? norm.normalized : 'http://local-import.invalid';
            const repoName = makeUniqueRepoName(nameInp.value.trim() || deriveRepoName(baseUrl), new Set(this.repos.keys()));
            const rows = parsePackagesTextToRows(text, repoName);
            this.addCustomRepo(
              {
                name: repoName,
                baseUrl,
                layout: 'flat',
                architecture: 'iphoneos-arm',
                priority: 50,
                pkgCount: rows.length,
                fetchedAt: new Date().toISOString(),
                custom: true,
                enabled: true,
              },
              rows,
            );
            this.showToast(this.tr('repoImported', { name: repoName, n: rows.length }));
            renderBody();
          } catch (err) {
            msgBox.replaceChildren(
              el('div', { class: 'notice notice-err' }, [err instanceof Error ? err.message : String(err)]),
            );
          }
        });

        content.appendChild(el('div', { class: 'status-pill' }, [this.tr('dropFileHint')]));
        content.appendChild(
          el('div', { class: 'form-grid' }, [
            el('div', { class: 'field field-full' }, [el('label', {}, [this.tr('repoBaseUrlHint')]), baseInp]),
            el('div', { class: 'field' }, [el('label', {}, [this.tr('repoNameLabel')]), nameInp]),
            el('div', { class: 'field' }, [el('label', {}, ['Packages / .gz / .bz2 / .json']), fileInp]),
          ]),
        );
        content.appendChild(el('div', { class: 'btn-row' }, [importBtn]));
        content.appendChild(msgBox);
      }

      body.replaceChildren(el('div', { class: 'tabs' }, [tabUrlBtn, tabFileBtn]), content, renderRepoList());
    };

    renderBody();
    const closeBtn = el('button', { class: 'btn', type: 'button' }, [this.tr('close')]);
    closeBtn.addEventListener('click', () => this.closeModal());
    this.openModal(this.tr('repoModalTitle'), body, [closeBtn]);
  }

  private addCustomRepo(meta: RepoMeta, rows: PackageRow[]): void {
    this.repos.set(meta.name, meta);
    this.allPackages = [...this.allPackages, ...rows];
    this.rebuildIndex();
    this.refreshRepoSelect();
    this.applyFilter(false);
    this.reSolve();
  }

  // ── Export Index Modal ──────────────────────────────────────────────────

  private openExportModal(): void {
    const scopeSel = el('select', { class: 'select' }, [
      el('option', { value: '__all__' }, [`${this.tr('exportAllMerged')} (${this.allPackages.length})`]),
      ...[...this.repos.values()]
        .sort((a, b) => a.priority - b.priority || a.name.localeCompare(b.name))
        .map((r) => el('option', { value: r.name }, [`${r.name} (${r.pkgCount})`])),
    ]) as HTMLSelectElement;

    const getSelection = (): { meta: RepoMeta; rows: PackageRow[] } => {
      const val = scopeSel.value;
      if (val === '__all__') {
        return {
          meta: {
            name: 'merged',
            baseUrl: 'http://merged.local',
            layout: 'flat',
            architecture: 'iphoneos-arm',
            priority: 99,
            pkgCount: this.allPackages.length,
          },
          rows: this.allPackages,
        };
      }
      const meta = this.repos.get(val)!;
      return { meta, rows: this.allPackages.filter((p) => p.repo === val) };
    };

    const btnJson = el('button', { class: 'btn btn-primary', type: 'button' }, [this.tr('exportFormatJson')]);
    btnJson.addEventListener('click', () => {
      const { meta, rows } = getSelection();
      const json = JSON.stringify(encodeCompactRepo(meta, rows));
      downloadTextFile(`${meta.name}.index.json`, json, 'application/json;charset=utf-8');
    });

    const btnPackages = el('button', { class: 'btn', type: 'button' }, [this.tr('exportFormatPackages')]);
    btnPackages.addEventListener('click', () => {
      const { meta, rows } = getSelection();
      downloadTextFile(`${meta.name}.Packages`, serializePackagesControl(rows));
    });

    const btnCopyJson = el('button', { class: 'btn', type: 'button' }, [this.tr('copyJson')]);
    btnCopyJson.addEventListener('click', async () => {
      const { meta, rows } = getSelection();
      const ok = await copyToClipboard(JSON.stringify(encodeCompactRepo(meta, rows)));
      this.showToast(this.tr(ok ? 'copied' : 'copyFailed'));
    });

    const btnClearCache = el('button', { class: 'btn btn-danger', type: 'button' }, [this.tr('clearCache')]);
    btnClearCache.addEventListener('click', async () => {
      await clearIndexCache();
      this.showToast(this.tr('cacheCleared'));
    });

    const body = el('div', { style: 'display:flex;flex-direction:column;gap:12px' }, [
      el('div', { class: 'field' }, [el('label', {}, [this.tr('exportScope')]), scopeSel]),
      el('div', { class: 'btn-row' }, [btnJson, btnPackages, btnCopyJson, btnClearCache]),
    ]);

    const closeBtn = el('button', { class: 'btn', type: 'button' }, [this.tr('close')]);
    closeBtn.addEventListener('click', () => this.closeModal());
    this.openModal(this.tr('exportModalTitle'), body, [closeBtn]);
  }
}
