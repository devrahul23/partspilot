import { Component, HostListener, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { EbayStatusService } from '../../core/services/ebay-status.service';
import { FitmentTemplatesService } from '../../core/services/fitment-templates.service';
import { ToastService } from '../../core/services/toast.service';
import { LightboxService } from '../../core/services/ui-ux.service';
import {
  EbayBusinessPoliciesResultDto,
  EbayCategorySuggestionDto,
  EbayConditionOptionDto,
  FitmentEntryDto,
  ListingDto,
  ListingHistoryEntryDto,
  UpdateListingRequest,
  VinDecodeResultDto
} from '../../core/models/relister.models';

const EDIT_FALLBACK_CONDITIONS: EbayConditionOptionDto[] = [
  { conditionId: '1000', description: 'New' },
  { conditionId: '1500', description: 'Open Box' },
  { conditionId: '2000', description: 'Manufacturer Refurbished' },
  { conditionId: '2500', description: 'Seller Refurbished / Reman' },
  { conditionId: '3000', description: 'Used' },
  { conditionId: '7000', description: 'For Parts or Not Working' }
];

type ActiveTab = 'all' | 'fitment' | 'lowstock';
type DrawerTab = 'general' | 'specifics' | 'shipping' | 'fitment' | 'history';
type BulkModalKind = null | 'price' | 'stock' | 'delist';

@Component({
  selector: 'app-listings',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Active Listings</h1>
          <p class="page-head-sub">Edit prices &amp; stock inline, or open any listing for full photo, specifics, policy, and fitment editing.</p>
        </div>
        <div style="display: flex; gap: 8px;">
          <button class="btn" (click)="syncSoldOrdersNow()" [disabled]="syncingOrders() || ebayStatus.isDisconnected()" title="Check eBay Fulfillment orders and mark sold Qty=1 parts Ended">
            {{ syncingOrders() ? 'Checking Orders...' : 'Sync Sold Orders' }}
          </button>
          <button class="btn" (click)="syncNow()" [disabled]="syncing() || ebayStatus.isDisconnected()">
            {{ syncing() ? 'Syncing...' : 'Sync eBay' }}
          </button>
          <a class="btn primary" routerLink="/listings/new">+ Add Product</a>
        </div>
      </div>

      <section class="metric-strip tnum">
        <div class="metric-cell">
          <span class="metric-label">Active Products</span>
          <strong class="metric-val">{{ allCount() | number }}</strong>
          <span class="metric-sub">Server-paginated SQL catalog</span>
        </div>
        <div class="metric-cell">
          <span class="metric-label">With Photos</span>
          <strong class="metric-val" style="color: var(--accent-text);">{{ withPhotosCount() | number }}</strong>
          <span class="metric-sub">HTTPS gallery attached</span>
        </div>
        <div class="metric-cell">
          <span class="metric-label">Vehicle Fitment</span>
          <strong class="metric-val" style="color: var(--info);">{{ fitmentCount() | number }}</strong>
          <span class="metric-sub">Compatibility rows linked</span>
        </div>
        <div class="metric-cell">
          <span class="metric-label">Low Stock (&le;5)</span>
          <strong class="metric-val" [style.color]="lowStockCount() > 0 ? 'var(--warning)' : 'var(--text-primary)'">{{ lowStockCount() | number }}</strong>
          <span class="metric-sub">Click Price / Qty to restock</span>
        </div>
      </section>

      <div class="polaris-card">
        <div class="index-toolbar">
          <div class="tab-strip">
            <button type="button" class="tab-btn" [class.active]="tab() === 'all'" (click)="setTab('all')">
              All Active <span class="tab-count tnum">{{ allCount() | number }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'fitment'" (click)="setTab('fitment')">
              Has Fitment <span class="tab-count tnum">{{ fitmentCount() | number }}</span>
            </button>
            <button type="button" class="tab-btn" [class.active]="tab() === 'lowstock'" (click)="setTab('lowstock')">
              Low Stock (&le;5) <span class="tab-count tnum">{{ lowStockCount() | number }}</span>
            </button>
          </div>

          <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
            <select [ngModel]="sort()" (ngModelChange)="setSort($event)" style="width: auto; padding: 6px 10px; font-size: 12.5px;" title="Sort listings">
              <option value="newest">Sort: Recently Synced</option>
              <option value="price_desc">Price: High &rarr; Low</option>
              <option value="price_asc">Price: Low &rarr; High</option>
              <option value="qty_asc">Stock: Lowest First</option>
              <option value="title_asc">Title: A &rarr; Z</option>
            </select>
            <div class="inline-search">
              <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <circle cx="11" cy="11" r="8" />
                <line x1="21" y1="21" x2="16.65" y2="16.65" />
              </svg>
              <input type="search" [(ngModel)]="search" (ngModelChange)="onSearchChange()" placeholder="Search Item ID, SKU, or title..." (keyup.enter)="load()" />
            </div>
          </div>
        </div>

        <!-- Floating Bulk Selection Bar -->
        @if (selectedIds().size > 0) {
          <div class="bulk-bar" style="background: var(--accent-soft); justify-content: space-between;">
            <div style="display: flex; align-items: center; gap: 10px; flex-wrap: wrap;">
              <strong style="color: var(--accent-text); font-size: 13px;">{{ selectedIds().size }} listing(s) selected</strong>
              <button type="button" class="btn sm" (click)="clearSelection()">Clear</button>
            </div>
            <div style="display: flex; gap: 8px; flex-wrap: wrap;">
              <button type="button" class="btn sm primary" (click)="openBulkModal('price')">Bulk Price (&plusmn;% / &plusmn;$)</button>
              <button type="button" class="btn sm primary" (click)="openBulkModal('stock')">Bulk Stock</button>
              <button type="button" class="btn sm danger" (click)="openBulkModal('delist')">Bulk Delist ({{ selectedIds().size }})</button>
            </div>
          </div>
        }

        @if (loadingPage()) {
          <div style="padding: 10px 16px; font-size: 12px; color: var(--text-muted); border-bottom: 1px solid var(--border-hairline); background: var(--surface-subtle);">
            Loading page {{ page() }} from server...
          </div>
        }

        <div class="table-scroll">
        <table class="index-table">
          <thead>
            <tr>
              <th style="width: 38px; text-align: center;">
                <input
                  type="checkbox"
                  [checked]="allPageSelected()"
                  (change)="toggleSelectPage($any($event.target).checked)"
                  title="Select all listings on this page"
                />
              </th>
              <th>Product</th>
              <th>SKU</th>
              <th>Route</th>
              <th>Price</th>
              <th>Stock</th>
              <th style="text-align: right;">Actions</th>
            </tr>
          </thead>
          <tbody>
            @if (loadingPage() && paged().length === 0) {
              @for (s of [1, 2, 3, 4, 5]; track s) {
                <tr class="empty-row">
                  <td></td>
                  <td><span class="skel-line" style="width: 240px;"></span></td>
                  <td><span class="skel-line" style="width: 90px;"></span></td>
                  <td><span class="skel-line" style="width: 72px;"></span></td>
                  <td><span class="skel-line" style="width: 60px;"></span></td>
                  <td><span class="skel-line" style="width: 52px;"></span></td>
                  <td style="text-align: right;"><span class="skel-line" style="width: 140px;"></span></td>
                </tr>
              }
            } @else {
            @for (item of paged(); track item.listingId) {
              <tr (click)="inlineId() !== item.listingId && openEdit(item)">
                <td style="text-align: center;" (click)="$event.stopPropagation()">
                  <input
                    type="checkbox"
                    [checked]="selectedIds().has(item.listingId)"
                    (change)="toggleRowSelect(item.listingId, $any($event.target).checked)"
                  />
                </td>
                <td>
                  <div class="item-cell">
                    <div
                      class="part-thumb-img"
                      [class.clickable]="!!primaryImage(item) && !brokenThumbs().has(primaryImage(item)!)"
                      (click)="openPhotoLightbox($event, item)"
                      [title]="primaryImage(item) ? 'Click to zoom photos' : ''"
                    >
                      @if (primaryImage(item); as imgUrl) {
                        @if (!brokenThumbs().has(imgUrl)) {
                          <img [src]="imgUrl" [alt]="item.title" (error)="markThumbBroken(imgUrl)" />
                        } @else {
                          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8">
                            <rect x="3" y="3" width="18" height="18" rx="2" />
                            <circle cx="8.5" cy="8.5" r="1.5" />
                            <path d="m21 15-5-5L5 21" />
                          </svg>
                        }
                      } @else {
                        <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8">
                          <path d="M21 8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16Z" />
                        </svg>
                      }
                    </div>
                    <div>
                      <div class="item-title">{{ item.title }}</div>
                      <div class="item-sub">
                        @if (item.ebayItemUrl) {
                          <a
                            class="mono"
                            [href]="item.ebayItemUrl"
                            target="_blank"
                            rel="noopener noreferrer"
                            (click)="$event.stopPropagation()"
                            title="Open live listing on eBay"
                            style="color: var(--accent-text); text-decoration: none;"
                          >{{ item.ebayItemId }} ↗</a>
                        } @else {
                          <span class="mono">{{ item.ebayItemId }}</span>
                        }
                        <span>·</span>
                        <span>Cat {{ item.categoryId }}</span>
                        @if (item.details?.brand) {
                          <span>·</span>
                          <span>{{ item.details?.brand }}</span>
                        }
                        @if (item.hasFitment) {
                          <span class="pill info" style="padding: 0 7px; font-size: 10.5px;">Fitment</span>
                        }
                        @if ((item.imageUrls?.length ?? 0) > 0) {
                          <span class="pill neutral" style="padding: 0 6px; font-size: 10.5px;">{{ item.imageUrls!.length }} img</span>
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
                <td><span class="pill neutral">{{ item.managementSource }}</span></td>

                <!-- Inline Editable Price -->
                <td class="tnum" (click)="$event.stopPropagation()">
                  @if (inlineId() === item.listingId) {
                    <input class="inline-edit-input" type="number" step="0.01" min="0.01" [(ngModel)]="inlinePrice" />
                  } @else {
                    <strong>{{ item.price | currency:item.currency }}</strong>
                  }
                </td>

                <!-- Inline Editable Stock -->
                <td class="tnum" (click)="$event.stopPropagation()">
                  @if (inlineId() === item.listingId) {
                    <input class="inline-edit-input" style="width: 68px;" type="number" min="0" [(ngModel)]="inlineQty" />
                  } @else {
                    <span class="pill" [class.ok]="item.quantity > 5" [class.warn]="item.quantity > 0 && item.quantity <= 5" [class.danger]="item.quantity === 0">
                      {{ item.quantity }} qty
                    </span>
                  }
                </td>

                <td style="text-align: right;" (click)="$event.stopPropagation()">
                  <div style="display: inline-flex; gap: 6px;">
                    @if (inlineId() === item.listingId) {
                      <button class="btn sm primary" [disabled]="savingInline()" (click)="saveInline(item)">Save</button>
                      <button class="btn sm" (click)="inlineId.set(null)">Cancel</button>
                    } @else {
                      @if (item.ebayItemUrl) {
                        <a
                          class="btn sm"
                          [href]="item.ebayItemUrl"
                          target="_blank"
                          rel="noopener noreferrer"
                          title="Open listing on eBay in a new tab"
                        >View on eBay ↗</a>
                      }
                      <button class="btn sm" title="Inline edit price & stock" (click)="startInline(item)">Price / Qty</button>
                      <button class="btn sm primary" (click)="openEdit(item)">Full Edit</button>
                      <button class="btn sm" style="color: var(--danger);" title="End / Delist listing" (click)="openDelist(item)">Delist</button>
                    }
                  </div>
                </td>
              </tr>
            } @empty {
              <tr class="empty-row">
                <td colspan="7">
                  <div class="empty-box">
                    <div class="empty-title">No active listings yet</div>
                    Click <strong>+ Add Product</strong> to create a listing from the UI, or click <strong>Sync eBay</strong>.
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
              Showing <strong>{{ pageStart() | number }}–{{ pageEnd() | number }}</strong> of <strong>{{ totalCount() | number }}</strong> active listings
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

      <!-- ==================== FULL TABBED EDIT DRAWER ==================== -->
      @if (editing(); as item) {
        <div class="drawer-backdrop" (click)="closeEdit()">
          <aside class="drawer-panel wide" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">Edit Active Listing · {{ item.managementSource }}</div>
                <h2 class="mono">{{ item.sku || item.ebayItemId }}</h2>
              </div>
              <div style="display: flex; gap: 8px; align-items: center;">
                @if (item.ebayItemUrl) {
                  <a
                    class="btn sm"
                    [href]="item.ebayItemUrl"
                    target="_blank"
                    rel="noopener noreferrer"
                  >View on eBay ↗</a>
                }
                <button class="btn sm" (click)="closeEdit()">Close</button>
              </div>
            </div>

            <div class="drawer-tabs">
              <button type="button" class="drawer-tab" [class.active]="drawerTab() === 'general'" (click)="drawerTab.set('general')">
                General &amp; Photos ({{ editImageUrls.length }})
              </button>
              <button type="button" class="drawer-tab" [class.active]="drawerTab() === 'specifics'" (click)="drawerTab.set('specifics')">
                Item Specifics (C:)
              </button>
              <button type="button" class="drawer-tab" [class.active]="drawerTab() === 'shipping'" (click)="drawerTab.set('shipping')">
                Price &amp; Shipping
              </button>
              <button type="button" class="drawer-tab" [class.active]="drawerTab() === 'fitment'" (click)="drawerTab.set('fitment')">
                Fitment ({{ editFitments.length }})
              </button>
              <button type="button" class="drawer-tab" [class.active]="drawerTab() === 'history'" (click)="openHistoryTab(item.listingId)">
                History
              </button>
            </div>

            <div class="drawer-body">
              <!-- TAB 1: GENERAL & PHOTOS -->
              @if (drawerTab() === 'general') {
                <div class="field">
                  <div class="field-head">
                    <label>Listing Title *</label>
                    <span class="char-counter" [class.over]="editTitle.length > 80">{{ editTitle.length }}/80</span>
                  </div>
                  <input [(ngModel)]="editTitle" name="editTitle" />
                </div>

                <div class="form-grid-2">
                  <div class="field">
                    <label>SKU (CustomLabel)</label>
                    <input [(ngModel)]="editSku" name="editSku" />
                  </div>
                  <div class="field">
                    <div class="field-head">
                      <label>Subtitle</label>
                      <span class="char-counter" [class.over]="editSubtitle.length > 55">{{ editSubtitle.length }}/55</span>
                    </div>
                    <input [(ngModel)]="editSubtitle" name="editSubtitle" />
                  </div>
                </div>

                <div class="form-grid-2">
                  <div class="field">
                    <label>US Motors Category ID (Tree 100)</label>
                    <div style="display: flex; gap: 6px;">
                      <input [(ngModel)]="editCategoryId" name="editCategoryId" (blur)="loadEditCategoryConditions(editCategoryId)" />
                      <button type="button" class="btn sm" (click)="showEditCatSearch.set(!showEditCatSearch())">Find</button>
                    </div>
                  </div>
                  <div class="field">
                    <div class="field-head">
                      <label>ConditionID</label>
                      @if (editConditionsVerified()) {
                        <span class="pill ok" style="font-size: 10px; padding: 0 6px;">eBay Verified</span>
                      }
                    </div>
                    <select [(ngModel)]="editConditionId" name="editConditionId">
                      @for (c of editAllowedConditions(); track c.conditionId) {
                        <option [value]="c.conditionId">{{ c.conditionId }} — {{ c.description }}</option>
                      }
                    </select>
                  </div>
                </div>

                @if (showEditCatSearch()) {
                  <div style="padding: 10px; border-radius: 8px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline); margin-bottom: 12px;">
                    <div style="display: flex; gap: 6px; margin-bottom: 6px;">
                      <input
                        [(ngModel)]="editCatQuery"
                        name="editCatQuery"
                        placeholder="Search eBay Motors categories e.g. alternator, headlight..."
                        (keydown.enter)="$event.preventDefault(); searchEditCategories()"
                      />
                      <button type="button" class="btn sm primary" [disabled]="searchingEditCats()" (click)="searchEditCategories()">
                        {{ searchingEditCats() ? '...' : 'Search' }}
                      </button>
                    </div>
                    @if (editCatSuggestions().length > 0) {
                      <div style="max-height: 150px; overflow-y: auto; border: 1px solid var(--border-hairline); border-radius: 6px; background: var(--bg-surface);">
                        @for (s of editCatSuggestions(); track s.categoryId) {
                          <button
                            type="button"
                            style="display: block; width: 100%; text-align: left; padding: 6px 8px; border: 0; border-bottom: 1px solid var(--border-hairline); background: transparent; cursor: pointer; color: var(--text-primary); font-size: 12px;"
                            (click)="pickEditCategory(s)"
                          >
                            <strong><span class="code-chip">{{ s.categoryId }}</span> {{ s.categoryName }}</strong>
                            @if (s.ancestorPath) {
                              <div class="muted" style="font-size: 10.5px;">{{ s.ancestorPath }}</div>
                            }
                          </button>
                        }
                      </div>
                    }
                  </div>
                }

                <div class="field">
                  <label>Condition Description (Used Part Notes)</label>
                  <input [(ngModel)]="editConditionDesc" name="editConditionDesc" placeholder="Tested OEM used part; see photos for exact condition" />
                </div>

                <div class="field">
                  <label>Description</label>
                  <textarea rows="3" [(ngModel)]="editDescription" name="editDescription"></textarea>
                </div>

                <!-- Editable Image URLs with Live Preview -->
                <div style="margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--border-hairline);">
                  <div class="field-head" style="margin-bottom: 10px;">
                    <label style="font-weight: 700;">Product Photos (Drag &amp; drop or &larr;/&rarr; to reposition)</label>
                    <span class="pill neutral tnum">{{ editImageUrls.length }} / 24</span>
                  </div>

                  @if (editImageUrls.length > 0) {
                    <div class="photo-grid">
                      @for (img of editImageUrls; track $index) {
                        @if (img.trim()) {
                          <div
                            class="photo-tile draggable"
                            [class.primary]="$index === 0"
                            [class.drag-over]="dragOverEditImgIndex() === $index"
                            draggable="true"
                            (dragstart)="onEditImgDragStart($index)"
                            (dragover)="onEditImgDragOver($event, $index)"
                            (dragleave)="onEditImgDragLeave($index)"
                            (drop)="onEditImgDrop($event, $index)"
                            (dragend)="onEditImgDragEnd()"
                          >
                            <img [src]="img.trim()" alt="Listing photo" />
                            @if ($index === 0) {
                              <span class="photo-badge">Primary</span>
                            }
                            <span class="photo-order-pill tnum">#{{ $index + 1 }}</span>
                            <div class="photo-actions">
                              <div style="display: flex; gap: 3px;">
                                <button type="button" class="photo-action-btn" title="Move left" [disabled]="$index === 0" (click)="moveEditImage($index, -1)">&larr;</button>
                                <button type="button" class="photo-action-btn" title="Move right" [disabled]="$index === editImageUrls.length - 1" (click)="moveEditImage($index, 1)">&rarr;</button>
                              </div>
                              <button type="button" class="photo-action-btn del" title="Remove photo" (click)="editImageUrls.splice($index, 1)">&times;</button>
                            </div>
                          </div>
                        }
                      }
                    </div>
                  }

                  <div class="url-input-row" style="margin-bottom: 10px;">
                    <input
                      type="url"
                      [(ngModel)]="newEditImageUrl"
                      name="newEditImageUrl"
                      placeholder="https://cdn.example.com/photo.jpg"
                      (keydown.enter)="$event.preventDefault(); appendEditImage()"
                    />
                    <button type="button" class="btn sm primary" (click)="appendEditImage()">+ Add URL</button>
                  </div>

                  @for (img of editImageUrls; track $index) {
                    <div class="url-input-row">
                      <span class="pill neutral tnum" style="min-width: 26px; justify-content: center;">{{ $index + 1 }}</span>
                      <input [(ngModel)]="editImageUrls[$index]" [name]="'eimg_' + $index" />
                      <button type="button" class="btn sm" title="Move up" [disabled]="$index === 0" (click)="moveEditImage($index, -1)">&uarr;</button>
                      <button type="button" class="btn sm" title="Move down" [disabled]="$index === editImageUrls.length - 1" (click)="moveEditImage($index, 1)">&darr;</button>
                      @if ($index > 0) {
                        <button type="button" class="btn sm" title="Set primary" (click)="makeEditPrimary($index)">Main</button>
                      }
                      <button type="button" class="btn sm" (click)="editImageUrls.splice($index, 1)">&times;</button>
                    </div>
                  }
                </div>
              }

              <!-- TAB 2: ITEM SPECIFICS -->
              @if (drawerTab() === 'specifics') {
                <div class="form-grid-2">
                  <div class="field">
                    <label>C:Brand</label>
                    <input [(ngModel)]="editBrand" name="editBrand" />
                  </div>
                  <div class="field">
                    <label>C:Manufacturer Part Number</label>
                    <input [(ngModel)]="editMpn" name="editMpn" />
                  </div>
                  <div class="field">
                    <label>C:OE/OEM Part Number</label>
                    <input [(ngModel)]="editOem" name="editOem" />
                  </div>
                  <div class="field">
                    <label>C:Interchange Part Number</label>
                    <input [(ngModel)]="editInterchange" name="editInterchange" />
                  </div>
                  <div class="field">
                    <label>C:Hollander Interchange #</label>
                    <input [(ngModel)]="editHollander" name="editHollander" />
                  </div>
                  <div class="field">
                    <label>C:Stock Number</label>
                    <input [(ngModel)]="editStockNo" name="editStockNo" />
                  </div>
                  <div class="field">
                    <label>C:Donor Vehicle VIN (17-char)</label>
                    <div style="display: flex; gap: 6px;">
                      <input [(ngModel)]="editDonorVin" name="editDonorVin" maxlength="17" style="font-family: var(--font-mono); text-transform: uppercase;" />
                      <button type="button" class="btn sm primary" [disabled]="decodingEditVin() || editDonorVin.trim().length !== 17" (click)="decodeEditDonorVin()">
                        {{ decodingEditVin() ? '...' : 'Decode' }}
                      </button>
                    </div>
                    @if (editDecodedVin(); as dv) {
                      <div style="margin-top: 6px; padding: 6px 8px; border-radius: 6px; background: var(--bg-surface-subdued); border: 1px solid var(--success); font-size: 11.5px; display: flex; justify-content: space-between; align-items: center; gap: 6px;">
                        <span><strong>{{ dv.summary }}</strong></span>
                        <button type="button" class="btn sm accent" (click)="applyEditDecodedVin(dv)">+ Fitment</button>
                      </div>
                    }
                  </div>
                  <div class="field">
                    <label>C:Mileage</label>
                    <input [(ngModel)]="editMileage" name="editMileage" />
                  </div>
                  <div class="field">
                    <label>C:Part Quality Grade</label>
                    <select [(ngModel)]="editGrade" name="editGrade">
                      <option value="">—</option>
                      <option value="A">Grade A</option>
                      <option value="B">Grade B</option>
                      <option value="C">Grade C</option>
                    </select>
                  </div>
                  <div class="field">
                    <label>C:Placement on Vehicle</label>
                    <input [(ngModel)]="editPlacement" name="editPlacement" />
                  </div>
                  <div class="field">
                    <label>C:Manufacturer Warranty</label>
                    <input [(ngModel)]="editWarranty" name="editWarranty" />
                  </div>
                </div>
                <div class="form-grid-2">
                  <div class="field">
                    <label>C:Universal Fitment</label>
                    <select [(ngModel)]="editUniversalFitment" name="editUniversalFitment">
                      <option [ngValue]="false">No</option>
                      <option [ngValue]="true">Yes</option>
                    </select>
                  </div>
                  <div class="field">
                    <label>C:California Prop 65 Warning</label>
                    <input [(ngModel)]="editProp65" name="editProp65" />
                  </div>
                </div>
              }

              <!-- TAB 3: PRICE & SHIPPING -->
              @if (drawerTab() === 'shipping') {
                <div class="form-grid-3">
                  <div class="field">
                    <label>Price ({{ item.currency }}) *</label>
                    <input type="number" step="0.01" min="0.01" [(ngModel)]="editPrice" name="editPrice" />
                  </div>
                  <div class="field">
                    <label>Quantity *</label>
                    <input type="number" min="0" [(ngModel)]="editQty" name="editQty" />
                  </div>
                  <div class="field">
                    <label>Handling (Days)</label>
                    <input type="number" min="0" max="30" [(ngModel)]="editDispatch" name="editDispatch" />
                  </div>
                </div>
                <div class="form-grid-3">
                  <div class="field">
                    <label>Weight (lbs)</label>
                    <input type="number" step="0.1" [(ngModel)]="editWeight" name="editWeight" />
                  </div>
                  <div class="field">
                    <label>Length (in)</label>
                    <input type="number" step="0.1" [(ngModel)]="editLen" name="editLen" />
                  </div>
                  <div class="field">
                    <label>Width &times; Depth (in)</label>
                    <div style="display: grid; grid-template-columns: 1fr 1fr; gap: 6px;">
                      <input type="number" step="0.1" [(ngModel)]="editWid" name="editWid" placeholder="W" />
                      <input type="number" step="0.1" [(ngModel)]="editDep" name="editDep" placeholder="D" />
                    </div>
                  </div>
                </div>
                <div class="field">
                  <label>Shipping Policy</label>
                  @if (editPolicies()?.fulfillmentPolicies?.length) {
                    <select [(ngModel)]="editShippingPolicy" name="editShippingPolicy">
                      @if (editShippingPolicy && !hasPolicyName(editPolicies()!.fulfillmentPolicies, editShippingPolicy)) {
                        <option [value]="editShippingPolicy">{{ editShippingPolicy }}</option>
                      }
                      @for (p of editPolicies()!.fulfillmentPolicies; track p.policyId) {
                        <option [value]="p.name">{{ p.name }}</option>
                      }
                    </select>
                  } @else {
                    <input [(ngModel)]="editShippingPolicy" name="editShippingPolicy" />
                  }
                </div>
                <div class="field">
                  <label>Return Policy</label>
                  @if (editPolicies()?.returnPolicies?.length) {
                    <select [(ngModel)]="editReturnPolicy" name="editReturnPolicy">
                      @if (editReturnPolicy && !hasPolicyName(editPolicies()!.returnPolicies, editReturnPolicy)) {
                        <option [value]="editReturnPolicy">{{ editReturnPolicy }}</option>
                      }
                      @for (p of editPolicies()!.returnPolicies; track p.policyId) {
                        <option [value]="p.name">{{ p.name }}</option>
                      }
                    </select>
                  } @else {
                    <input [(ngModel)]="editReturnPolicy" name="editReturnPolicy" />
                  }
                </div>
                <div class="field">
                  <label>Payment Policy</label>
                  @if (editPolicies()?.paymentPolicies?.length) {
                    <select [(ngModel)]="editPaymentPolicy" name="editPaymentPolicy">
                      @if (editPaymentPolicy && !hasPolicyName(editPolicies()!.paymentPolicies, editPaymentPolicy)) {
                        <option [value]="editPaymentPolicy">{{ editPaymentPolicy }}</option>
                      }
                      @for (p of editPolicies()!.paymentPolicies; track p.policyId) {
                        <option [value]="p.name">{{ p.name }}</option>
                      }
                    </select>
                  } @else {
                    <input [(ngModel)]="editPaymentPolicy" name="editPaymentPolicy" />
                  }
                </div>
              }

              <!-- TAB 4: VEHICLE FITMENT -->
              @if (drawerTab() === 'fitment') {
                <div style="display: flex; justify-content: space-between; align-items: center; gap: 6px; flex-wrap: wrap; margin-bottom: 12px;">
                  <strong>Compatible Vehicles ({{ editFitments.length }})</strong>
                  <div style="display: flex; gap: 6px;">
                    @if (editFitments.length > 0) {
                      <button type="button" class="btn sm" (click)="saveEditFitmentTemplate()">Save Template</button>
                    }
                    <button type="button" class="btn sm" (click)="editFitments.push({ year: '', make: '', model: '', trim: '', engine: '' })">
                      + Add Vehicle
                    </button>
                  </div>
                </div>

                @if (fitmentTemplates.templates().length > 0) {
                  <div style="display: flex; gap: 6px; flex-wrap: wrap; align-items: center; margin-bottom: 12px; padding: 8px; border-radius: 8px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline);">
                    <span class="muted" style="font-size: 11px; font-weight: 600;">Donor Templates:</span>
                    @for (tpl of fitmentTemplates.templates(); track tpl.id) {
                      <button type="button" class="btn sm" (click)="applyEditFitmentTemplate(tpl.id)">
                        {{ tpl.name }} ({{ tpl.vehicles.length }})
                      </button>
                    }
                  </div>
                }
                @for (f of editFitments; track $index) {
                  <div style="padding: 12px; border: 1px solid var(--border-hairline); border-radius: 9px; margin-bottom: 10px; background: var(--bg-surface-subdued);">
                    <div class="form-grid-3">
                      <div class="field"><label>Year</label><input [(ngModel)]="f.year" [name]="'efy_' + $index" /></div>
                      <div class="field"><label>Make</label><input [(ngModel)]="f.make" [name]="'efma_' + $index" /></div>
                      <div class="field"><label>Model</label><input [(ngModel)]="f.model" [name]="'efmo_' + $index" /></div>
                    </div>
                    <div class="form-grid-3">
                      <div class="field" style="margin-bottom: 0;"><label>Trim</label><input [(ngModel)]="f.trim" [name]="'eft_' + $index" /></div>
                      <div class="field" style="margin-bottom: 0;"><label>Engine</label><input [(ngModel)]="f.engine" [name]="'efe_' + $index" /></div>
                      <div style="display: flex; align-items: flex-end;">
                        <button type="button" class="btn sm" style="width: 100%;" (click)="editFitments.splice($index, 1)">Remove</button>
                      </div>
                    </div>
                  </div>
                } @empty {
                  <div class="muted" style="font-size: 12.5px;">No vehicle fitment rows attached.</div>
                }
              }

              <!-- TAB 5: PER-LISTING HISTORY & 1-CLICK REVERT -->
              @if (drawerTab() === 'history') {
                @if (historyLoading()) {
                  <div class="muted" style="font-size: 13px;">Loading listing history...</div>
                } @else {
                  <div style="display: flex; flex-direction: column; gap: 12px;">
                    @for (h of listingHistory(); track h.operationId) {
                      <div style="padding: 12px 14px; border: 1px solid var(--border-hairline); border-radius: 10px; background: var(--bg-surface-subdued);">
                        <div style="display: flex; justify-content: space-between; align-items: center; gap: 8px; margin-bottom: 6px;">
                          <div style="display: flex; align-items: center; gap: 6px;">
                            <span
                              class="pill"
                              [class.ok]="h.action === 'Create'"
                              [class.info]="h.action === 'BulkUpload' || h.action === 'Relist'"
                              [class.warn]="h.action === 'Revise'"
                              [class.danger]="h.action === 'Delist'"
                            >{{ h.action }}</span>
                            <span class="muted tnum" style="font-size: 11.5px;">{{ h.at | date:'medium' }}</span>
                          </div>
                          @if (h.canRevert) {
                            <button
                              type="button"
                              class="btn sm"
                              [disabled]="revertingOpId() === h.operationId"
                              (click)="revertToBefore(item, h.operationId)"
                            >
                              {{ revertingOpId() === h.operationId ? 'Reverting...' : 'Revert Before This Edit' }}
                            </button>
                          }
                        </div>

                        @if (h.summary && h.changes.length === 0) {
                          <div class="muted" style="font-size: 12px;">{{ h.summary }}</div>
                        }

                        @if (h.changes.length > 0) {
                          <div style="display: flex; flex-direction: column; gap: 5px; margin-top: 6px;">
                            @for (c of h.changes; track c.field) {
                              <div style="display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 5px 8px; border-radius: 6px; background: var(--bg-surface); border: 1px solid var(--border-hairline); font-size: 12px;">
                                <strong style="color: var(--text-secondary);">{{ c.field }}</strong>
                                <span class="tnum" style="text-align: right;">
                                  <span style="color: var(--danger); text-decoration: line-through;">{{ c.oldValue }}</span>
                                  <span class="muted" style="margin: 0 6px;">&rarr;</span>
                                  <strong style="color: var(--success);">{{ c.newValue }}</strong>
                                </span>
                              </div>
                            }
                          </div>
                        }
                      </div>
                    } @empty {
                      <div class="muted" style="font-size: 12.5px;">No tracked edits or operations recorded for this listing yet.</div>
                    }
                  </div>
                }
              }
            </div>

            <div class="drawer-foot">
              <button class="btn" (click)="closeEdit()">Cancel</button>
              <button class="btn primary" [disabled]="savingEdit() || ebayStatus.isDisconnected()" (click)="saveEdit(item)">
                {{ savingEdit() ? 'Saving Changes...' : 'Save Listing Changes' }}
              </button>
            </div>
          </aside>
        </div>
      }

      <!-- ==================== DELIST / END CONFIRMATION DRAWER ==================== -->
      @if (delisting(); as item) {
        <div class="drawer-backdrop" (click)="delisting.set(null)">
          <aside class="drawer-panel" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">End / Delist Active Listing</div>
                <h2>{{ item.sku || item.ebayItemId }}</h2>
              </div>
              <button class="btn sm" (click)="delisting.set(null)">Close</button>
            </div>
            <div class="drawer-body">
              <div class="banner danger">
                Ending this listing moves it to <strong>Ended Listings</strong> and logs a tracked <strong>Delist</strong> operation in Operations &amp; Jobs.
              </div>
              <div style="font-weight: 600; margin-bottom: 12px;">{{ item.title }}</div>
              <div class="field">
                <label for="endReason">Official eBay End Reason Code</label>
                <select id="endReason" [(ngModel)]="delistReason" name="delistReason">
                  <option value="NotAvailable">NotAvailable — Item is no longer available / out of stock</option>
                  <option value="Incorrect">Incorrect — Error in listing details or price</option>
                  <option value="LostOrBroken">LostOrBroken — Item was lost or damaged</option>
                  <option value="OtherListingError">OtherListingError — Other listing error</option>
                </select>
              </div>
            </div>
            <div class="drawer-foot">
              <button class="btn" (click)="delisting.set(null)">Cancel</button>
              <button class="btn danger" [disabled]="savingDelist()" (click)="confirmDelist(item)">
                {{ savingDelist() ? 'Ending Listing...' : 'Confirm Delist' }}
              </button>
            </div>
          </aside>
        </div>
      }

      <!-- ==================== BULK ACTION DRAWERS (#2) ==================== -->
      @if (bulkModal(); as kind) {
        <div class="drawer-backdrop" (click)="bulkModal.set(null)">
          <aside class="drawer-panel" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">Tracked Bulk Action · {{ selectedIds().size }} selected</div>
                <h2>
                  @if (kind === 'price') { Bulk Price Adjustment }
                  @else if (kind === 'stock') { Bulk Stock Update }
                  @else { Confirm Bulk Delist }
                </h2>
              </div>
              <button class="btn sm" (click)="bulkModal.set(null)">Close</button>
            </div>

            <div class="drawer-body">
              @if (kind === 'price') {
                <div class="field">
                  <label>Adjustment Mode</label>
                  <select [(ngModel)]="bulkPriceMode" name="bulkPriceMode">
                    <option value="Percent">Percentage Change (+10% or -15%)</option>
                    <option value="FixedDelta">Fixed Dollar Delta (+$5.00 or -$3.50)</option>
                    <option value="SetExact">Set Exact Price ($)</option>
                  </select>
                </div>
                <div class="field">
                  <label>
                    @if (bulkPriceMode === 'Percent') { Percent (%) — negative to discount }
                    @else if (bulkPriceMode === 'FixedDelta') { Amount (USD) — negative to discount }
                    @else { New Exact Price (USD) }
                  </label>
                  <input type="number" step="0.01" [(ngModel)]="bulkPriceValue" name="bulkPriceValue" />
                </div>

                <div style="margin-top: 14px;">
                  <div class="muted" style="font-size: 11.5px; font-weight: 650; margin-bottom: 6px;">
                    Live Preview (first {{ selectedPreview().length }} of {{ selectedIds().size }}):
                  </div>
                  @for (p of selectedPreview(); track p.listingId) {
                    <div style="display: flex; justify-content: space-between; padding: 7px 10px; border-bottom: 1px solid var(--border-hairline); font-size: 12.5px;">
                      <span class="mono">{{ p.sku || p.ebayItemId }}</span>
                      <span class="tnum">
                        <span class="muted">{{ p.price | currency:p.currency }}</span>
                        &rarr;
                        <strong style="color: var(--accent-text);">{{ previewPrice(p.price) | currency:p.currency }}</strong>
                      </span>
                    </div>
                  }
                </div>
              } @else if (kind === 'stock') {
                <div class="field">
                  <label>Stock Update Mode</label>
                  <select [(ngModel)]="bulkStockMode" name="bulkStockMode">
                    <option value="SetExact">Set Exact Quantity</option>
                    <option value="Delta">Adjust Quantity (+5 or -2)</option>
                  </select>
                </div>
                <div class="field">
                  <label>{{ bulkStockMode === 'SetExact' ? 'New Exact Quantity' : 'Quantity Change (+/-)' }}</label>
                  <input type="number" [(ngModel)]="bulkStockValue" name="bulkStockValue" />
                </div>

                <div style="margin-top: 14px;">
                  <div class="muted" style="font-size: 11.5px; font-weight: 650; margin-bottom: 6px;">
                    Live Preview (first {{ selectedPreview().length }} of {{ selectedIds().size }}):
                  </div>
                  @for (p of selectedPreview(); track p.listingId) {
                    <div style="display: flex; justify-content: space-between; padding: 7px 10px; border-bottom: 1px solid var(--border-hairline); font-size: 12.5px;">
                      <span class="mono">{{ p.sku || p.ebayItemId }}</span>
                      <span class="tnum">
                        <span class="muted">{{ p.quantity }} qty</span>
                        &rarr;
                        <strong style="color: var(--accent-text);">{{ previewStock(p.quantity) }} qty</strong>
                      </span>
                    </div>
                  }
                </div>
              } @else {
                <div class="banner danger">
                  You are about to end <strong>{{ selectedIds().size }} active listing(s)</strong>. Each listing will move to Ended Listings and be individually tracked in Operations &amp; Audit. Blocked automatically if your Daily Delist Cap is exceeded.
                </div>
                <div class="field">
                  <label>Official eBay End Reason Code</label>
                  <select [(ngModel)]="bulkDelistReason" name="bulkDelistReason">
                    <option value="NotAvailable">NotAvailable — Out of stock / no longer available</option>
                    <option value="Incorrect">Incorrect — Error in listing details</option>
                    <option value="LostOrBroken">LostOrBroken — Damaged or lost</option>
                    <option value="OtherListingError">OtherListingError — Other listing error</option>
                  </select>
                </div>
              }
            </div>

            <div class="drawer-foot">
              <button class="btn" (click)="bulkModal.set(null)">Cancel</button>
              <button
                class="btn"
                [class.primary]="kind !== 'delist'"
                [class.danger]="kind === 'delist'"
                [disabled]="runningBulk()"
                (click)="executeBulk(kind)"
              >
                @if (runningBulk()) { Applying... }
                @else if (kind === 'price') { Apply Price Update ({{ selectedIds().size }}) }
                @else if (kind === 'stock') { Apply Stock Update ({{ selectedIds().size }}) }
                @else { Confirm Bulk Delist ({{ selectedIds().size }}) }
              </button>
            </div>
          </aside>
        </div>
      }
    </div>
  `
})
export class ListingsComponent implements OnInit {
  private readonly api = inject(RelisterApiService);
  readonly ebayStatus = inject(EbayStatusService);
  readonly fitmentTemplates = inject(FitmentTemplatesService);
  private readonly route = inject(ActivatedRoute);
  private readonly toast = inject(ToastService);
  private readonly lightbox = inject(LightboxService);

  @HostListener('window:keydown.escape')
  onEscape(): void {
    if (this.lightbox.state()) return;
    if (this.bulkModal()) {
      this.bulkModal.set(null);
    } else if (this.delisting()) {
      this.delisting.set(null);
    } else if (this.editing()) {
      this.closeEdit();
    }
  }

  openPhotoLightbox(event: MouseEvent, item: ListingDto): void {
    const imgs = (item.imageUrls && item.imageUrls.length > 0)
      ? item.imageUrls
      : (item.details?.imageUrls ?? []);
    if (imgs.length === 0) return;
    event.stopPropagation();
    this.lightbox.open(imgs, 0, item.sku || item.title);
  }

  // Smart Edit Drawer helpers (Category search, Conditions, Policies, VIN decoder)
  showEditCatSearch = signal(false);
  editCatQuery = '';
  searchingEditCats = signal(false);
  editCatSuggestions = signal<EbayCategorySuggestionDto[]>([]);
  editAllowedConditions = signal<EbayConditionOptionDto[]>(EDIT_FALLBACK_CONDITIONS);
  editConditionsVerified = signal(false);
  editPolicies = signal<EbayBusinessPoliciesResultDto | null>(null);
  decodingEditVin = signal(false);
  editDecodedVin = signal<VinDecodeResultDto | null>(null);

  listings = signal<ListingDto[]>([]);
  editing = signal<ListingDto | null>(null);
  drawerTab = signal<DrawerTab>('general');
  tab = signal<ActiveTab>('all');
  syncing = signal(false);
  syncingOrders = signal(false);
  savingEdit = signal(false);
  brokenThumbs = signal<Set<string>>(new Set());

  // Inline row quick-edit state
  inlineId = signal<string | null>(null);
  inlinePrice = 0;
  inlineQty = 0;
  savingInline = signal(false);

  // Per-listing History & Revert state
  listingHistory = signal<ListingHistoryEntryDto[]>([]);
  historyLoading = signal(false);
  revertingOpId = signal<string | null>(null);

  // Delist confirmation state
  delisting = signal<ListingDto | null>(null);
  delistReason = 'NotAvailable';
  savingDelist = signal(false);

  // Multi-select Bulk Actions state (#2)
  selectedIds = signal<Set<string>>(new Set());
  bulkModal = signal<BulkModalKind>(null);
  bulkPriceMode: 'Percent' | 'FixedDelta' | 'SetExact' = 'Percent';
  bulkPriceValue = 5;
  bulkStockMode: 'SetExact' | 'Delta' = 'SetExact';
  bulkStockValue = 10;
  bulkDelistReason = 'NotAvailable';
  runningBulk = signal(false);

  search = '';
  page = signal(1);
  pageSize = signal(25);
  sort = signal<'newest' | 'price_asc' | 'price_desc' | 'qty_asc' | 'title_asc'>('newest');
  loadingPage = signal(false);
  totalCount = signal(0);
  allCount = signal(0);
  fitmentCount = signal(0);
  lowStockCount = signal(0);
  withPhotosCount = signal(0);
  private searchTimer: ReturnType<typeof setTimeout> | null = null;

  // Full edit drawer fields
  editTitle = '';
  editSubtitle = '';
  editSku = '';
  editCategoryId = '';
  editConditionId = '3000';
  editConditionDesc = '';
  editDescription = '';
  editPrice = 0;
  editQty = 0;
  editBrand = '';
  editMpn = '';
  editOem = '';
  editInterchange = '';
  editHollander = '';
  editStockNo = '';
  editDonorVin = '';
  editMileage = '';
  editGrade = '';
  editPlacement = '';
  editUniversalFitment = false;
  editWarranty = '';
  editProp65 = '';
  editImageUrls: string[] = [];
  newEditImageUrl = '';
  draggedEditImgIndex = signal<number | null>(null);
  dragOverEditImgIndex = signal<number | null>(null);
  editWeight: number | undefined;
  editLen: number | undefined;
  editWid: number | undefined;
  editDep: number | undefined;
  editDispatch = 1;
  editShippingPolicy = '';
  editReturnPolicy = '';
  editPaymentPolicy = '';
  editFitments: FitmentEntryDto[] = [];

  readonly paged = computed(() => this.listings());
  readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalCount() / this.pageSize())));
  readonly pageStart = computed(() => this.totalCount() === 0 ? 0 : (this.page() - 1) * this.pageSize() + 1);
  readonly pageEnd = computed(() => Math.min(this.totalCount(), this.page() * this.pageSize()));

  readonly allPageSelected = computed(() => {
    const list = this.paged();
    const sel = this.selectedIds();
    return list.length > 0 && list.every(x => sel.has(x.listingId));
  });

  setTab(next: ActiveTab): void {
    this.tab.set(next);
    this.page.set(1);
    void this.load();
  }

  setSort(next: 'newest' | 'price_asc' | 'price_desc' | 'qty_asc' | 'title_asc'): void {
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

  readonly selectedPreview = computed(() => {
    const sel = this.selectedIds();
    return this.listings().filter(x => sel.has(x.listingId)).slice(0, 6);
  });

  async ngOnInit(): Promise<void> {
    this.route.queryParamMap.subscribe(p => {
      const q = p.get('q') ?? '';
      if (q !== this.search) {
        this.search = q;
        void this.load();
      }
    });
    await this.load();
  }

  async syncSoldOrdersNow(): Promise<void> {
    this.syncingOrders.set(true);
    try {
      const res = await firstValueFrom(this.api.syncSoldOrders(14));
      await this.load();
      this.toast.show(
        'ok',
        'Sold orders checked',
        `${res.ordersChecked} order line(s) checked · ${res.listingsMarkedSold} marked Sold/Ended · ${res.listingsDecremented} qty decremented.`
      );
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to sync eBay orders.';
      this.toast.show('danger', 'Order sync failed', detail);
    } finally {
      this.syncingOrders.set(false);
    }
  }

  async load(): Promise<void> {
    this.loadingPage.set(true);
    try {
      const res = await firstValueFrom(
        this.api.getActiveListingsPaged(this.page(), this.pageSize(), this.tab(), this.search, this.sort())
      );
      this.listings.set(res.items);
      this.totalCount.set(res.totalCount);
      this.allCount.set(res.allCount);
      this.fitmentCount.set(res.fitmentCount);
      this.lowStockCount.set(res.lowStockCount);
      this.withPhotosCount.set(res.withPhotosCount);
      if (this.page() > this.totalPages()) {
        this.page.set(this.totalPages());
      }
    } finally {
      this.loadingPage.set(false);
    }
  }

  primaryImage(item: ListingDto): string | null {
    return item.imageUrls?.[0] ?? item.details?.imageUrls?.[0] ?? null;
  }

  markThumbBroken(url: string): void {
    const next = new Set(this.brokenThumbs());
    next.add(url);
    this.brokenThumbs.set(next);
  }

  startInline(item: ListingDto): void {
    this.inlineId.set(item.listingId);
    this.inlinePrice = item.price;
    this.inlineQty = item.quantity;
  }

  async saveInline(item: ListingDto): Promise<void> {
    this.savingInline.set(true);
    try {
      await firstValueFrom(this.api.updateListing(item.listingId, {
        title: item.title,
        sku: item.sku,
        price: Number(this.inlinePrice),
        quantity: Number(this.inlineQty)
      }));
      this.inlineId.set(null);
      this.toast.show('ok', 'Updated inline', `${item.sku || item.ebayItemId}: $${Number(this.inlinePrice).toFixed(2)} · Qty ${this.inlineQty}`);
      await this.load();
    } catch {
      this.toast.show('danger', 'Update failed', 'Price must be > 0 and quantity >= 0.');
    } finally {
      this.savingInline.set(false);
    }
  }

  openEdit(item: ListingDto): void {
    const d = item.details;
    this.editing.set(item);
    this.drawerTab.set('general');
    this.editTitle = item.title;
    this.editSubtitle = d?.subtitle ?? '';
    this.editSku = item.sku ?? '';
    this.editCategoryId = item.categoryId;
    this.editConditionId = d?.conditionId ?? '3000';
    this.editConditionDesc = d?.conditionDescription ?? '';
    this.editDescription = d?.description ?? '';
    this.editPrice = item.price;
    this.editQty = item.quantity;
    this.editBrand = d?.brand ?? '';
    this.editMpn = d?.manufacturerPartNumber ?? '';
    this.editOem = d?.oemPartNumber ?? '';
    this.editInterchange = d?.interchangePartNumber ?? '';
    this.editHollander = d?.hollanderInterchange ?? '';
    this.editStockNo = d?.stockNumber ?? '';
    this.editDonorVin = d?.donorVin ?? '';
    this.editMileage = d?.mileage ?? '';
    this.editGrade = d?.partGrade ?? '';
    this.editPlacement = d?.placementOnVehicle ?? '';
    this.editUniversalFitment = d?.universalFitment ?? false;
    this.editWarranty = d?.warranty ?? '';
    this.editProp65 = d?.prop65Warning ?? '';
    this.editImageUrls = [...(item.imageUrls ?? d?.imageUrls ?? [])];
    this.newEditImageUrl = '';
    this.editWeight = d?.weightLbs;
    this.editLen = d?.packageLengthIn;
    this.editWid = d?.packageWidthIn;
    this.editDep = d?.packageDepthIn;
    this.editDispatch = d?.dispatchTimeMax ?? 1;
    this.editShippingPolicy = d?.shippingProfileName ?? '';
    this.editReturnPolicy = d?.returnProfileName ?? '';
    this.editPaymentPolicy = d?.paymentProfileName ?? '';
    this.editFitments = (d?.fitmentVehicles ?? []).map(f => ({ ...f }));
    this.showEditCatSearch.set(false);
    this.editCatQuery = '';
    this.editCatSuggestions.set([]);
    this.editDecodedVin.set(null);
    void this.loadEditCategoryConditions(item.categoryId);
    if (!this.editPolicies()) {
      void this.loadEditPolicies();
    }
  }

  hasPolicyName(list: { name: string }[], value: string): boolean {
    return list.some(p => p.name === value);
  }

  async loadEditPolicies(): Promise<void> {
    try {
      this.editPolicies.set(await firstValueFrom(this.api.getBusinessPolicies('EBAY_US')));
    } catch {
      // ignore if disconnected
    }
  }

  async loadEditCategoryConditions(catId: string): Promise<void> {
    const clean = (catId ?? '').trim();
    if (!clean) return;
    try {
      const policy = await firstValueFrom(this.api.getCategoryConditions(clean, 'EBAY_MOTORS_US'));
      if (policy?.allowedConditions?.length) {
        this.editAllowedConditions.set(policy.allowedConditions);
        this.editConditionsVerified.set(true);
        return;
      }
    } catch {
      // fallback below
    }
    this.editAllowedConditions.set(EDIT_FALLBACK_CONDITIONS);
    this.editConditionsVerified.set(false);
  }

  async searchEditCategories(): Promise<void> {
    const q = this.editCatQuery.trim() || this.editTitle.trim();
    if (!q) return;
    this.searchingEditCats.set(true);
    try {
      this.editCatSuggestions.set(await firstValueFrom(this.api.suggestCategories(q, '100')));
    } catch {
      this.toast.show('danger', 'Category search failed', 'Ensure your eBay account is connected.');
    } finally {
      this.searchingEditCats.set(false);
    }
  }

  pickEditCategory(s: EbayCategorySuggestionDto): void {
    this.editCategoryId = s.categoryId;
    this.showEditCatSearch.set(false);
    this.editCatSuggestions.set([]);
    void this.loadEditCategoryConditions(s.categoryId);
  }

  async decodeEditDonorVin(): Promise<void> {
    const vin = this.editDonorVin.trim().toUpperCase();
    this.editDonorVin = vin;
    if (vin.length !== 17) return;
    this.decodingEditVin.set(true);
    this.editDecodedVin.set(null);
    try {
      const res = await firstValueFrom(this.api.decodeVin(vin));
      this.editDecodedVin.set(res);
      if (!this.editBrand.trim() && res.make) this.editBrand = res.make;
      this.toast.show('ok', 'VIN Decoded', res.summary);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Could not decode VIN.';
      this.toast.show('danger', 'VIN decode failed', detail);
    } finally {
      this.decodingEditVin.set(false);
    }
  }

  applyEditDecodedVin(dv: VinDecodeResultDto): void {
    if (dv.make) this.editBrand = dv.make;
    if (dv.year && dv.make && dv.model) {
      this.editFitments.push({
        year: dv.year,
        make: dv.make,
        model: dv.model,
        trim: dv.trim ?? '',
        engine: dv.engine ?? ''
      });
      this.toast.show('ok', 'Added to Fitment', `${dv.year} ${dv.make} ${dv.model} added.`);
    }
  }

  saveEditFitmentTemplate(): void {
    const valid = this.editFitments.filter(f => f.year?.trim() && f.make?.trim() && f.model?.trim());
    if (valid.length === 0) return;
    const defaultName = `${valid[0].year} ${valid[0].make} ${valid[0].model}`;
    const name = window.prompt('Save donor fitment template as:', defaultName);
    if (!name?.trim()) return;
    this.fitmentTemplates.saveTemplate(name.trim(), valid, this.editDonorVin);
    this.toast.show('ok', 'Template saved', `"${name.trim()}" ready to reuse.`);
  }

  applyEditFitmentTemplate(id: string): void {
    const tpl = this.fitmentTemplates.templates().find(t => t.id === id);
    if (!tpl) return;
    for (const v of tpl.vehicles) {
      const exists = this.editFitments.some(f =>
        f.year === v.year && f.make === v.make && f.model === v.model && (f.trim ?? '') === (v.trim ?? '')
      );
      if (!exists) this.editFitments.push({ ...v });
    }
    this.toast.show('ok', 'Template applied', `Loaded ${tpl.vehicles.length} vehicle(s) from "${tpl.name}".`);
  }

  closeEdit(): void {
    this.editing.set(null);
    this.listingHistory.set([]);
  }

  async openHistoryTab(listingId: string): Promise<void> {
    this.drawerTab.set('history');
    this.historyLoading.set(true);
    try {
      this.listingHistory.set(await firstValueFrom(this.api.getListingHistory(listingId)));
    } catch {
      this.listingHistory.set([]);
    } finally {
      this.historyLoading.set(false);
    }
  }

  async revertToBefore(item: ListingDto, operationId: string): Promise<void> {
    this.revertingOpId.set(operationId);
    try {
      const restored = await firstValueFrom(this.api.revertListingOperation(item.listingId, operationId));
      this.toast.show('ok', 'Listing reverted', `Restored previous version for ${restored.sku || restored.ebayItemId}.`);
      await this.load();
      this.openEdit(restored);
      await this.openHistoryTab(restored.listingId);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to revert this operation.';
      this.toast.show('danger', 'Revert failed', detail);
    } finally {
      this.revertingOpId.set(null);
    }
  }

  appendEditImage(): void {
    const u = this.newEditImageUrl.trim();
    if (!u || this.editImageUrls.length >= 24) return;
    this.editImageUrls.push(u);
    this.newEditImageUrl = '';
  }

  makeEditPrimary(index: number): void {
    if (index <= 0 || index >= this.editImageUrls.length) return;
    const [picked] = this.editImageUrls.splice(index, 1);
    this.editImageUrls.unshift(picked);
  }

  moveEditImage(index: number, delta: -1 | 1): void {
    const target = index + delta;
    if (target < 0 || target >= this.editImageUrls.length) return;
    const [picked] = this.editImageUrls.splice(index, 1);
    this.editImageUrls.splice(target, 0, picked);
  }

  onEditImgDragStart(index: number): void {
    this.draggedEditImgIndex.set(index);
  }

  onEditImgDragOver(event: DragEvent, index: number): void {
    event.preventDefault();
    this.dragOverEditImgIndex.set(index);
  }

  onEditImgDragLeave(index: number): void {
    if (this.dragOverEditImgIndex() === index) this.dragOverEditImgIndex.set(null);
  }

  onEditImgDrop(event: DragEvent, dropIndex: number): void {
    event.preventDefault();
    const fromIndex = this.draggedEditImgIndex();
    this.draggedEditImgIndex.set(null);
    this.dragOverEditImgIndex.set(null);
    if (fromIndex === null || fromIndex === dropIndex) return;
    const [moved] = this.editImageUrls.splice(fromIndex, 1);
    this.editImageUrls.splice(dropIndex, 0, moved);
  }

  onEditImgDragEnd(): void {
    this.draggedEditImgIndex.set(null);
    this.dragOverEditImgIndex.set(null);
  }

  async saveEdit(item: ListingDto): Promise<void> {
    if (this.newEditImageUrl.trim()) {
      this.appendEditImage();
    }
    this.savingEdit.set(true);
    try {
      const payload: UpdateListingRequest = {
        title: this.editTitle.trim(),
        subtitle: this.editSubtitle.trim() || undefined,
        sku: this.editSku.trim() || undefined,
        categoryId: this.editCategoryId.trim() || undefined,
        conditionId: this.editConditionId,
        conditionDescription: this.editConditionDesc.trim() || undefined,
        description: this.editDescription.trim() || undefined,
        price: Number(this.editPrice),
        quantity: Number(this.editQty),
        brand: this.editBrand.trim() || undefined,
        manufacturerPartNumber: this.editMpn.trim() || undefined,
        oemPartNumber: this.editOem.trim() || undefined,
        interchangePartNumber: this.editInterchange.trim() || undefined,
        hollanderInterchange: this.editHollander.trim() || undefined,
        stockNumber: this.editStockNo.trim() || undefined,
        donorVin: this.editDonorVin.trim() || undefined,
        mileage: this.editMileage.trim() || undefined,
        partGrade: this.editGrade || undefined,
        placementOnVehicle: this.editPlacement.trim() || undefined,
        universalFitment: this.editUniversalFitment,
        warranty: this.editWarranty.trim() || undefined,
        prop65Warning: this.editProp65.trim() || undefined,
        imageUrls: this.editImageUrls.map(u => u.trim()).filter(Boolean),
        weightLbs: this.editWeight,
        packageLengthIn: this.editLen,
        packageWidthIn: this.editWid,
        packageDepthIn: this.editDep,
        dispatchTimeMax: Number(this.editDispatch),
        shippingProfileName: this.editShippingPolicy.trim() || undefined,
        returnProfileName: this.editReturnPolicy.trim() || undefined,
        paymentProfileName: this.editPaymentPolicy.trim() || undefined,
        fitmentVehicles: this.editFitments.filter(f => f.year && f.make && f.model)
      };

      await firstValueFrom(this.api.updateListing(item.listingId, payload));
      this.editing.set(null);
      this.toast.show('ok', 'Listing updated', `Saved all changes for ${this.editSku || item.ebayItemId}.`);
      await this.load();
    } catch (err: unknown) {
      const e = err as { error?: { detail?: string; errors?: Record<string, string[]> } };
      const fieldErrors = e?.error?.errors ? Object.values(e.error.errors).flat().join(' ') : null;
      this.toast.show('danger', 'Update failed', fieldErrors || e?.error?.detail || 'Verify title (<=80 chars), HTTPS image URLs, and price (>0).');
    } finally {
      this.savingEdit.set(false);
    }
  }

  async syncNow(): Promise<void> {
    this.syncing.set(true);
    try {
      const res = await firstValueFrom(this.api.syncListings());
      this.toast.show('ok', 'Active listings synced', `Synced ${res.syncedCount} listings from eBay.`);
      await this.load();
    } catch (err: unknown) {
      this.toast.show('danger', 'Sync failed', (err as { error?: { detail?: string } })?.error?.detail ?? 'Connect eBay first.');
    } finally {
      this.syncing.set(false);
    }
  }

  openDelist(item: ListingDto): void {
    this.delisting.set(item);
    this.delistReason = 'NotAvailable';
  }

  async confirmDelist(item: ListingDto): Promise<void> {
    this.savingDelist.set(true);
    try {
      await firstValueFrom(this.api.delistListing(item.listingId, this.delistReason));
      this.delisting.set(null);
      this.toast.show('info', 'Listing delisted', `${item.sku || item.ebayItemId} moved to Ended Listings and tracked in Operations.`);
      await this.load();
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to end this listing.';
      this.toast.show('danger', 'Delist blocked', detail);
    } finally {
      this.savingDelist.set(false);
    }
  }

  toggleRowSelect(listingId: string, checked: boolean): void {
    const next = new Set(this.selectedIds());
    if (checked) next.add(listingId);
    else next.delete(listingId);
    this.selectedIds.set(next);
  }

  toggleSelectPage(checked: boolean): void {
    const next = new Set(this.selectedIds());
    for (const item of this.paged()) {
      if (checked) next.add(item.listingId);
      else next.delete(item.listingId);
    }
    this.selectedIds.set(next);
  }

  clearSelection(): void {
    this.selectedIds.set(new Set());
  }

  openBulkModal(kind: BulkModalKind): void {
    this.bulkModal.set(kind);
  }

  previewPrice(current: number): number {
    let val = current;
    if (this.bulkPriceMode === 'Percent') val = current * (1 + Number(this.bulkPriceValue) / 100);
    else if (this.bulkPriceMode === 'FixedDelta') val = current + Number(this.bulkPriceValue);
    else val = Number(this.bulkPriceValue);
    return Math.max(0.01, Math.round(val * 100) / 100);
  }

  previewStock(current: number): number {
    const val = this.bulkStockMode === 'Delta' ? current + Number(this.bulkStockValue) : Number(this.bulkStockValue);
    return Math.max(0, Math.round(val));
  }

  async executeBulk(kind: Exclude<BulkModalKind, null>): Promise<void> {
    const ids = [...this.selectedIds()];
    if (ids.length === 0) return;

    this.runningBulk.set(true);
    try {
      let res;
      if (kind === 'price') {
        res = await firstValueFrom(this.api.bulkUpdatePrice({
          listingIds: ids,
          mode: this.bulkPriceMode,
          value: Number(this.bulkPriceValue)
        }));
      } else if (kind === 'stock') {
        res = await firstValueFrom(this.api.bulkUpdateStock({
          listingIds: ids,
          mode: this.bulkStockMode,
          value: Math.round(Number(this.bulkStockValue))
        }));
      } else {
        res = await firstValueFrom(this.api.bulkDelist({
          listingIds: ids,
          reason: this.bulkDelistReason
        }));
      }

      this.bulkModal.set(null);
      this.clearSelection();
      this.toast.show(
        res.failed === 0 ? 'ok' : 'info',
        'Bulk action completed',
        `Updated ${res.succeeded} of ${res.requested} listing(s)${res.failed > 0 ? ` (${res.failed} skipped)` : ''}. All tracked in Operations & Audit.`
      );
      await this.load();
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Bulk action blocked by safety guardrails or validation.';
      this.toast.show('danger', 'Bulk action blocked', detail);
    } finally {
      this.runningBulk.set(false);
    }
  }
}
