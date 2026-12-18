import { Component, HostListener, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { FieldDiffDto, OperationDto, OperationState } from '../../core/models/relister.models';

type OpFilter = 'all' | 'reconcile' | 'succeeded' | 'failed';

@Component({
  selector: 'app-operations',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Operations &amp; Audit</h1>
          <p class="page-head-sub">Every listing action — Create, Edit (Revise), Relist, Delist, and Bulk CSV Upload — is tracked with full state transitions.</p>
        </div>
        <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
          @if (hasActiveJobs()) {
            <span class="pill info">Live updating (5s)</span>
          }
          <button class="btn" [disabled]="loading()" (click)="load()">
            {{ loading() ? 'Refreshing...' : 'Refresh' }}
          </button>
        </div>
      </div>

      <div class="polaris-card">
        <div class="index-toolbar">
          <div class="tab-strip">
            <button type="button" class="tab-btn" [class.active]="tab() === 'all'" (click)="tab.set('all')">
              All <span class="tab-count tnum">{{ operations().length }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'reconcile'" (click)="tab.set('reconcile')">
              Needs Reconciliation <span class="tab-count tnum">{{ reconcileCount() }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'succeeded'" (click)="tab.set('succeeded')">
              Succeeded <span class="tab-count tnum">{{ succeededCount() }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'failed'" (click)="tab.set('failed')">
              Failed <span class="tab-count tnum">{{ failedCount() }}</span>
            </button>
          </div>

          <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
            <div class="inline-search" style="min-width: 210px;">
              <input
                type="search"
                [ngModel]="search()"
                (ngModelChange)="search.set($event)"
                placeholder="Filter Item ID, error, or details..."
              />
            </div>
            <label class="muted" style="font-size: 12px; font-weight: 600;">Action:</label>
            <select
              [ngModel]="actionFilter()"
              (ngModelChange)="actionFilter.set($event)"
              style="height: 32px; padding: 0 10px; border: 1px solid var(--border-strong); border-radius: 8px; background: var(--bg-input); color: var(--text-primary); font-size: 12.5px;"
            >
              <option value="all">All Actions</option>
              <option value="Create">Create (Add)</option>
              <option value="Revise">Revise (Edit / Update)</option>
              <option value="Relist">Relist</option>
              <option value="Delist">Delist (End)</option>
              <option value="BulkUpload">Bulk CSV Upload</option>
            </select>
          </div>
        </div>

        <div class="table-scroll">
        <table class="index-table">
          <thead>
            <tr>
              <th>Action</th>
              <th>eBay Item</th>
              <th>State</th>
              <th>Attempts</th>
              <th>Outcome / Change Details</th>
              <th>Timestamp</th>
              <th style="text-align: right;">Inspect</th>
            </tr>
          </thead>
          <tbody>
            @if (loading() && operations().length === 0) {
              @for (s of [1, 2, 3, 4, 5]; track s) {
                <tr class="empty-row">
                  <td><span class="skel-line" style="width: 68px;"></span></td>
                  <td><span class="skel-line" style="width: 110px;"></span></td>
                  <td><span class="skel-line" style="width: 78px;"></span></td>
                  <td><span class="skel-line" style="width: 24px;"></span></td>
                  <td><span class="skel-line" style="width: 220px;"></span></td>
                  <td><span class="skel-line" style="width: 90px;"></span></td>
                  <td style="text-align: right;"><span class="skel-line" style="width: 64px;"></span></td>
                </tr>
              }
            } @else {
            @for (op of filteredOps(); track op.operationId) {
              <tr (click)="openDetail(op.operationId)">
                <td>
                  <span [class]="actionPillClass(op.action)">{{ op.action }}</span>
                </td>
                <td>
                  <span class="code-chip">{{ op.ebayItemId || op.listingId }}</span>
                </td>
                <td>
                  <span [class]="pillClass(op.state)">{{ op.state }}</span>
                </td>
                <td class="tnum">{{ op.attempts }}</td>
                <td>
                  @if (op.failureCode) {
                    <span style="color: var(--danger); font-size: 12px; font-weight: 600;">{{ op.failureCode }}</span>
                    <span class="muted" style="font-size: 12px;"> — {{ op.failureReason }}</span>
                  } @else if (extractSummary(op.externalIdsJson); as summary) {
                    <span style="font-size: 12px; color: var(--text-primary); font-weight: 500;">{{ summary }}</span>
                  } @else if (op.externalIdsJson) {
                    <span class="mono muted" style="font-size: 11.5px;">{{ op.externalIdsJson }}</span>
                  } @else if (op.state === 'Queued' || op.state === 'Approved' || op.state === 'PendingApproval') {
                    <span class="muted" style="font-size: 12px;">Awaiting worker pickup</span>
                  } @else if (op.state === 'Running' || op.state === 'Verifying') {
                    <span class="muted" style="font-size: 12px;">Executing on eBay...</span>
                  } @else if (op.state === 'Succeeded') {
                    <span style="font-size: 12px; color: var(--text-primary); font-weight: 500;">Completed on eBay</span>
                  } @else if (op.state === 'Cancelled') {
                    <span class="muted" style="font-size: 12px;">Cancelled</span>
                  } @else {
                    <span class="muted" style="font-size: 12px;">—</span>
                  }
                </td>
                <td class="muted tnum" style="font-size: 12px;">{{ op.approvedAt | date:'short' }}</td>
                <td style="text-align: right;" (click)="$event.stopPropagation()">
                  @if (op.state === 'RequiresReconciliation') {
                    <button class="btn accent sm" (click)="reconcile(op.operationId, false)">Check on eBay</button>
                  } @else if (op.state === 'Queued' || op.state === 'Approved' || op.state === 'PendingApproval') {
                    <div style="display: inline-flex; gap: 6px;">
                      <button class="btn sm" (click)="cancel(op.operationId)">Cancel</button>
                      <button class="btn sm" (click)="openDetail(op.operationId)">Timeline</button>
                    </div>
                  } @else {
                    <button class="btn sm" (click)="openDetail(op.operationId)">Timeline</button>
                  }
                </td>
              </tr>
            } @empty {
              <tr class="empty-row">
                <td colspan="7">
                  <div class="empty-box">
                    <div class="empty-title">No tracked operations match</div>
                    Create, edit, delist, bulk-upload, or relist a product to see its tracked timeline here.
                  </div>
                </td>
              </tr>
            }
            }
          </tbody>
        </table>
        </div>

        @if (totalOps() > 0) {
          <div style="display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; padding: 12px 16px; border-top: 1px solid var(--border-hairline); font-size: 12.5px;">
            <div class="muted tnum">
              Showing <strong>{{ pageStart() | number }}–{{ pageEnd() | number }}</strong> of <strong>{{ totalOps() | number }}</strong> operations
            </div>
            <div style="display: flex; align-items: center; gap: 10px; flex-wrap: wrap;">
              <label style="display: inline-flex; align-items: center; gap: 6px; margin: 0; font-size: 12px; color: var(--text-muted);">
                Per page
                <select [ngModel]="pageSize()" (ngModelChange)="setPageSize($event)" style="width: auto; padding: 4px 8px; font-size: 12px;">
                  <option [ngValue]="25">25</option>
                  <option [ngValue]="50">50</option>
                  <option [ngValue]="100">100</option>
                </select>
              </label>
              <button type="button" class="btn sm" [disabled]="page() <= 1 || loading()" (click)="goToPage(page() - 1)">← Prev</button>
              <span class="tnum" style="font-size: 12px; font-weight: 600;">Page {{ page() }} / {{ totalPages() }}</span>
              <button type="button" class="btn sm" [disabled]="page() >= totalPages() || loading()" (click)="goToPage(page() + 1)">Next →</button>
            </div>
          </div>
        }
      </div>

      @if (selectedOp(); as op) {
        <div class="drawer-backdrop" (click)="selectedOp.set(null)">
          <aside class="drawer-panel" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">Operation Audit Trail</div>
                <h2 class="mono">{{ op.operationId }}</h2>
              </div>
              <button class="btn sm" (click)="selectedOp.set(null)">Close</button>
            </div>

            <div class="drawer-body">
              <div style="display: flex; gap: 6px; margin-bottom: 12px;">
                <span [class]="actionPillClass(op.action)">{{ op.action }}</span>
                <span [class]="pillClass(op.state)">{{ op.state }}</span>
              </div>

              <dl class="prop-list tnum">
                <dt>eBay Item ID</dt><dd class="mono">{{ op.ebayItemId }}</dd>
                <dt>Attempts</dt><dd>{{ op.attempts }}</dd>
                <dt>Approved At</dt><dd>{{ op.approvedAt | date:'medium' }}</dd>
                <dt>Updated At</dt><dd>{{ op.updatedAt | date:'medium' }}</dd>
              </dl>

              <h3 style="font-size: 13px; margin: 16px 0 6px;">State Transitions</h3>
              <div class="timeline">
                @for (evt of op.events ?? []; track evt.eventId) {
                  <div class="timeline-step">
                    <div style="font-weight: 600; font-size: 12.5px;">
                      {{ evt.fromState ? evt.fromState + ' → ' : '' }}{{ evt.toState }}
                    </div>
                    <div class="muted" style="font-size: 11.5px;">{{ evt.at | date:'medium' }}</div>
                    @if (extractDiffs(evt.detailJson).length > 0) {
                      <div style="display: flex; flex-direction: column; gap: 4px; margin-top: 6px;">
                        @for (c of extractDiffs(evt.detailJson); track c.field) {
                          <div style="display: flex; justify-content: space-between; gap: 10px; padding: 4px 8px; border-radius: 6px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline); font-size: 11.5px;">
                            <strong>{{ c.field }}</strong>
                            <span class="tnum">
                              <span style="color: var(--danger); text-decoration: line-through;">{{ c.oldValue }}</span>
                              <span class="muted" style="margin: 0 5px;">&rarr;</span>
                              <strong style="color: var(--success);">{{ c.newValue }}</strong>
                            </span>
                          </div>
                        }
                      </div>
                    } @else if (evt.detailJson) {
                      <div class="mono muted" style="font-size: 11px; margin-top: 2px;">{{ evt.detailJson }}</div>
                    }
                  </div>
                }
              </div>
            </div>

            @if (op.state === 'RequiresReconciliation') {
              <div class="drawer-foot">
                <button class="btn" (click)="reconcile(op.operationId, false)">Check on eBay</button>
                <button class="btn accent" (click)="reconcile(op.operationId, true)">Check &amp; Approve Retry</button>
              </div>
            } @else if (op.state === 'Queued' || op.state === 'Approved' || op.state === 'PendingApproval') {
              <div class="drawer-foot">
                <button class="btn danger" (click)="cancel(op.operationId)">Cancel Operation</button>
              </div>
            }
          </aside>
        </div>
      }
    </div>
  `
})
export class OperationsComponent implements OnInit, OnDestroy {
  private readonly api = inject(RelisterApiService);
  private pollTimer: ReturnType<typeof setInterval> | null = null;

  operations = signal<OperationDto[]>([]);
  selectedOp = signal<OperationDto | null>(null);
  tab = signal<OpFilter>('all');
  actionFilter = signal<string>('all');
  search = signal('');
  loading = signal(false);

  page = signal(1);
  pageSize = signal(25);
  totalOps = signal(0);

  readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalOps() / this.pageSize())));
  readonly pageStart = computed(() => this.totalOps() === 0 ? 0 : (this.page() - 1) * this.pageSize() + 1);
  readonly pageEnd = computed(() => Math.min(this.totalOps(), this.page() * this.pageSize()));

  readonly reconcileCount = computed(() => this.operations().filter(x => x.state === 'RequiresReconciliation').length);
  readonly succeededCount = computed(() => this.operations().filter(x => x.state === 'Succeeded').length);
  readonly failedCount = computed(() => this.operations().filter(x => x.state === 'Failed').length);
  readonly hasActiveJobs = computed(() => this.operations().some(x =>
    x.state === 'Queued' || x.state === 'Running' || x.state === 'Approved' || x.state === 'Verifying'
  ));

  readonly filteredOps = computed(() => {
    let ops = this.operations();
    if (this.actionFilter() !== 'all') {
      ops = ops.filter(x => x.action === this.actionFilter());
    }
    const q = this.search().trim().toLowerCase();
    if (q) {
      ops = ops.filter(x =>
        (x.ebayItemId ?? '').toLowerCase().includes(q)
        || (x.listingId ?? '').toLowerCase().includes(q)
        || (x.failureCode ?? '').toLowerCase().includes(q)
        || (x.failureReason ?? '').toLowerCase().includes(q)
        || (x.externalIdsJson ?? '').toLowerCase().includes(q)
      );
    }
    switch (this.tab()) {
      case 'reconcile': return ops.filter(x => x.state === 'RequiresReconciliation');
      case 'succeeded': return ops.filter(x => x.state === 'Succeeded');
      case 'failed': return ops.filter(x => x.state === 'Failed');
      default: return ops;
    }
  });

  @HostListener('window:keydown.escape')
  onEscape(): void {
    if (this.selectedOp()) {
      this.selectedOp.set(null);
    }
  }

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  ngOnDestroy(): void {
    this.stopPolling();
  }

  async load(silent = false): Promise<void> {
    if (!silent) this.loading.set(true);
    try {
      const res = await firstValueFrom(this.api.getOperations(this.page(), this.pageSize()));
      this.operations.set(res.items);
      this.totalOps.set(res.total);
      this.syncPollingState();
    } finally {
      if (!silent) this.loading.set(false);
    }
  }

  async goToPage(nextPage: number): Promise<void> {
    const clamped = Math.max(1, Math.min(this.totalPages(), nextPage));
    if (clamped === this.page()) return;
    this.page.set(clamped);
    await this.load();
  }

  async setPageSize(size: number): Promise<void> {
    this.pageSize.set(Number(size) || 25);
    this.page.set(1);
    await this.load();
  }

  private syncPollingState(): void {
    if (this.hasActiveJobs()) {
      if (!this.pollTimer) {
        this.pollTimer = setInterval(() => {
          void this.load(true);
        }, 5000);
      }
    } else {
      this.stopPolling();
    }
  }

  private stopPolling(): void {
    if (this.pollTimer) {
      clearInterval(this.pollTimer);
      this.pollTimer = null;
    }
  }

  async openDetail(operationId: string): Promise<void> {
    const detail = await firstValueFrom(this.api.getOperationById(operationId));
    this.selectedOp.set(detail);
  }

  async reconcile(operationId: string, retry: boolean): Promise<void> {
    const updated = await firstValueFrom(this.api.reconcileOperation(operationId, retry));
    this.selectedOp.set(updated);
    await this.load();
  }

  async cancel(operationId: string): Promise<void> {
    const updated = await firstValueFrom(this.api.cancelOperation(operationId));
    if (this.selectedOp()?.operationId === operationId) {
      this.selectedOp.set(updated);
    }
    await this.load();
  }

  actionPillClass(action: string): string {
    switch (action) {
      case 'Create': return 'pill ok';
      case 'BulkUpload': return 'pill info';
      case 'Revise': return 'pill warn';
      case 'Delist': return 'pill danger';
      default: return 'pill neutral';
    }
  }

  extractSummary(json?: string): string | null {
    if (!json) return null;
    try {
      const parsed = JSON.parse(json) as { summary?: string; reason?: string; source?: string };
      if (parsed.summary) return parsed.summary;
      if (parsed.reason) return `Reason: ${parsed.reason}`;
      if (parsed.source) return `Source: ${parsed.source}`;
      return null;
    } catch {
      return null;
    }
  }

  extractDiffs(json?: string): FieldDiffDto[] {
    if (!json) return [];
    try {
      const parsed = JSON.parse(json) as { changes?: Array<{ Field?: string; field?: string; OldValue?: string; oldValue?: string; NewValue?: string; newValue?: string }> };
      if (!Array.isArray(parsed.changes)) return [];
      return parsed.changes
        .map(c => ({
          field: c.field ?? c.Field ?? '',
          oldValue: c.oldValue ?? c.OldValue ?? '—',
          newValue: c.newValue ?? c.NewValue ?? '—'
        }))
        .filter(c => c.field.length > 0);
    } catch {
      return [];
    }
  }

  pillClass(state: OperationState): string {
    switch (state) {
      case 'Succeeded': return 'pill ok';
      case 'Failed':
      case 'Cancelled': return 'pill danger';
      case 'RequiresReconciliation': return 'pill warn';
      case 'Queued':
      case 'Running':
      case 'Verifying': return 'pill info';
      default: return 'pill neutral';
    }
  }
}
