import { Component, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { EbayStatusService } from '../../core/services/ebay-status.service';
import { ToastService } from '../../core/services/toast.service';
import { EbayOrderDto, EbayOrdersSummaryDto } from '../../core/models/relister.models';

type OrderTab = 'all' | 'needs_shipping' | 'shipped' | 'cancelled';

@Component({
  selector: 'app-orders',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Orders &amp; Sold Parts</h1>
          <p class="page-head-sub">
            Live eBay Fulfillment orders with ship-by deadlines and 1-click sold inventory protection.
          </p>
        </div>
        <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
          <select
            [ngModel]="lookbackDays()"
            (ngModelChange)="onDaysChanged($event)"
            aria-label="Order date range"
            style="height: 36px; padding: 0 10px; border: 1px solid var(--border-strong); border-radius: 8px; background: var(--bg-input); color: var(--text-primary); font-size: 13px;"
          >
            <option [ngValue]="7">Last 7 days</option>
            <option [ngValue]="14">Last 14 days</option>
            <option [ngValue]="30">Last 30 days</option>
            <option [ngValue]="60">Last 60 days</option>
            <option [ngValue]="90">Last 90 days</option>
          </select>
          <button
            type="button"
            class="btn"
            [disabled]="syncingSold() || ebayStatus.isDisconnected()"
            (click)="syncSoldInventory()"
            title="Check sold orders and automatically mark Qty=1 parts Ended in SQL"
          >
            {{ syncingSold() ? 'Syncing Sold Stock...' : 'Sync Sold Inventory' }}
          </button>
          <button
            type="button"
            class="btn primary"
            [disabled]="loading()"
            (click)="load()"
          >
            {{ loading() ? 'Loading...' : 'Refresh Orders' }}
          </button>
        </div>
      </div>

      @if (summary(); as s) {
        <section class="metric-strip tnum">
          <div class="metric-cell">
            <span class="metric-label">Total Orders</span>
            <strong class="metric-val">{{ s.totalOrders | number }}</strong>
            <span class="metric-sub">Last {{ s.lookbackDays }} days on eBay</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Needs Shipping</span>
            <strong class="metric-val" [style.color]="s.needsShippingCount > 0 ? 'var(--warning)' : 'var(--success)'">
              {{ s.needsShippingCount | number }}
            </strong>
            <span class="metric-sub">Unfulfilled or in progress</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Shipped / Fulfilled</span>
            <strong class="metric-val" style="color: var(--success);">{{ s.shippedCount | number }}</strong>
            <span class="metric-sub">{{ s.cancelledCount }} cancelled</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Gross Sales</span>
            <strong class="metric-val">{{ s.totalRevenue | currency:s.currency }}</strong>
            <span class="metric-sub">Excludes cancelled orders</span>
          </div>
        </section>
      } @else {
        <section class="metric-strip" aria-hidden="true">
          <div class="metric-cell"><span class="metric-label">Total Orders</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
          <div class="metric-cell"><span class="metric-label">Needs Shipping</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
          <div class="metric-cell"><span class="metric-label">Shipped / Fulfilled</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
          <div class="metric-cell"><span class="metric-label">Gross Sales</span><strong class="metric-val">—</strong><span class="metric-sub">Loading...</span></div>
        </section>
      }

      @if (error()) {
        <div class="banner danger">{{ error() }}</div>
      }

      <div class="polaris-card">
        <div class="index-toolbar">
          <div class="tab-strip">
            <button type="button" class="tab-btn" [class.active]="tab() === 'all'" (click)="tab.set('all')">
              All <span class="tab-count tnum">{{ orders().length }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'needs_shipping'" (click)="tab.set('needs_shipping')">
              Needs Shipping <span class="tab-count tnum">{{ summary()?.needsShippingCount ?? 0 }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'shipped'" (click)="tab.set('shipped')">
              Shipped <span class="tab-count tnum">{{ summary()?.shippedCount ?? 0 }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'cancelled'" (click)="tab.set('cancelled')">
              Cancelled <span class="tab-count tnum">{{ summary()?.cancelledCount ?? 0 }}</span>
            </button>
          </div>

          <div class="inline-search">
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
              <circle cx="11" cy="11" r="8" />
              <line x1="21" y1="21" x2="16.65" y2="16.65" />
            </svg>
            <input
              type="search"
              [ngModel]="search()"
              (ngModelChange)="search.set($event)"
              placeholder="Search Order ID, buyer, SKU, or part title..."
            />
          </div>
        </div>

        <div class="table-scroll">
          <table class="index-table">
            <thead>
              <tr>
                <th>Order &amp; Buyer</th>
                <th>Parts Sold</th>
                <th>Status</th>
                <th>Ship-By</th>
                <th style="text-align: right;">Total</th>
                <th style="text-align: right;">Inspect</th>
              </tr>
            </thead>
            <tbody>
              @if (loading() && orders().length === 0) {
                @for (s of [1, 2, 3, 4]; track s) {
                  <tr class="empty-row">
                    <td><span class="skel-line" style="width: 130px;"></span></td>
                    <td><span class="skel-line" style="width: 240px;"></span></td>
                    <td><span class="skel-line" style="width: 90px;"></span></td>
                    <td><span class="skel-line" style="width: 85px;"></span></td>
                    <td style="text-align: right;"><span class="skel-line" style="width: 65px;"></span></td>
                    <td style="text-align: right;"><span class="skel-line" style="width: 64px;"></span></td>
                  </tr>
                }
              } @else {
                @for (order of filteredOrders(); track order.orderId) {
                  <tr (click)="selectedOrder.set(order)">
                    <td>
                      <div style="display: flex; flex-direction: column; gap: 3px;">
                        <span class="code-chip" style="align-self: flex-start;">{{ order.orderId }}</span>
                        <span class="muted" style="font-size: 12px;">
                          Buyer: <strong style="color: var(--text-primary);">{{ order.buyerUsername }}</strong>
                        </span>
                        <span class="muted tnum" style="font-size: 11.5px;">{{ order.createdAt | date:'short' }}</span>
                      </div>
                    </td>
                    <td>
                      @for (li of order.lineItems.slice(0, 2); track li.lineItemId) {
                        <div style="margin-bottom: 4px;">
                          <div style="font-weight: 600; font-size: 13px;">{{ li.title }}</div>
                          <div class="item-sub">
                            @if (li.sku) {
                              <span class="code-chip">{{ li.sku }}</span>
                            }
                            @if (li.legacyItemId) {
                              <span class="mono">Item {{ li.legacyItemId }}</span>
                            }
                            <span>Qty {{ li.quantity }}</span>
                          </div>
                        </div>
                      }
                      @if (order.lineItems.length > 2) {
                        <span class="muted" style="font-size: 11.5px;">+{{ order.lineItems.length - 2 }} more line item(s)</span>
                      }
                    </td>
                    <td>
                      <div style="display: flex; flex-direction: column; gap: 4px; align-items: flex-start;">
                        <span [class]="fulfillmentPill(order)">{{ fulfillmentLabel(order) }}</span>
                        <span class="pill neutral" style="font-size: 11px;">{{ order.paymentStatus }}</span>
                      </div>
                    </td>
                    <td class="tnum" style="font-size: 12.5px;">
                      @if (order.shipByDate && order.fulfillmentStatus !== 'FULFILLED' && order.cancelState !== 'CANCELED') {
                        <span [style.color]="isShipByUrgent(order.shipByDate) ? 'var(--danger)' : 'var(--text-primary)'" style="font-weight: 600;">
                          {{ order.shipByDate | date:'MMM d, h:mm a' }}
                        </span>
                      } @else if (order.fulfillmentStatus === 'FULFILLED') {
                        <span class="muted">Shipped</span>
                      } @else {
                        <span class="muted">—</span>
                      }
                    </td>
                    <td class="tnum" style="text-align: right; font-weight: 700;">
                      {{ order.totalAmount | currency:order.currency }}
                    </td>
                    <td style="text-align: right;" (click)="$event.stopPropagation()">
                      <button type="button" class="btn sm" (click)="selectedOrder.set(order)">Details</button>
                    </td>
                  </tr>
                } @empty {
                  <tr class="empty-row">
                    <td colspan="6">
                      <div class="empty-box">
                        <div class="empty-title">No eBay orders found in the last {{ lookbackDays() }} days</div>
                        @if (ebayStatus.isDisconnected()) {
                          <p style="margin: 4px 0 12px;">Connect your eBay seller account to view live sales and protect sold stock.</p>
                          <a class="btn accent sm" routerLink="/ebay-connection">Connect eBay Account</a>
                        } @else {
                          <span>Orders placed on your connected eBay store appear here automatically via Sell Fulfillment API.</span>
                        }
                      </div>
                    </td>
                  </tr>
                }
              }
            </tbody>
          </table>
        </div>
      </div>

      <!-- Order Detail Slide-Over Drawer -->
      @if (selectedOrder(); as ord) {
        <div class="drawer-backdrop" (click)="selectedOrder.set(null)">
          <aside class="drawer-panel wide" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">eBay Order Details</div>
                <h2 class="mono">{{ ord.orderId }}</h2>
              </div>
              <button type="button" class="btn sm" (click)="selectedOrder.set(null)">Close</button>
            </div>

            <div class="drawer-body">
              <div style="display: flex; gap: 6px; flex-wrap: wrap; margin-bottom: 12px;">
                <span [class]="fulfillmentPill(ord)">{{ fulfillmentLabel(ord) }}</span>
                <span class="pill neutral">Payment: {{ ord.paymentStatus }}</span>
                @if (ord.shippingService) {
                  <span class="pill info">{{ ord.shippingService }}</span>
                }
              </div>

              <dl class="prop-list tnum">
                <dt>Buyer</dt><dd>{{ ord.buyerUsername }}</dd>
                <dt>Order Total</dt><dd><strong>{{ ord.totalAmount | currency:ord.currency }}</strong></dd>
                <dt>Ordered At</dt><dd>{{ ord.createdAt | date:'medium' }}</dd>
                @if (ord.shipByDate) {
                  <dt>Ship-By Date</dt><dd>{{ ord.shipByDate | date:'medium' }}</dd>
                }
                @if (ord.shipToName) {
                  <dt>Ship To</dt><dd>{{ ord.shipToName }}</dd>
                }
                @if (ord.shipToLocation) {
                  <dt>Destination</dt><dd>{{ ord.shipToLocation }}</dd>
                }
              </dl>

              <h3 style="font-size: 14px; margin: 18px 0 10px;">Sold Parts ({{ ord.lineItems.length }})</h3>
              <div style="display: flex; flex-direction: column; gap: 10px;">
                @for (li of ord.lineItems; track li.lineItemId) {
                  <div class="route-meter" style="margin-bottom: 0;">
                    <div style="display: flex; justify-content: space-between; align-items: flex-start; gap: 10px; flex-wrap: wrap;">
                      <div style="flex: 1; min-width: 200px;">
                        <div style="font-weight: 650; font-size: 13.5px;">{{ li.title }}</div>
                        <div class="item-sub" style="margin-top: 6px;">
                          @if (li.sku) {
                            <span class="code-chip">{{ li.sku }}</span>
                          }
                          @if (li.legacyItemId) {
                            <span class="code-chip">{{ li.legacyItemId }}</span>
                          }
                          <span class="pill neutral">Qty {{ li.quantity }}</span>
                          <span class="pill neutral">{{ li.fulfillmentStatus }}</span>
                        </div>
                      </div>
                      <div style="text-align: right;">
                        <div class="tnum" style="font-weight: 750; font-size: 15px;">{{ li.lineTotal | currency:li.currency }}</div>
                        @if (li.ebayItemUrl) {
                          <a
                            class="btn sm"
                            style="margin-top: 6px;"
                            [href]="li.ebayItemUrl"
                            target="_blank"
                            rel="noopener noreferrer"
                          >View on eBay ↗</a>
                        }
                      </div>
                    </div>
                  </div>
                }
              </div>
            </div>

            <div class="drawer-foot">
              <button type="button" class="btn" (click)="syncSoldInventory()" [disabled]="syncingSold()">
                {{ syncingSold() ? 'Syncing...' : 'Sync Sold Stock' }}
              </button>
              <button type="button" class="btn primary" (click)="selectedOrder.set(null)">Done</button>
            </div>
          </aside>
        </div>
      }
    </div>
  `
})
export class OrdersComponent implements OnInit {
  private readonly api = inject(RelisterApiService);
  readonly ebayStatus = inject(EbayStatusService);
  private readonly toast = inject(ToastService);

  summary = signal<EbayOrdersSummaryDto | null>(null);
  selectedOrder = signal<EbayOrderDto | null>(null);
  tab = signal<OrderTab>('all');
  search = signal('');
  lookbackDays = signal(30);
  loading = signal(false);
  syncingSold = signal(false);
  error = signal<string | null>(null);

  readonly orders = computed(() => this.summary()?.orders ?? []);

  readonly filteredOrders = computed(() => {
    let list = this.orders();
    switch (this.tab()) {
      case 'needs_shipping':
        list = list.filter(o => o.cancelState !== 'CANCELED' && o.fulfillmentStatus !== 'FULFILLED');
        break;
      case 'shipped':
        list = list.filter(o => o.cancelState !== 'CANCELED' && o.fulfillmentStatus === 'FULFILLED');
        break;
      case 'cancelled':
        list = list.filter(o => o.cancelState === 'CANCELED');
        break;
    }

    const q = this.search().trim().toLowerCase();
    if (q) {
      list = list.filter(o =>
        o.orderId.toLowerCase().includes(q)
        || o.buyerUsername.toLowerCase().includes(q)
        || (o.shipToName ?? '').toLowerCase().includes(q)
        || o.lineItems.some(li =>
          li.title.toLowerCase().includes(q)
          || (li.sku ?? '').toLowerCase().includes(q)
          || (li.legacyItemId ?? '').toLowerCase().includes(q)
        )
      );
    }

    return list;
  });

  @HostListener('window:keydown.escape')
  onEscape(): void {
    if (this.selectedOrder()) {
      this.selectedOrder.set(null);
    }
  }

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  async onDaysChanged(days: number): Promise<void> {
    this.lookbackDays.set(Number(days) || 30);
    await this.load();
  }

  async load(): Promise<void> {
    this.loading.set(true);
    this.error.set(null);
    try {
      const res = await firstValueFrom(this.api.getEbayOrders(this.lookbackDays()));
      this.summary.set(res);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail
        ?? 'Unable to load eBay orders. Verify your eBay connection has sell.fulfillment.readonly scope.';
      this.error.set(detail);
    } finally {
      this.loading.set(false);
    }
  }

  async syncSoldInventory(): Promise<void> {
    this.syncingSold.set(true);
    try {
      const res = await firstValueFrom(this.api.syncSoldOrders(this.lookbackDays()));
      this.toast.show(
        'ok',
        'Sold inventory synced',
        `Checked ${res.ordersChecked} orders · ${res.listingsMarkedSold} marked Ended · ${res.listingsDecremented} quantities updated.`
      );
      await this.load();
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to sync sold orders.';
      this.toast.show('danger', 'Sync failed', detail);
    } finally {
      this.syncingSold.set(false);
    }
  }

  fulfillmentLabel(order: EbayOrderDto): string {
    if (order.cancelState === 'CANCELED') return 'Cancelled';
    if (order.fulfillmentStatus === 'FULFILLED') return 'Shipped';
    if (order.fulfillmentStatus === 'IN_PROGRESS') return 'In Progress';
    return 'Needs Shipping';
  }

  fulfillmentPill(order: EbayOrderDto): string {
    if (order.cancelState === 'CANCELED') return 'pill danger';
    if (order.fulfillmentStatus === 'FULFILLED') return 'pill ok';
    return 'pill warn';
  }

  isShipByUrgent(iso: string): boolean {
    const ms = new Date(iso).getTime() - Date.now();
    return ms < 24 * 60 * 60 * 1000; // < 24 hours left or overdue
  }
}
