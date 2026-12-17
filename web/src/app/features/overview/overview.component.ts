import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { ToastService } from '../../core/services/toast.service';
import {
  DashboardSummaryDto,
  EbayAccountDto,
  EbayRateLimitDto,
  InventoryCsvImportDto,
  ListingHealthDto,
  OperationDto,
  SafetyLimitsDto
} from '../../core/models/relister.models';

@Component({
  selector: 'app-overview',
  standalone: true,
  imports: [CommonModule, RouterLink],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Dashboard</h1>
          <p class="page-head-sub">Auto-parts eBay catalog health, seller onboarding checklist, and daily route quotas.</p>
        </div>
        <div style="display: flex; gap: 8px;">
          <a class="btn" routerLink="/listings/active">Active Listings</a>
          <a class="btn accent" routerLink="/listings/new">+ Add Product</a>
          <button class="btn primary" (click)="syncNow()" [disabled]="syncing()">
            {{ syncing() ? 'Syncing eBay...' : 'Sync eBay' }}
          </button>
        </div>
      </div>

      @if (loaded() && !isEbayConnected()) {
        <div
          class="polaris-card polaris-card-pad"
          style="margin-bottom: 16px; border: 1px solid var(--accent); background: linear-gradient(135deg, var(--accent-soft) 0%, var(--bg-surface) 60%);"
        >
          <div style="display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 14px;">
            <div style="max-width: 620px;">
              <div class="pill info" style="margin-bottom: 8px; font-weight: 600;">Quick Start · 1 Step Left</div>
              <h2 style="margin: 0 0 4px; font-size: 18px;">Connect your eBay Seller Account to go live</h2>
              <p class="muted" style="margin: 0; font-size: 13px;">
                Sign in with your normal eBay Seller account (no developer keys needed). We automatically sync your active &amp; ended listings right after you connect.
              </p>
            </div>
            <div style="display: flex; gap: 8px; flex-wrap: wrap;">
              <button
                type="button"
                class="btn accent"
                style="height: 40px; padding: 0 18px; font-size: 13.5px;"
                [disabled]="connectingEbay()"
                (click)="connectEbayDirect()"
              >
                {{ connectingEbay() ? 'Opening eBay...' : 'Connect eBay Store →' }}
              </button>
              <a class="btn" style="height: 40px;" routerLink="/imports">Preview Bulk Excel Studio</a>
            </div>
          </div>
        </div>
      }

      @if (summary(); as s) {
        <section class="metric-strip tnum">
          <div class="metric-cell">
            <span class="metric-label">Synced Catalog</span>
            <strong class="metric-val">{{ s.totalListings }}</strong>
            <span class="metric-sub">{{ s.endedCandidatesCount }} ended · {{ s.totalListings - s.endedCandidatesCount }} active</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Eligible Relists</span>
            <strong class="metric-val" style="color: var(--success);">{{ s.eligibleCandidatesCount }}</strong>
            <span class="metric-sub">{{ s.blockedCandidatesCount }} safety blocked</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Succeeded Ops</span>
            <strong class="metric-val">{{ s.operationsSucceeded }}</strong>
            <span class="metric-sub">{{ s.operationsFailed }} failed</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Needs Reconciliation</span>
            <strong class="metric-val" [style.color]="s.operationsRequiresReconciliation > 0 ? 'var(--warning)' : 'var(--text-primary)'">
              {{ s.operationsRequiresReconciliation }}
            </strong>
            <span class="metric-sub">Ambiguous timeouts paused</span>
          </div>
        </section>
      } @else {
        <section class="metric-strip" aria-hidden="true">
          <div class="metric-cell"><span class="metric-label">Synced Catalog</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
          <div class="metric-cell"><span class="metric-label">Eligible Relists</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
          <div class="metric-cell"><span class="metric-label">Succeeded Ops</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
          <div class="metric-cell"><span class="metric-label">Needs Reconciliation</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
        </section>
      }

      <div class="overview-grid">
        <!-- Left: Catalog Health Score + Setup Checklist + Recent Operations -->
        <div>
          @if (health(); as h) {
            <div class="polaris-card polaris-card-pad" style="margin-bottom: 14px;">
              <div style="display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 10px;">
                <div>
                  <h2 style="margin: 0; font-size: 15px;">Catalog Listing Health</h2>
                  <div class="muted" style="font-size: 12px;">Automated audit across your {{ h.activeCount | number }} active used auto parts.</div>
                </div>
                <span
                  class="pill tnum"
                  style="font-size: 13px; font-weight: 700; padding: 4px 10px;"
                  [class.ok]="h.healthScore >= 85"
                  [class.warn]="h.healthScore >= 60 && h.healthScore < 85"
                  [class.danger]="h.healthScore < 60"
                >
                  {{ h.healthScore }}% Health
                </span>
              </div>

              <div class="bar-track" style="height: 8px; margin-bottom: 14px;">
                <div
                  class="bar-fill"
                  [style.width.%]="h.healthScore"
                  [style.background]="h.healthScore >= 85 ? 'var(--success)' : (h.healthScore >= 60 ? 'var(--warning)' : 'var(--danger)')"
                ></div>
              </div>

              <div style="display: grid; grid-template-columns: repeat(auto-fit, minmax(145px, 1fr)); gap: 8px;" class="tnum">
                <a routerLink="/listings/active" class="setup-step" style="text-decoration: none; color: inherit; padding: 10px;">
                  <div>
                    <div class="muted" style="font-size: 11px;">Missing Photos</div>
                    <strong style="font-size: 16px;" [style.color]="h.missingPhotosCount > 0 ? 'var(--danger)' : 'var(--success)'">{{ h.missingPhotosCount | number }}</strong>
                  </div>
                </a>
                <a routerLink="/listings/active" class="setup-step" style="text-decoration: none; color: inherit; padding: 10px;">
                  <div>
                    <div class="muted" style="font-size: 11px;">Missing OE / MPN</div>
                    <strong style="font-size: 16px;" [style.color]="h.missingPartNumbersCount > 0 ? 'var(--warning)' : 'var(--success)'">{{ h.missingPartNumbersCount | number }}</strong>
                  </div>
                </a>
                <a routerLink="/listings/active" class="setup-step" style="text-decoration: none; color: inherit; padding: 10px;">
                  <div>
                    <div class="muted" style="font-size: 11px;">Missing Fitment</div>
                    <strong style="font-size: 16px;" [style.color]="h.missingFitmentCount > 0 ? 'var(--info)' : 'var(--success)'">{{ h.missingFitmentCount | number }}</strong>
                  </div>
                </a>
                <a routerLink="/listings/active" class="setup-step" style="text-decoration: none; color: inherit; padding: 10px;">
                  <div>
                    <div class="muted" style="font-size: 11px;">Low Stock (&le;5)</div>
                    <strong style="font-size: 16px;" [style.color]="h.lowStockCount > 0 ? 'var(--warning)' : 'var(--text-primary)'">{{ h.lowStockCount | number }}</strong>
                  </div>
                </a>
              </div>
            </div>
          }

          <div class="polaris-card polaris-card-pad">
            <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 12px;">
              <div>
                <h2 style="margin: 0; font-size: 15px;">Workspace Quick-Start Checklist</h2>
                <div class="muted" style="font-size: 12px;">Complete these steps to start syncing and pushing live eBay listings.</div>
              </div>
              <span class="pill info tnum">{{ completedSteps() }} / 3 ready</span>
            </div>

            <div style="display: flex; flex-direction: column; gap: 8px;">
              <div class="setup-step">
                <div class="setup-step-left">
                  <div class="step-circle" [class.done]="isEbayConnected()">{{ isEbayConnected() ? '✓' : '1' }}</div>
                  <div>
                    <div style="font-weight: 600; font-size: 13px;">Connect eBay Seller Account</div>
                    <div class="muted" style="font-size: 12px;">
                      {{ isEbayConnected() ? 'Connected as ' + account()!.ebayUserId : '1-click OAuth link with AES-256-GCM encrypted refresh token' }}
                    </div>
                  </div>
                </div>
                <a class="btn sm" routerLink="/ebay-connection">{{ isEbayConnected() ? 'Manage' : 'Connect' }}</a>
              </div>

              <div class="setup-step">
                <div class="setup-step-left">
                  <div class="step-circle" [class.done]="(summary()?.totalListings ?? 0) > 0">
                    {{ (summary()?.totalListings ?? 0) > 0 ? '✓' : '2' }}
                  </div>
                  <div>
                    <div style="font-weight: 600; font-size: 13px;">Sync Existing Listings &amp; Routes</div>
                    <div class="muted" style="font-size: 12px;">
                      {{ (summary()?.totalListings ?? 0) > 0 ? summary()!.totalListings + ' listings cached in SQL' : 'Pulls Active & Ended listings and tags CreatedVia route' }}
                    </div>
                  </div>
                </div>
                <button class="btn sm" (click)="syncNow()" [disabled]="syncing()">Sync now</button>
              </div>

              <div class="setup-step">
                <div class="setup-step-left">
                  <div class="step-circle" [class.done]="!!latestCsv()">{{ latestCsv() ? '✓' : '3' }}</div>
                  <div>
                    <div style="font-weight: 600; font-size: 13px;">Upload Fail-Closed Stock CSV</div>
                    <div class="muted" style="font-size: 12px;">
                      {{ latestCsv() ? latestCsv()!.fileName + ' (' + latestCsv()!.rowCount + ' SKUs)' : 'Optional: blocks zero-stock or unmapped SKUs before relist' }}
                    </div>
                  </div>
                </div>
                <a class="btn sm" routerLink="/inventory-csv">{{ latestCsv() ? 'Update' : 'Upload CSV' }}</a>
              </div>
            </div>
          </div>

          <div class="polaris-card">
            <div class="index-toolbar">
              <strong style="font-size: 13.5px;">Recent Operations</strong>
              <a class="btn sm" routerLink="/operations">View all</a>
            </div>
            <div class="table-scroll">
            <table class="index-table">
              <tbody>
                @for (op of recentOps(); track op.operationId) {
                  <tr routerLink="/operations">
                    <td><span class="code-chip">{{ op.ebayItemId || op.listingId }}</span></td>
                    <td><span class="pill neutral">{{ op.state }}</span></td>
                    <td class="muted tnum" style="text-align: right; font-size: 12px;">{{ op.updatedAt | date:'short' }}</td>
                  </tr>
                } @empty {
                  <tr class="empty-row">
                    <td colspan="3">
                      <div class="empty-box" style="padding: 24px 16px;">
                        <div class="empty-title">No operations executed yet</div>
                        Create a product in <a routerLink="/listings/new">Add Product</a> or approve a relist in <a routerLink="/listings/ended">Ended Listings</a>.
                      </div>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
            </div>
          </div>
        </div>

        <!-- Right: Workspace Daily Safety Caps + Live eBay API Quota Meter -->
        <div>
          <div class="polaris-card polaris-card-pad" style="margin-bottom: 14px;">
            <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px;">
              <div>
                <h2 style="margin: 0 0 2px; font-size: 15px;">Workspace Daily Safety Caps</h2>
                <div class="muted" style="font-size: 12px;">Auto-pauses bulk jobs before exceeding your daily limits.</div>
              </div>
              <a class="btn sm" routerLink="/settings">Edit Caps</a>
            </div>

            @if (limits(); as lim) {
              @if (lim.tenantPause || lim.globalPause) {
                <div class="banner danger" style="margin-bottom: 10px;">
                  <strong>Emergency Kill Switch Active</strong> — all live eBay mutations are paused.
                </div>
              }

              <div class="route-meter tnum">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Create / Bulk Upload</span>
                  <span>{{ lim.createUsedToday | number }} / {{ lim.dailyCreateCap | number }}</span>
                </div>
                <div class="bar-track" style="margin-top: 5px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.createUsedToday, lim.dailyCreateCap)" [style.background]="pct(lim.createUsedToday, lim.dailyCreateCap) >= 90 ? 'var(--danger)' : 'var(--accent)'"></div>
                </div>
              </div>

              <div class="route-meter tnum">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Edit / Revise</span>
                  <span>{{ lim.reviseUsedToday | number }} / {{ lim.dailyReviseCap | number }}</span>
                </div>
                <div class="bar-track" style="margin-top: 5px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.reviseUsedToday, lim.dailyReviseCap)"></div>
                </div>
              </div>

              <div class="route-meter tnum">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Relist</span>
                  <span>{{ lim.relistUsedToday | number }} / {{ lim.dailyRelistCap | number }}</span>
                </div>
                <div class="bar-track" style="margin-top: 5px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.relistUsedToday, lim.dailyRelistCap)"></div>
                </div>
              </div>

              <div class="route-meter tnum" style="margin-bottom: 0;">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Delist / End</span>
                  <span>{{ lim.delistUsedToday | number }} / {{ lim.dailyDelistCap | number }}</span>
                </div>
                <div class="bar-track" style="margin-top: 5px;">
                  <div class="bar-fill" [style.width.%]="pct(lim.delistUsedToday, lim.dailyDelistCap)"></div>
                </div>
              </div>
            }
          </div>

          <div class="polaris-card polaris-card-pad">
            <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px;">
              <div>
                <h2 style="margin: 0 0 2px; font-size: 15px;">Live eBay API Quota Meter</h2>
                <div class="muted" style="font-size: 12px;">Real-time developer quotas from eBay Analytics API.</div>
              </div>
              <button type="button" class="btn sm" [disabled]="loadingQuota()" (click)="loadRateLimits()">
                {{ loadingQuota() ? 'Checking...' : 'Refresh' }}
              </button>
            </div>

            @if (rateLimits().length > 0) {
              @for (q of rateLimits().slice(0, 6); track q.apiName + ':' + q.resourceName) {
                <div class="route-meter tnum">
                  <div style="display: flex; justify-content: space-between; font-size: 12px; font-weight: 600;">
                    <span class="mono">{{ q.apiName }} · {{ q.resourceName }}</span>
                    <span>{{ q.remaining | number }} / {{ q.limit | number }} left</span>
                  </div>
                  <div class="bar-track" style="margin-top: 5px;">
                    <div class="bar-fill" [style.width.%]="pct(q.limit - q.remaining, q.limit)"></div>
                  </div>
                  <div class="muted" style="font-size: 11px; margin-top: 3px;">
                    Resets {{ q.resetAt | date:'short' }}
                  </div>
                </div>
              }
            } @else {
              <div class="route-meter tnum">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Sell Inventory API</span>
                  <span class="muted">2,000,000 calls / day</span>
                </div>
                <div class="muted" style="font-size: 11.5px; margin-top: 2px;">Bulk 25-item Create/Offer + parallel Publish / Withdraw.</div>
              </div>
              <div class="route-meter tnum">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Sell Feed API (Production)</span>
                  <span class="muted">100,000 calls / day</span>
                </div>
                <div class="muted" style="font-size: 11.5px; margin-top: 2px;">FX_LISTING up to 150,000 lines / 14.9 MB per file.</div>
              </div>
              <div class="route-meter tnum" style="margin-bottom: 0;">
                <div style="display: flex; justify-content: space-between; font-size: 12.5px; font-weight: 600;">
                  <span>Taxonomy &amp; Trading API</span>
                  <span class="muted">5,000 calls / day (default)</span>
                </div>
                <div class="muted" style="font-size: 11.5px; margin-top: 2px;">Cached in SQL; apply for Application Growth Check for 1.5M/day Trading.</div>
              </div>
            }
          </div>
        </div>
      </div>
    </div>
  `
})
export class OverviewComponent implements OnInit {
  private readonly api = inject(RelisterApiService);
  private readonly toast = inject(ToastService);

  summary = signal<DashboardSummaryDto | null>(null);
  health = signal<ListingHealthDto | null>(null);
  limits = signal<SafetyLimitsDto | null>(null);
  rateLimits = signal<EbayRateLimitDto[]>([]);
  loadingQuota = signal(false);
  account = signal<EbayAccountDto | null>(null);
  latestCsv = signal<InventoryCsvImportDto | null>(null);
  recentOps = signal<OperationDto[]>([]);
  loaded = signal(false);
  syncing = signal(false);
  connectingEbay = signal(false);

  readonly isEbayConnected = computed(() => this.account()?.status === 'Active');

  async connectEbayDirect(): Promise<void> {
    this.connectingEbay.set(true);
    try {
      const callbackUri = `${window.location.origin}/ebay-connection`;
      const res = await firstValueFrom(this.api.getConnectUrl(callbackUri));
      window.location.href = res.authorizationUrl;
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail
        ?? 'Could not start eBay OAuth connection.';
      this.toast.show('danger', 'eBay Connect failed', detail);
      this.connectingEbay.set(false);
    }
  }

  pct(used: number, cap: number): number {
    if (!cap || cap <= 0) return 0;
    return Math.min(100, Math.round((used / cap) * 100));
  }

  readonly completedSteps = computed(() => {
    let count = 0;
    if (this.isEbayConnected()) count++;
    if ((this.summary()?.totalListings ?? 0) > 0) count++;
    if (this.latestCsv()) count++;
    return count;
  });

  readonly capPercent = computed(() => {
    const s = this.summary();
    if (!s || s.dailyOperationCap <= 0) return 0;
    return Math.min(100, Math.round((s.dailyOperationsUsed / s.dailyOperationCap) * 100));
  });

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  async load(): Promise<void> {
    const [sum, ops, h, lim, acc, csv] = await Promise.all([
      firstValueFrom(this.api.getDashboardSummary()),
      firstValueFrom(this.api.getOperations(1, 5)),
      firstValueFrom(this.api.getListingHealth()).catch(() => null),
      firstValueFrom(this.api.getSafetyLimits()).catch(() => null),
      firstValueFrom(this.api.getEbayAccount()).catch(() => null),
      firstValueFrom(this.api.getLatestCsv()).catch(() => null)
    ]);
    this.summary.set(sum);
    this.recentOps.set(ops.items);
    this.health.set(h);
    this.limits.set(lim);
    this.account.set(acc);
    this.latestCsv.set(csv);
    this.loaded.set(true);

    void this.loadRateLimits();
  }

  async loadRateLimits(): Promise<void> {
    this.loadingQuota.set(true);
    try {
      const list = await firstValueFrom(this.api.getEbayRateLimits());
      this.rateLimits.set(list);
    } catch {
      this.rateLimits.set([]);
    } finally {
      this.loadingQuota.set(false);
    }
  }

  async syncNow(): Promise<void> {
    this.syncing.set(true);
    try {
      const res = await firstValueFrom(this.api.syncListings());
      this.toast.show('ok', 'Listings synced', `Updated ${res.syncedCount} listings from eBay.`);
      await this.load();
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Connect an eBay account first.';
      this.toast.show('danger', 'Sync failed', detail);
    } finally {
      this.syncing.set(false);
    }
  }
}
