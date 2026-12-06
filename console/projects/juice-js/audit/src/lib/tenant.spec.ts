import { Type } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { AuditApiService } from './core/api.service';
import { AccessLogDetail, DataChangeDetail, accessLogSummary } from './core/models';
import { AccessLogPage } from './pages/access-log.page';
import { AccessLogsPage } from './pages/access-logs.page';
import { DataChangePage } from './pages/data-change.page';
import { DataChangesPage } from './pages/data-changes.page';

const TENANT_IDS = [
  '0193f0aa-0000-7000-8000-0000000000a1',
  'Tenant-MiXeD-Case-Id',
  'T'.repeat(64),
  '<b>x</b>',
];

function accessLog(tenantId: string | null): AccessLogDetail {
  return {
    id: 'a1', dateTime: '2026-12-07T10:00:00Z', user: 'alice', tenantId, action: 'GET orders', traceId: null,
    isRestricted: false, metadata: {}, request: null, response: { status: 200, elapsedMs: 5, message: null, error: null, headers: null, data: null },
    server: null, dataChanges: 0,
  };
}

function dataChange(tenantId: string | null, keys: DataChangeDetail['keys'] = { Id: 42 }): DataChangeDetail {
  return {
    id: 'd1', dateTime: '2026-12-07T10:00:00Z', user: 'alice', tenantId, action: 'Modified', database: 'shop', schema: 'public',
    table: 'orders', keys, traceId: null, changes: { OriginalValues: { Total: 1 }, CurrentValues: { Total: 2 } },
  };
}

async function render<T>(page: Type<T>, api: Partial<AuditApiService>, inputs: Record<string, unknown> = {}): Promise<ComponentFixture<T>> {
  TestBed.configureTestingModule({ providers: [provideRouter([]), { provide: AuditApiService, useValue: api }] });
  const fixture = TestBed.createComponent(page);
  for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return fixture;
}

function expectNoTenant(fixture: ComponentFixture<unknown>, tenantId: string | null) {
  const root: HTMLElement = fixture.nativeElement;
  const texts = [root.textContent ?? ''];
  for (const el of Array.from(root.querySelectorAll('[title], [aria-label], [placeholder]'))) {
    texts.push(...['title', 'aria-label', 'placeholder'].map(a => el.getAttribute(a) ?? ''));
  }
  const all = texts.join('\n').toLowerCase();
  expect(all).not.toMatch(/tenant/i);
  if (tenantId) expect(all).not.toContain(tenantId.toLowerCase());
}

describe.each(TENANT_IDS)('tenant id %s', tenantId => {
  it('access_log_detail_hides_tenant', async () => {
    const f = await render(AccessLogPage, { accessLog: () => of(accessLog(tenantId)) }, { id: 'a1' });
    expect(f.nativeElement.textContent).toContain('alice');
    expectNoTenant(f, tenantId);
  });

  it('data_change_detail_hides_tenant', async () => {
    const f = await render(DataChangePage, { dataChange: () => of(dataChange(tenantId)) }, { id: 'd1' });
    expect(f.nativeElement.textContent).toContain('Id=42');
    expectNoTenant(f, tenantId);
  });

  it('lists_hide_tenant', async () => {
    const logs = await render(AccessLogsPage, { accessLogs: () => of({ items: [accessLogSummary(accessLog(tenantId))] }) });
    expect(logs.nativeElement.textContent).toContain('alice');
    expectNoTenant(logs, tenantId);
    TestBed.resetTestingModule();
    const changes = await render(DataChangesPage, { dataChanges: () => of({ items: [dataChange(tenantId)] }) });
    expect(changes.nativeElement.textContent).toContain('alice');
    expectNoTenant(changes, tenantId);
  });
});

it('record_content_tenant_column_stays', async () => {
  const keys = { TenantId: 'a', Id: 42 };
  const detail = await render(DataChangePage, { dataChange: () => of(dataChange(null, keys)) }, { id: 'd1' });
  expect(detail.nativeElement.textContent).toContain('TenantId=a');
  TestBed.resetTestingModule();
  const list = await render(DataChangesPage, { dataChanges: () => of({ items: [dataChange(null, keys)] }) });
  expect(list.nativeElement.textContent).toContain('TenantId=a');
});

it('null_tenant_record_renders', async () => {
  const log = await render(AccessLogPage, { accessLog: () => of(accessLog(null)) }, { id: 'a1' });
  expect(log.nativeElement.textContent).toContain('alice');
  expectNoTenant(log, null);
  TestBed.resetTestingModule();
  const change = await render(DataChangePage, { dataChange: () => of(dataChange(null)) }, { id: 'd1' });
  expect(change.nativeElement.textContent).toContain('orders');
  expectNoTenant(change, null);
});
