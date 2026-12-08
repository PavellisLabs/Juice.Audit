import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule } from '@angular/material/icon';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSelectModule } from '@angular/material/select';
import { AuditApiService } from '../core/api.service';
import { AuditContextService } from '../core/context.service';
import { problemText } from '../shared/format';
import { cursorList } from '../shared/paging';
import { AuditContextBar, DataChangeTable, FilterChip, FilterToolbar } from '../shared/ui';

/**
 * The row changes in the window, newest first: which table, which row (its keys), who and in which trace. Searching
 * by key finds a row's history. Each filter applies as it changes (a text field on Enter or when you leave it) and is in the URL.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, MatButtonModule, MatIconModule, MatInputModule, MatProgressBarModule, MatSelectModule, AuditContextBar, DataChangeTable,
    FilterToolbar],
  template: `
    <ja-context-bar><h1>Data changes</h1></ja-context-bar>
    <ja-filter-toolbar label="Filter data changes" [more]="more" [moreCount]="moreCount()" [chips]="chips()" (remove)="set($event.key, null)" (clear)="clear()">
      <mat-form-field jaFilterSearch subscriptSizing="dynamic">
        <mat-icon matPrefix>search</mat-icon>
        <input matInput placeholder="Key value, e.g. an order id" aria-label="Key value" [(ngModel)]="form().key" (keydown.enter)="commit('key')" (blur)="commit('key')">
      </mat-form-field>
      <mat-form-field subscriptSizing="dynamic" class="ja-field-sm">
        <input matInput placeholder="Table" aria-label="Table" [(ngModel)]="form().table" (keydown.enter)="commit('table')" (blur)="commit('table')">
      </mat-form-field>
      <mat-form-field subscriptSizing="dynamic" class="ja-field-xs">
        <mat-select aria-label="Change" placeholder="Any change" [value]="filters().action" (valueChange)="set('action', $event)">
          <mat-option value="">Any change</mat-option>
          @for (a of actions; track a) { <mat-option [value]="a">{{ a }}</mat-option> }
        </mat-select>
      </mat-form-field>
    </ja-filter-toolbar>
    <ng-template #more>
      <mat-form-field subscriptSizing="dynamic" class="ja-field-sm"><mat-label>User</mat-label>
        <input matInput [(ngModel)]="form().user" (keydown.enter)="commit('user')" (blur)="commit('user')"></mat-form-field>
      <mat-form-field subscriptSizing="dynamic" class="ja-field-sm"><mat-label>Schema</mat-label>
        <input matInput [(ngModel)]="form().schema" (keydown.enter)="commit('schema')" (blur)="commit('schema')"></mat-form-field>
    </ng-template>

    @if (changes.first.isLoading()) { <mat-progress-bar mode="indeterminate" /> }
    @if (changes.first.error()) { <p class="ja-error">{{ error() }}</p> }
    @if (changes.first.hasValue()) {
      @if (changes.items().length === 0) { <p class="ja-muted">No data changes match in this window.</p> }
      @else {
        <ja-data-change-table [rows]="changes.items()" />
        <div class="ja-more">
          <span class="ja-muted">{{ changes.items().length }} change{{ changes.items().length === 1 ? '' : 's' }}{{ changes.hasMore() ? ', newest first' : '' }}</span>
          @if (changes.hasMore()) {
            <button mat-button (click)="changes.more()" [disabled]="changes.loadingMore()">{{ changes.loadingMore() ? 'Loading…' : 'Older changes' }}</button>
          }
          @if (changes.moreError()) { <span class="ja-error">{{ moreError() }}</span> }
        </div>
      }
    }`,
})
export class DataChangesPage {
  private readonly api = inject(AuditApiService);
  protected readonly ctx = inject(AuditContextService);

  readonly table = input<string>();
  readonly key = input<string>();
  readonly action = input<string>();
  readonly user = input<string>();
  readonly schema = input<string>();

  protected readonly actions = ['Inserted', 'Modified', 'Deleted'];

  private readonly filters = computed(() => ({
    table: this.table() ?? '', key: this.key() ?? '', action: this.action() ?? '', user: this.user() ?? '', schema: this.schema() ?? '',
  }));
  /** The text fields, reset to the URL's filters whenever they change. */
  protected readonly form = linkedSignal(() => ({ ...this.filters() }));
  private readonly labels = { key: 'Key', table: 'Table', action: 'Change', user: 'User', schema: 'Schema' } as const;
  protected readonly chips = computed<FilterChip[]>(() => {
    const f = this.filters();
    return (Object.keys(this.labels) as (keyof typeof f)[]).filter(k => f[k]).map(key => ({ key, label: `${this.labels[key]}: ${f[key]}` }));
  });
  protected readonly moreCount = computed(() => [this.filters().user, this.filters().schema].filter(Boolean).length);

  protected readonly changes = cursorList(
    () => ({ filters: this.filters(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    p => ({ ...this.ctx.window(), ...p.filters, limit: 50 }),
    q => this.api.dataChanges(q));
  protected readonly error = computed(() => problemText(this.changes.first.error()));
  protected readonly moreError = computed(() => problemText(this.changes.moreError()));

  /** Applies one filter (empty clears it), keeping the others and the window. */
  set(key: string, value: string | null | undefined) {
    this.ctx.filter({ [key]: (value ?? '').trim() || null });
  }

  /** Applies a text field when it differs from the URL. */
  commit(key: 'key' | 'table' | 'user' | 'schema') {
    const value = this.form()[key].trim();
    if (value !== this.filters()[key]) this.set(key, value);
  }

  clear() { this.ctx.filter({ table: null, key: null, action: null, user: null, schema: null }); }
}
