import { Type } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { AuditApiService } from './core/api.service';
import { AuditContextService } from './core/context.service';
import { AccessLogsPage } from './pages/access-logs.page';
import { DataChangesPage } from './pages/data-changes.page';

const api: Partial<AuditApiService> = { accessLogs: () => of({ items: [] }), dataChanges: () => of({ items: [] }) };

async function render<T>(page: Type<T>, inputs: Record<string, unknown> = {}) {
  TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: AuditApiService, useValue: api }] });
  const filter = vi.spyOn(TestBed.inject(AuditContextService), 'filter').mockImplementation(() => undefined);
  const fixture: ComponentFixture<T> = TestBed.createComponent(page);
  for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const root: HTMLElement = fixture.nativeElement;
  return { root, filter, chips: () => Array.from(root.querySelectorAll('.ja-chip')).map(c => c.firstChild?.textContent?.trim()) };
}

afterEach(() => TestBed.resetTestingModule());

it('access_records_show_each_active_filter_as_a_chip_and_count_the_hidden_ones', async () => {
  const { root, chips } = await render(AccessLogsPage, { status: 'error', user: 'bob', traceId: 'abc123', restricted: 'true' });
  expect(chips()).toEqual(['Status: failed', 'User: bob', 'Trace: abc123', 'Restricted only']);
  expect(root.textContent).toContain('More filters · 2');
  expect(Array.from(root.querySelectorAll('button')).map(b => b.textContent?.trim())).not.toContain('Search');
});

it('removing_a_chip_clears_only_its_filter_and_clear_all_clears_the_page_filters', async () => {
  const { root, filter } = await render(AccessLogsPage, { user: 'bob', method: 'GET' });
  (root.querySelector('[aria-label="Remove User: bob"]') as HTMLButtonElement).click();
  expect(filter).toHaveBeenLastCalledWith({ user: null });
  const clearAll = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === 'Clear all')!;
  clearAll.click();
  expect(filter.mock.lastCall![0]).toMatchObject({ user: null, method: null, traceId: null });
  expect(filter.mock.lastCall![0]).not.toHaveProperty('range');
});

it('the_main_search_applies_on_enter_and_not_when_unchanged', async () => {
  const { root, filter } = await render(DataChangesPage, { key: '42' });
  const search = root.querySelector('input[aria-label="Key value"]') as HTMLInputElement;
  search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
  expect(filter).not.toHaveBeenCalled();
  search.value = ' 43 ';
  search.dispatchEvent(new Event('input'));
  search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
  expect(filter).toHaveBeenLastCalledWith({ key: '43' });
});
