/**
 * Fixed-height virtual scrolling list.
 * Keeps DOM node count constant (~25–40 rows) even with 100,000+ packages.
 */
export class VirtualList<T> {
  private readonly container: HTMLElement;
  private readonly spacer: HTMLElement;
  private readonly viewport: HTMLElement;
  private readonly rowHeight: number;
  private readonly overscan: number;
  private readonly renderRow: (item: T, index: number) => HTMLElement;

  private items: readonly T[] = [];
  private rafPending = false;
  private lastStart = -1;
  private lastEnd = -1;
  private forceDirty = false;
  private readonly onScrollBound: () => void;
  private readonly resizeObserver?: ResizeObserver;

  constructor(
    container: HTMLElement,
    rowHeight: number,
    renderRow: (item: T, index: number) => HTMLElement,
    overscan = 8,
  ) {
    this.container = container;
    this.rowHeight = rowHeight;
    this.overscan = overscan;
    this.renderRow = renderRow;

    this.container.classList.add('vlist');
    this.spacer = document.createElement('div');
    this.spacer.className = 'vlist-spacer';
    this.viewport = document.createElement('div');
    this.viewport.className = 'vlist-viewport';
    this.spacer.appendChild(this.viewport);
    this.container.innerHTML = '';
    this.container.appendChild(this.spacer);

    this.onScrollBound = () => this.scheduleRender(false);
    this.container.addEventListener('scroll', this.onScrollBound, { passive: true });

    if (typeof ResizeObserver !== 'undefined') {
      this.resizeObserver = new ResizeObserver(() => this.scheduleRender(true));
      this.resizeObserver.observe(this.container);
    }
  }

  setItems(items: readonly T[], resetScroll = false): void {
    this.items = items;
    this.spacer.style.height = `${items.length * this.rowHeight}px`;
    if (resetScroll) this.container.scrollTop = 0;
    this.forceDirty = true;
    this.renderNow();
  }

  refresh(): void {
    this.forceDirty = true;
    this.renderNow();
  }

  destroy(): void {
    this.container.removeEventListener('scroll', this.onScrollBound);
    this.resizeObserver?.disconnect();
  }

  private scheduleRender(force: boolean): void {
    if (force) this.forceDirty = true;
    if (this.rafPending) return;
    this.rafPending = true;
    requestAnimationFrame(() => {
      this.rafPending = false;
      this.renderNow();
    });
  }

  private renderNow(): void {
    const total = this.items.length;
    if (total === 0) {
      this.viewport.innerHTML = '';
      this.viewport.style.transform = 'translateY(0px)';
      this.lastStart = -1;
      this.lastEnd = -1;
      this.forceDirty = false;
      return;
    }

    const scrollTop = this.container.scrollTop;
    const height = this.container.clientHeight || 480;
    const start = Math.max(0, Math.floor(scrollTop / this.rowHeight) - this.overscan);
    const visibleCount = Math.ceil(height / this.rowHeight);
    const end = Math.min(total, start + visibleCount + this.overscan * 2);

    if (!this.forceDirty && start === this.lastStart && end === this.lastEnd) {
      return;
    }

    this.lastStart = start;
    this.lastEnd = end;
    this.forceDirty = false;
    this.viewport.style.transform = `translateY(${start * this.rowHeight}px)`;

    const frag = document.createDocumentFragment();
    for (let i = start; i < end; i++) {
      frag.appendChild(this.renderRow(this.items[i], i));
    }
    this.viewport.replaceChildren(frag);
  }
}
