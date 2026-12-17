import { Component, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { ToastService } from '../../core/services/toast.service';
import { DashboardSummaryDto, ListingDto, RelistPreviewResponse } from '../../core/models/relister.models';

type CandidateTab = 'all' | 'eligible' | 'blocked' | 'fitment';

@Component({
  selector: 'app-candidates',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Ended Listings</h1>
          <p class="page-head-sub">Ended &amp; unsold eBay listings evaluated by safety rules. Inspect any listing to approve relisting.</p>
        </div>
        <div style="display: flex; gap: 8px;">
          <a class="btn" routerLink="/listings/active">Active Listings</a>
          <a class="btn" routerLink="/listings/new">+ Add Product</a>
          <button class="btn primary" (click)="syncNow()" [disabled]="syncing()">
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
              <path d="M21 12a9 9 0 0 0-9-9 9.75 9.75 0 0 0-6.74 2.74L3 8" />
              <path d="M3 3v5h5" />
              <path d="M3 12a9 9 0 0 0 9 9 9.75 9.75 0 0 0 6.74-2.74L21 16" />
              <path d="M16 16h5v5" />
            </svg>
            {{ syncing() ? 'Syncing eBay...' : 'Sync eBay' }}
          </button>
        </div>
      </div>

      @if (summary(); as s) {
        <section class="metric-strip tnum">
          <div class="metric-cell">
            <span class="metric-label">Ended Listings</span>
            <strong class="metric-val">{{ s.endedCandidatesCount }}</strong>
            <span class="metric-sub">of {{ s.totalListings }} synced listings</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Eligible</span>
            <strong class="metric-val" style="color: var(--success);">{{ s.eligibleCandidatesCount }}</strong>
            <span class="metric-sub">Ready for approval</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Blocked</span>
            <strong class="metric-val" style="color: var(--warning);">{{ s.blockedCandidatesCount }}</strong>
            <span class="metric-sub">Prevented by safety rules</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">
              <span>Daily Relist Cap</span>
              <span>{{ capPercentage() }}%</span>
            </span>
            <strong class="metric-val">{{ s.dailyOperationsUsed }} <span class="muted" style="font-size: 13px; font-weight: 500;">/ {{ s.dailyOperationCap }}</span></strong>
            <div class="bar-track"><div class="bar-fill" [style.width.%]="capPercentage()"></div></div>
          </div>
        </section>
      }

      @if (message()) {
        <div class="banner ok">
          <strong>Queued:</strong> {{ message() }}
        </div>
      }
      @if (errorMsg()) {
        <div class="banner danger">{{ errorMsg() }}</div>
      }

      <div class="polaris-card">
        <div class="index-toolbar">
          <div class="tab-strip">
            <button type="button" class="tab-btn" [class.active]="tab() === 'all'" (click)="setTab('all')">
              All <span class="tab-count tnum">{{ allCount() | number }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'eligible'" (click)="setTab('eligible')">
              Eligible <span class="tab-count tnum">{{ eligibleCount() | number }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'blocked'" (click)="setTab('blocked')">
              Blocked <span class="tab-count tnum">{{ blockedCount() | number }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'fitment'" (click)="setTab('fitment')">
              Has Fitment <span class="tab-count tnum">{{ fitmentCount() | number }}</span>
            </button>
          </div>

          <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
            <select [ngModel]="sort()" (ngModelChange)="setSort($event)" style="width: auto; padding: 6px 10px; font-size: 12.5px;" title="Sort ended listings">
              <option value="newest">Sort: Recently Ended</option>
              <option value="price_desc">Price: High &rarr; Low</option>
              <option value="price_asc">Price: Low &rarr; High</option>
              <option value="title_asc">Title: A &rarr; Z</option>
            </select>
            <div class="inline-search">
              <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" style="color: var(--text-muted);">
                <circle cx="11" cy="11" r="8" />
                <line x1="21" y1="21" x2="16.65" y2="16.65" />
              </svg>
              <input type="search" [(ngModel)]="search" (ngModelChange)="onSearchChange()" placeholder="Filter Item ID, SKU, or title..." (keyup.enter)="load()" />
            </div>
          </div>
        </div>

        @if (loadingPage()) {
          <div style="padding: 10px 16px; font-size: 12px; color: var(--text-muted); border-bottom: 1px solid var(--border-hairline); background: var(--surface-subtle);">
            Loading page {{ page() }} from server...
          </div>
        }

        <div class="table-scroll">
        <table class="index-table">
          <thead>
            <tr>
              <th>Listing</th>
              <th>SKU</th>
              <th>Price &amp; Stock</th>
              <th>Eligibility</th>
              <th style="text-align: right;">Action</th>
            </tr>
          </thead>
          <tbody>
            @if (loadingPage() && pagedListings().length === 0) {
              @for (s of [1, 2, 3, 4, 5]; track s) {
                <tr class="empty-row">
                  <td><span class="skel-line" style="width: 240px;"></span></td>
                  <td><span class="skel-line" style="width: 90px;"></span></td>
                  <td><span class="skel-line" style="width: 72px;"></span></td>
                  <td><span class="skel-line" style="width: 96px;"></span></td>
                  <td style="text-align: right;"><span class="skel-line" style="width: 110px;"></span></td>
                </tr>
              }
            } @else {
            @for (item of pagedListings(); track item.listingId) {
              <tr (click)="inspectListing(item)">
                <td>
                  <div class="item-cell">
                    <div class="part-thumb" aria-hidden="true">
                      <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
                        <circle cx="12" cy="12" r="3" />
                        <path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 0 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 0 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 0 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 0 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1Z" />
                      </svg>
                    </div>
                    <div>
                      <div class="item-title">{{ item.title }}</div>
                      <div class="item-sub">
                        <span class="mono">{{ item.ebayItemId }}</span>
                        <span>·</span>
                        <span>{{ item.format }}</span>
                        <span>·</span>
                        <span>{{ item.managementSource }}</span>
                        @if (item.hasFitment) {
                          <span class="pill info" style="padding: 0 6px; font-size: 10.5px;">Fitment</span>
                        }
                      </div>
                    </div>
                  </div>
                </td>
                <td>
                  @if (item.sku) {
                    <span class="code-chip">{{ item.sku }}</span>
                  } @else {
                    <span class="muted">—</span>
                  }
                </td>
                <td class="tnum">
                  <div style="font-weight: 600;">{{ item.price | currency:item.currency }}</div>
                  <div class="muted" style="font-size: 11.5px;">{{ item.quantity }} observed on eBay</div>
                </td>
                <td>
                  @if (item.isEligible) {
                    <span class="pill ok">Eligible</span>
                  } @else {
                    <span class="pill danger">Blocked ({{ item.blockers.length }})</span>
                    @if (item.blockers[0]; as b) {
                      <div class="muted" style="font-size: 11.5px; margin-top: 3px;">{{ b.code }}</div>
                    }
                  }
                </td>
                <td style="text-align: right;" (click)="$event.stopPropagation()">
                  <div style="display: inline-flex; gap: 6px;">
                    @if (item.ebayItemUrl) {
                      <a
                        class="btn sm"
                        [href]="item.ebayItemUrl"
                        target="_blank"
                        rel="noopener noreferrer"
                        title="Open listing on eBay in a new tab"
                      >View on eBay ↗</a>
                    }
                    <button class="btn sm" [class.accent]="item.isEligible" (click)="inspectListing(item)">
                      {{ item.isEligible ? 'Review & Relist' : 'Inspect' }}
                    </button>
                  </div>
                </td>
              </tr>
            } @empty {
              <tr class="empty-row">
                <td colspan="5">
                  <div class="empty-box">
                    <div class="empty-title">No ended listings found</div>
                    Connect your eBay account and click <strong>Sync eBay</strong> to pull ended listings, or add a new product.
                  </div>
                </td>
              </tr>
            }
            }
          </tbody>
        </table>
        </div>

        @if (totalCount() > 0) {
          <div style="display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; padding: 12px 16px; border-top: 1px solid var(--border-hairline); font-size: 12.5px;">
            <div class="muted tnum">
              Showing <strong>{{ pageStart() | number }}–{{ pageEnd() | number }}</strong> of <strong>{{ totalCount() | number }}</strong> ended listings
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
              <div style="display: inline-flex; align-items: center; gap: 4px;">
                <button type="button" class="btn sm" [disabled]="page() <= 1 || loadingPage()" (click)="goToPage(1)">«</button>
                <button type="button" class="btn sm" [disabled]="page() <= 1 || loadingPage()" (click)="goToPage(page() - 1)">Prev</button>
                <span class="tnum" style="padding: 0 8px; font-weight: 600;">Page {{ page() }} / {{ totalPages() }}</span>
                <button type="button" class="btn sm" [disabled]="page() >= totalPages() || loadingPage()" (click)="goToPage(page() + 1)">Next</button>
                <button type="button" class="btn sm" [disabled]="page() >= totalPages() || loadingPage()" (click)="goToPage(totalPages())">»</button>
              </div>
            </div>
          </div>
        }
      </div>

      <!-- Linear / Shopify Slide-Over Inspector Drawer -->
      @if (inspectedListing(); as item) {
        <div class="drawer-backdrop" (click)="closeDrawer()">
          <aside class="drawer-panel" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">Listing Inspector</div>
                <h2>{{ item.title }}</h2>
              </div>
              <button class="btn sm" (click)="closeDrawer()">Close</button>
            </div>

            <div class="drawer-body">
              <div style="display: flex; gap: 6px; flex-wrap: wrap; margin-bottom: 12px;">
                <span class="code-chip">{{ item.ebayItemId }}</span>
                @if (item.sku) {
                  <span class="code-chip">{{ item.sku }}</span>
                }
                <span class="pill neutral">{{ item.format }}</span>
                <span class="pill neutral">{{ item.managementSource }}</span>
                @if (item.hasFitment) {
                  <span class="pill info">Fitment Data</span>
                }
              </div>

              @if (previewLoading()) {
                <div class="banner info">Computing live eligibility &amp; PreviewHash...</div>
              } @else if (preview(); as p) {
                <div class="banner" [class.ok]="p.isEligible" [class.danger]="!p.isEligible">
                  <div>
                    <strong>{{ p.isEligible ? 'Ready for Seller Approval' : 'Relist Blocked' }}</strong><br />
                    {{ p.exactActionSummary }}
                  </div>
                </div>

                <dl class="prop-list tnum">
                  <dt>Stock Policy</dt><dd><span class="pill info">{{ p.policyApplied }}</span></dd>
                  <dt>Price</dt><dd>{{ p.price | currency:p.currency }}</dd>
                  <dt>Proposed Qty</dt><dd>{{ p.proposedQuantity }}</dd>
                  <dt>PreviewHash</dt><dd class="mono" style="font-size: 11px;">{{ p.previewHash }}</dd>
                </dl>

                @for (b of p.blockers; track b.code) {
                  <div class="banner danger" style="margin-bottom: 8px;">
                    <div><strong>{{ b.code }}</strong> — {{ b.message }}</div>
                  </div>
                }

                @for (w of p.warnings; track w.code) {
                  <div class="banner warn" style="margin-bottom: 8px;">
                    <div><strong>{{ w.code }}</strong> — {{ w.message }}</div>
                  </div>
                }
              }
            </div>

            <div class="drawer-foot">
              <button class="btn" (click)="closeDrawer()">Cancel</button>
              @if (preview(); as p) {
                <button class="btn accent" [disabled]="!p.isEligible || approving()" (click)="approve(p)">
                  {{ approving() ? 'Queueing...' : 'Approve & Queue Relist' }}
                </button>
              }
            </div>
          </aside>
        </div>
      }
    </div>
  `
})
export class CandidatesComponent implements OnInit {
  private readonly api = inject(RelisterApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly toast = inject(ToastService);

  @HostListener('window:keydown.escape')
  onEscape(): void {
    if (this.inspectedListing()) {
      this.closeDrawer();
    }
  }

  listings = signal<ListingDto[]>([]);
  summary = signal<DashboardSummaryDto | null>(null);
  inspectedListing = signal<ListingDto | null>(null);
  preview = signal<RelistPreviewResponse | null>(null);
  previewLoading = signal(false);
  tab = signal<CandidateTab>('all');
  syncing = signal(false);
  approving = signal(false);
  message = signal<string | null>(null);
  errorMsg = signal<string | null>(null);
  search = '';
  page = signal(1);
  pageSize = signal(25);
  sort = signal<'newest' | 'price_asc' | 'price_desc' | 'title_asc'>('newest');
  loadingPage = signal(false);
  totalCount = signal(0);
  allCount = signal(0);
  eligibleCount = signal(0);
  blockedCount = signal(0);
  fitmentCount = signal(0);
  private searchTimer: ReturnType<typeof setTimeout> | null = null;

  readonly pagedListings = computed(() => this.listings());
  readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / this.pageSize())));
  readonly pageStart = computed(() => this.totalCount() === 0 ? 0 : (this.page() - 1) * this.pageSize() + 1);
  readonly pageEnd = computed(() => Math.min(this.totalCount(), this.page() * this.pageSize()));

  setTab(next: CandidateTab): void {
    this.tab.set(next);
    this.page.set(1);
    void this.load();
  }

  setSort(next: 'newest' | 'price_asc' | 'price_desc' | 'title_asc'): void {
    this.sort.set(next);
    this.page.set(1);
    void this.load();
  }

  setPageSize(size: number): void {
    this.pageSize.set(Number(size) || 25);
    this.page.set(1);
    void this.load();
  }

  goToPage(p: number): void {
    const clamped = Math.max(1, Math.min(this.totalPages(), p));
    if (clamped === this.page()) return;
    this.page.set(clamped);
    void this.load();
  }

  onSearchChange(): void {
    if (this.searchTimer) clearTimeout(this.searchTimer);
    this.searchTimer = setTimeout(() => {
      this.page.set(1);
      void this.load();
    }, 300);
  }

  readonly capPercentage = computed(() => {
    const s = this.summary();
    if (!s || s.dailyOperationCap <= 0) return 0;
    return Math.min(100, Math.round((s.dailyOperationsUsed / s.dailyOperationCap) * 100));
  });

  async ngOnInit(): Promise<void> {
    this.route.queryParamMap.subscribe(params => {
      const q = params.get('q') ?? '';
      if (q !== this.search) {
        this.search = q;
        void this.load();
      }
    });
    await this.load();
  }

  async load(): Promise<void> {
    this.loadingPage.set(true);
    try {
      const [paged, sum] = await Promise.all([
        firstValueFrom(this.api.getEndedListingsPaged(this.page(), this.pageSize(), this.tab(), this.search, this.sort())),
        firstValueFrom(this.api.getDashboardSummary())
      ]);
      this.listings.set(paged.items);
      this.totalCount.set(paged.totalCount);
      this.allCount.set(paged.allCount);
      this.eligibleCount.set(paged.eligibleCount);
      this.blockedCount.set(paged.blockedCount);
      this.fitmentCount.set(paged.fitmentCount);
      this.summary.set(sum);
      if (this.page() > this.totalPages()) {
        this.page.set(this.totalPages());
      }
    } catch {
      this.errorMsg.set('Unable to load ended listings.');
    } finally {
      this.loadingPage.set(false);
    }
  }

  async syncNow(): Promise<void> {
    this.syncing.set(true);
    this.message.set(null);
    this.errorMsg.set(null);
    try {
      const res = await firstValueFrom(this.api.syncListings());
      this.toast.show('ok', 'Listings synced', `Synced ${res.syncedCount} listings from eBay.`);
      await this.load();
    } catch (err: unknown) {
      const msg = (err as { error?: { detail?: string } })?.error?.detail ?? 'Sync failed. Connect eBay first.';
      this.errorMsg.set(msg);
      this.toast.show('danger', 'Sync failed', msg);
    } finally {
      this.syncing.set(false);
    }
  }

  async inspectListing(item: ListingDto): Promise<void> {
    this.inspectedListing.set(item);
    this.preview.set(null);
    this.previewLoading.set(true);
    try {
      const p = await firstValueFrom(this.api.previewRelist(item.listingId));
      this.preview.set(p);
    } finally {
      this.previewLoading.set(false);
    }
  }

  closeDrawer(): void {
    this.inspectedListing.set(null);
    this.preview.set(null);
  }

  async approve(p: RelistPreviewResponse): Promise<void> {
    this.approving.set(true);
    this.errorMsg.set(null);
    try {
      const key = crypto.randomUUID();
      const op = await firstValueFrom(this.api.approveRelist(p.listingId, p.previewHash, key));
      this.closeDrawer();
      this.toast.show('ok', 'Relist queued', `Operation ${op.operationId} (${op.state}).`);
      await this.load();
    } catch (err: unknown) {
      const msg = (err as { error?: { detail?: string } })?.error?.detail ?? 'Approval failed.';
      this.errorMsg.set(msg);
      this.toast.show('danger', 'Approval failed', msg);
    } finally {
      this.approving.set(false);
    }
  }
}
