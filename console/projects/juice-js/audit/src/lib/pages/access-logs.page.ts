import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatIconModule } from '@angular/material/icon';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSelectModule } from '@angular/material/select';
import { AuditApiService } from '../core/api.service';
import { AuditContextService } from '../core/context.service';
import { problemText } from '../shared/format';
import { cursorList } from '../shared/paging';
import { AccessLogTable, AuditContextBar, FilterChip, FilterToolbar } from '../shared/ui';

/**
 * The access records in the window, newest first: who did what, with what outcome and how long it took. Each filter applies as it
 * changes (a text field on Enter or when you leave it) and is in the URL, so a filtered list is a link to share.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, MatButtonModule, MatCheckboxModule, MatIconModule, MatInputModule, MatProgressBarModule, MatSelectModule,
    AuditContextBar, AccessLogTable, FilterToolbar],
  template: `
    <ja-context-bar><h1>Access records</h1></ja-context-bar>
    <ja-filter-toolbar label="Filter access records" [more]="more" [moreCount]="moreCount()" [chips]="chips()" (remove)="set($event.key, null)" (clear)="clear()">
      <mat-form-field jaFilterSearch subscriptSizing="dynamic">
        <mat-icon matPrefix>search</mat-icon>
        <input matInput placeholder="Action" aria-label="Action" [(ngModel)]="form().action" (keydown.enter)="commit('action')" (blur)="commit('action')">
      </mat-form-field>
      <mat-form-field subscriptSizing="dynamic" class="ja-field-xs">
        <mat-select aria-label="Status" placeholder="Any status" [value]="filters().status" (valueChange)="set('status', $event)">
          <mat-option value="">Any status</mat-option>
          <mat-option value="error">Failed (4xx, 5xx)</mat-option>
          @for (s of statuses; track s) { <mat-option [value]="s">{{ s }}</mat-option> }
        </mat-select>
      </mat-form-field>
      <mat-form-field subscriptSizing="dynamic" class="ja-field-xs">
        <mat-select aria-label="Method" placeholder="Any method" [value]="filters().method" (valueChange)="set('method', $event)">
          <mat-option value="">Any method</mat-option>
          @for (m of methods; track m) { <mat-option [value]="m">{{ m }}</mat-option> }
        </mat-select>
      </mat-form-field>
    </ja-filter-toolbar>
    <ng-template #more>
      @for (t of texts; track t.key) {
        <mat-form-field subscriptSizing="dynamic" class="ja-field-sm"><mat-label>{{ t.label }}</mat-label>
          <input matInput [type]="t.key === 'minMs' ? 'number' : 'text'" [(ngModel)]="form()[t.key]" (keydown.enter)="commit(t.key)" (blur)="commit(t.key)"></mat-form-field>
      }
      <mat-checkbox [checked]="filters().restricted" (change)="set('restricted', $event.checked ? 'true' : null)">Restricted only</mat-checkbox>
    </ng-template>

    @if (logs.first.isLoading()) { <mat-progress-bar mode="indeterminate" /> }
    @if (logs.first.error()) { <p class="ja-error">{{ error() }}</p> }
    @if (logs.first.hasValue()) {
      @if (logs.items().length === 0) { <p class="ja-muted">No access records match in this window.</p> }
      @else {
        <ja-access-log-table [rows]="logs.items()" />
        <div class="ja-more">
          <span class="ja-muted">{{ logs.items().length }} record{{ logs.items().length === 1 ? '' : 's' }}{{ logs.hasMore() ? ', newest first' : '' }}</span>
          @if (logs.hasMore()) {
            <button mat-button (click)="logs.more()" [disabled]="logs.loadingMore()">{{ logs.loadingMore() ? 'Loading…' : 'Older records' }}</button>
          }
          @if (logs.moreError()) { <span class="ja-error">{{ moreError() }}</span> }
        </div>
      }
    }`,
})
export class AccessLogsPage {
  private readonly api = inject(AuditApiService);
  protected readonly ctx = inject(AuditContextService);

  readonly user = input<string>();
  readonly action = input<string>();
  readonly path = input<string>();
  readonly method = input<string>();
  readonly status = input<string>();
  readonly app = input<string>();
  readonly minMs = input<string>();
  readonly restricted = input<string>();
  readonly traceId = input<string>();

  protected readonly methods = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'MESSAGE', 'REQUEST', 'NOTIFICATION'];
  protected readonly statuses = ['2xx', '3xx', '4xx', '5xx'];
  /** The text filters under "More filters". */
  protected readonly texts = [
    { key: 'user', label: 'User' }, { key: 'path', label: 'Path' }, { key: 'app', label: 'App' }, { key: 'minMs', label: 'Slower than (ms)' },
  ] as const;
  private readonly labels: Record<string, string> = {
    action: 'Action', status: 'Status', method: 'Method', user: 'User', path: 'Path', app: 'App', minMs: 'Slower than (ms)', traceId: 'Trace',
  };

  private readonly filters = computed(() => ({
    user: this.user() ?? '', action: this.action() ?? '', path: this.path() ?? '', method: this.method() ?? '',
    status: this.status() ?? '', app: this.app() ?? '', minMs: this.minMs() ?? '', restricted: this.restricted() === 'true',
    traceId: this.traceId() ?? '',
  }));
  /** The text fields, reset to the URL's filters whenever they change. */
  protected readonly form = linkedSignal(() => ({ ...this.filters() }));
  protected readonly chips = computed<FilterChip[]>(() => {
    const f = this.filters();
    const chips: FilterChip[] = Object.entries(this.labels).filter(([k]) => f[k as keyof typeof f])
      .map(([key, label]) => ({ key, label: `${label}: ${key === 'status' && f.status === 'error' ? 'failed' : key === 'minMs' ? f.minMs + ' ms' : f[key as keyof typeof f]}` }));
    if (f.restricted) chips.push({ key: 'restricted', label: 'Restricted only' });
    return chips;
  });
  protected readonly moreCount = computed(() => { const f = this.filters(); return [f.user, f.path, f.app, f.minMs, f.restricted].filter(Boolean).length; });

  protected readonly logs = cursorList(
    () => ({ filters: this.filters(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    p => ({ ...this.ctx.window(), ...p.filters, restricted: p.filters.restricted ? true : null, limit: 50 }),
    q => this.api.accessLogs(q));
  protected readonly error = computed(() => problemText(this.logs.first.error()));
  protected readonly moreError = computed(() => problemText(this.logs.moreError()));

  /** Applies one filter (empty clears it), keeping the others and the window. */
  set(key: string, value: string | null | undefined) {
    this.ctx.filter({ [key]: (value ?? '').trim() || null });
  }

  /** Applies a text field when it differs from the URL. */
  commit(key: 'action' | 'user' | 'path' | 'app' | 'minMs') {
    const value = String(this.form()[key] ?? '').trim();
    if (value !== String(this.filters()[key] ?? '')) this.set(key, value);
  }

  clear() {
    this.ctx.filter({ user: null, action: null, path: null, method: null, status: null, app: null, minMs: null, restricted: null, traceId: null });
  }
}
