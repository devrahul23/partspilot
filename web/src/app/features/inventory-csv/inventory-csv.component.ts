import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { InventoryCsvImportDto, SkuMappingDto } from '../../core/models/relister.models';

@Component({
  selector: 'app-inventory-csv',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Inventory CSV</h1>
          <p class="page-head-sub">Fail-closed stock verification against your warehouse export.</p>
        </div>
      </div>

      @if (statusMsg()) {
        <div class="banner ok">{{ statusMsg() }}</div>
      }
      @if (errorMsg()) {
        <div class="banner danger">{{ errorMsg() }}</div>
      }

      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>Stock snapshot upload</h2>
          <p>
            Once uploaded, the workspace switches to <strong>FailClosedCsv</strong> policy. Any unmapped, stale, or zero-quantity SKU blocks relisting automatically.
          </p>
        </div>

        <div class="polaris-card polaris-card-pad">
          <label
            class="dropzone"
            [class.dragover]="dragging()"
            (dragover)="onDragOver($event)"
            (dragleave)="dragging.set(false)"
            (drop)="onDrop($event)"
            style="display: block;"
          >
            <input type="file" accept=".csv,text/csv" style="display: none;" (change)="onFileSelected($event)" />
            <div style="font-weight: 600; margin-bottom: 4px;">Drop your inventory CSV here or click to browse</div>
            <div class="muted" style="font-size: 12px;">
              Columns: <span class="code-chip">sku</span> <span class="code-chip">quantity</span> · Formula-injection checked · Max 5 MB
            </div>
          </label>

          @if (latest(); as imp) {
            <dl class="prop-list tnum" style="margin-bottom: 0;">
              <dt>Active File</dt><dd>{{ imp.fileName }}</dd>
              <dt>Rows Validated</dt><dd>{{ imp.rowCount }}</dd>
              <dt>Imported At</dt><dd>{{ imp.importedAt | date:'medium' }}</dd>
              <dt>Summary</dt><dd>{{ imp.validationSummary }}</dd>
            </dl>
          }
        </div>
      </div>

      <div class="annotated-section">
        <div class="annotated-desc">
          <h2>SKU mappings</h2>
          <p>Links each eBay listing SKU to the corresponding SKU column inside your CSV file.</p>
        </div>

        <div class="polaris-card">
          <div class="index-toolbar">
            <span class="muted tnum" style="font-size: 12.5px;"><strong>{{ totalMappings() | number }}</strong> SKU mappings</span>
            <div class="inline-search">
              <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <circle cx="11" cy="11" r="8" />
                <line x1="21" y1="21" x2="16.65" y2="16.65" />
              </svg>
              <input type="search" [(ngModel)]="search" (ngModelChange)="onSearchChange()" placeholder="Search eBay or inventory SKU..." (keyup.enter)="loadMappings()" />
            </div>
          </div>
          <div class="table-scroll">
          <table class="index-table">
            <thead>
              <tr>
                <th>eBay SKU</th>
                <th>Inventory SKU</th>
                <th>Status</th>
                <th>Updated</th>
              </tr>
            </thead>
            <tbody>
              @for (m of pagedMappings(); track m.mappingId) {
                <tr>
                  <td><span class="code-chip">{{ m.ebaySku }}</span></td>
                  <td><span class="code-chip">{{ m.inventorySku }}</span></td>
                  <td><span class="pill ok">{{ m.status }}</span></td>
                  <td class="muted tnum" style="font-size: 12px;">{{ m.updatedAt | date:'short' }}</td>
                </tr>
              } @empty {
                <tr class="empty-row">
                  <td colspan="4">
                    <div class="empty-box">
                      <div class="empty-title">No SKU mappings yet</div>
                      Upload a CSV snapshot to auto-map matching SKUs.
                    </div>
                  </td>
                </tr>
              }
            </tbody>
          </table>
          </div>

          @if (totalMappings() > 0) {
            <div style="display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; padding: 12px 16px; border-top: 1px solid var(--border-hairline); font-size: 12.5px;">
              <div class="muted tnum">
                Showing <strong>{{ pageStart() | number }}–{{ pageEnd() | number }}</strong> of <strong>{{ totalMappings() | number }}</strong> SKU mappings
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
                  <button type="button" class="btn sm" [disabled]="page() <= 1" (click)="goToPage(1)">«</button>
                  <button type="button" class="btn sm" [disabled]="page() <= 1" (click)="goToPage(page() - 1)">Prev</button>
                  <span class="tnum" style="padding: 0 8px; font-weight: 600;">Page {{ page() }} / {{ totalPages() }}</span>
                  <button type="button" class="btn sm" [disabled]="page() >= totalPages()" (click)="goToPage(page() + 1)">Next</button>
                  <button type="button" class="btn sm" [disabled]="page() >= totalPages()" (click)="goToPage(totalPages())">»</button>
                </div>
              </div>
            </div>
          }
        </div>
      </div>
    </div>
  `
})
export class InventoryCsvComponent implements OnInit {
  private readonly api = inject(RelisterApiService);
  latest = signal<InventoryCsvImportDto | null>(null);
  mappings = signal<SkuMappingDto[]>([]);
  statusMsg = signal<string | null>(null);
  errorMsg = signal<string | null>(null);
  dragging = signal(false);
  page = signal(1);
  pageSize = signal(25);
  totalMappings = signal(0);
  search = '';
  private searchTimer: ReturnType<typeof setTimeout> | null = null;

  readonly totalPages = computed(() => Math.max(1, Math.ceil(this.totalMappings() / this.pageSize())));
  readonly pagedMappings = computed(() => this.mappings());
  readonly pageStart = computed(() => this.totalMappings() === 0 ? 0 : (this.page() - 1) * this.pageSize() + 1);
  readonly pageEnd = computed(() => Math.min(this.totalMappings(), this.page() * this.pageSize()));

  setPageSize(size: number): void {
    this.pageSize.set(Number(size) || 25);
    this.page.set(1);
    void this.loadMappings();
  }

  goToPage(p: number): void {
    const clamped = Math.max(1, Math.min(this.totalPages(), p));
    if (clamped === this.page()) return;
    this.page.set(clamped);
    void this.loadMappings();
  }

  onSearchChange(): void {
    if (this.searchTimer) clearTimeout(this.searchTimer);
    this.searchTimer = setTimeout(() => {
      this.page.set(1);
      void this.loadMappings();
    }, 300);
  }

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  async load(): Promise<void> {
    try {
      this.latest.set(await firstValueFrom(this.api.getLatestCsv()));
    } catch {
      this.latest.set(null);
    }
    await this.loadMappings();
  }

  async loadMappings(): Promise<void> {
    const paged = await firstValueFrom(this.api.getSkuMappingsPaged(this.page(), this.pageSize(), this.search));
    this.mappings.set(paged.items);
    this.totalMappings.set(paged.total);
  }

  onDragOver(event: DragEvent): void {
    event.preventDefault();
    this.dragging.set(true);
  }

  async onDrop(event: DragEvent): Promise<void> {
    event.preventDefault();
    this.dragging.set(false);
    const file = event.dataTransfer?.files?.[0];
    if (file) await this.upload(file);
  }

  async onFileSelected(event: Event): Promise<void> {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    if (file) await this.upload(file);
  }

  private async upload(file: File): Promise<void> {
    this.statusMsg.set(null);
    this.errorMsg.set(null);
    try {
      const imp = await firstValueFrom(this.api.uploadCsv(file));
      this.statusMsg.set(`Imported ${imp.rowCount} rows from ${imp.fileName}.`);
      await this.load();
    } catch (err: unknown) {
      this.errorMsg.set((err as { error?: { detail?: string } })?.error?.detail ?? 'CSV upload failed.');
    }
  }
}
