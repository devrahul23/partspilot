import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import * as XLSX from 'xlsx';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { EbayStatusService } from '../../core/services/ebay-status.service';
import { ToastService } from '../../core/services/toast.service';
import { ConfirmDialogService } from '../../core/services/ui-ux.service';
import {
  BulkBatchPreFlightDto,
  BulkDelistCsvResultDto,
  BulkImportBatchDetailDto,
  BulkImportBatchSummaryDto,
  BulkImportRowDto,
  CreateListingRequest,
  EbayEnvironmentDto,
  FitmentEntryDto,
  ProductionFeedStatusResultDto,
  ProductionFeedSubmitResultDto,
  SaveBulkImportBatchRequest,
  StreamingBulkUploadResultDto
} from '../../core/models/relister.models';

interface EditableDelistRow {
  id: number;
  rowNumber: number;
  itemId: string;
  sku: string;
  reason: string;
  status?: 'Delisted' | 'Skipped' | 'Failed';
  error?: string;
  timestamp?: string;
}

interface CsvColumnDef {
  id: string;
  header: string;
  normalized: string;
  included: boolean;
  isCore: boolean;
}

interface EditableCsvRow {
  id: number;
  rowId?: string;
  rowNumber: number;
  cells: Record<string, string>;
  fitmentRows: string[];
  errors: string[];
  pushState: 'pending' | 'pushed' | 'failed';
  pushError?: string;
  pushTimestamp?: string;
  createdItemId?: string;
}

const VALID_CONDITION_IDS = new Set(['1000', '1500', '2000', '2500', '3000', '7000']);

const CORE_MATCHERS = [
  (h: string) => h === 'action' || h.startsWith('action('),
  (h: string) => h === 'customlabel' || h === 'sku' || h === 'inventory_sku',
  (h: string) => h === 'category' || h === 'categoryid' || h === 'category_id',
  (h: string) => h === 'title' || h === 'name',
  (h: string) => h === 'conditionid' || h === 'condition_id' || h === 'condition',
  (h: string) => h === 'startprice' || h === 'price',
  (h: string) => h === 'quantity' || h === 'qty',
  (h: string) => h === 'picurl' || h === 'imageurls' || h === 'imageurl' || h === 'image_url',
  (h: string) => h === 'c:brand' || h === 'brand'
];

const OFFICIAL_TEMPLATE_CSV = [
  '#INFO,Version=0.0.2,Template=fx_category_template_EBAY_US',
  '*Action(SiteID=US|Country=US|Currency=USD|Version=1193),ItemID,CustomLabel,Product:UPC,Product:EPID,*Category,Category2,StoreCategory,*Title,Subtitle,*ConditionID,ConditionDescription,*Format,*Duration,*StartPrice,*Quantity,BestOfferEnabled,BestOfferAutoAcceptPrice,MinimumBestOfferPrice,ImmediatePayRequired,Description,PicURL,*Location,PostalCode,Country,DispatchTimeMax,WeightMajor,WeightMinor,WeightUnit,PackageLength,PackageWidth,PackageDepth,MeasurementUnit,PackageType,ShippingIrregular,ShippingProfileName,ReturnProfileName,PaymentProfileName,C:Brand,C:Manufacturer Part Number,C:OE/OEM Part Number,C:Interchange Part Number,C:Hollander Interchange,C:Stock Number,C:Donor Vehicle VIN,C:Mileage,C:Grade,C:Type,C:Placement on Vehicle,C:Fitment Type,C:Universal Fitment,C:Manufacturer Warranty,C:California Prop 65 Warning,Relationship,RelationshipDetails,CompatibilityNotes',
  'Add,,BNZ-MB-4012,Does not apply,,33576,,101,2019-2021 Mercedes-Benz C300 W205 OEM Alternator 150A Used,,3000,"Tested OEM used alternator removed from donor vehicle. Normal wear; see photos.",FixedPrice,GTC,149.99,1,1,140.00,125.00,1,"Genuine OEM Mercedes-Benz 150A alternator tested prior to removal.",https://cdn.example.com/benzeen/alt-1.jpg|https://cdn.example.com/benzeen/alt-2.jpg,Rancho Cordova CA,95742,US,1,14,0,lbs,11,9,8,in,LargePackage,0,Standard US Ground,30 Day Returns,Immediate Pay,Mercedes-Benz,0125711103,A0009067703,"601-10421",601-10421,BNZ-240918,WDDWF8DB5KR491820,54210 miles,A,Alternator,Engine Bay,Direct Replacement,No,60 Days,Warning: Cancer and Reproductive Harm - www.P65Warnings.ca.gov,,,',
  ',,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,Compatibility,Year=2019|Make=Mercedes-Benz|Model=C300|Trim=Base Sedan 4-Door|Engine=2.0L 1991CC l4 GAS Turbocharged,Verify OE Part Number',
  ',,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,Compatibility,Year=2020|Make=Mercedes-Benz|Model=C300|Trim=4Matic Sedan 4-Door|Engine=2.0L 1991CC l4 GAS Turbocharged,Verify OE Part Number',
  'Add,,BNZ-BMW-8890,Does not apply,,33710,,102,2020 BMW 330i G20 Left Driver LED Headlight Assembly OEM Used,,3000,"Tested OEM LED headlight with intact mounting tabs. Light surface wear.",FixedPrice,GTC,425.00,1,1,400.00,370.00,1,"Genuine OEM used BMW G20 driver side LED headlight assembly.",https://cdn.example.com/benzeen/hl-1.jpg,Rancho Cordova CA,95742,US,1,12,0,lbs,28,14,13,in,LargePackage,0,Standard US Ground,30 Day Returns,Immediate Pay,BMW,63118496133,63118496133,"114-10891L",114-10891L,BNZ-240922,3MW5R1J05L8B12904,41800 miles,A,Headlight Assembly,Front Left,Direct Replacement,No,60 Days,Warning: Cancer and Reproductive Harm - www.P65Warnings.ca.gov,,,',
  ',,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,Compatibility,Year=2020|Make=BMW|Model=330i|Trim=Base Sedan 4-Door|Engine=2.0L 1998CC l4 GAS Turbocharged,Left Driver Side Only'
].join('\n');

@Component({
  selector: 'app-imports',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <div>
      <div class="page-head">
        <div>
          <h1>Bulk CSV / Excel Studio</h1>
          <p class="page-head-sub">Upload CSV or Excel (.xlsx / .xls) files to bulk list new parts or bulk delist by ItemID / SKU with live validation and partial-failure protection.</p>
        </div>
        <div style="display: flex; gap: 8px; flex-wrap: wrap;">
          @if (studioMode() === 'list') {
            <button class="btn" (click)="downloadOfficialTemplate()">Template (.csv)</button>
            <button class="btn" (click)="downloadOfficialTemplateXlsx()">Template (.xlsx)</button>
            <button class="btn" (click)="loadSampleCsv()">Load Sample</button>
            @if (rows().length > 0) {
              <button class="btn" [disabled]="savingBatch()" (click)="saveBatchToSql()">
                {{ savingBatch() ? 'Saving...' : (dirty() ? 'Save Changes to SQL *' : (currentBatchId() ? 'Saved in SQL ✓' : 'Save to SQL')) }}
              </button>
              <button class="btn" (click)="downloadCleanedCsv()">Download Cleaned CSV</button>
              @if (issueCount() > 0) {
                <button class="btn" style="color: var(--danger);" (click)="downloadFailedRowsCsv()">
                  Download Failed Rows CSV ({{ issueCount() }})
                </button>
              }
              @if (pushFailedCount() > 0 && !bgRunning()) {
                <button class="btn" style="color: var(--accent-text);" [disabled]="ebayStatus.isDisconnected()" (click)="retryFailedRowsAsync()">
                  Retry Failed ({{ pushFailedCount() }})
                </button>
              }
              <button class="btn primary" [disabled]="readyToPushCount() === 0 || pushing() || bgRunning() || ebayStatus.isDisconnected()" (click)="pushValidToWorkspace()">
                {{ bgRunning() ? pushProgress() : (pushing() ? pushProgress() : 'Push Ready Rows (' + readyToPushCount() + ')') }}
              </button>
            }
          } @else if (studioMode() === 'delist') {
            <button class="btn" (click)="downloadDelistTemplate('csv')">Delist Template (.csv)</button>
            <button class="btn" (click)="downloadDelistTemplate('xlsx')">Delist Template (.xlsx)</button>
            @if (delistRows().length > 0) {
              <button class="btn" (click)="clearDelistRows()">Clear Rows</button>
              @if (delistFailedCount() > 0) {
                <button class="btn" style="color: var(--danger);" (click)="exportFailedDelistCsv()">
                  Export Failed ({{ delistFailedCount() }})
                </button>
              }
              <button class="btn danger" [disabled]="delistPendingCount() === 0 || delisting()" (click)="runBulkDelist()">
                {{ delisting() ? 'Delisting on eBay...' : 'Delist ' + delistPendingCount() + ' Listing(s) on eBay' }}
              </button>
            }
          } @else {
            <button class="btn" (click)="downloadRelistTemplate()">Relist Template (.csv)</button>
            @if (streamBatch(); as sb) {
              <button class="btn" (click)="exportServerFailedCsv(sb.batchId)">Export Failed CSV</button>
              <button class="btn primary" [disabled]="sb.validRows === 0 || bgRunning() || ebayStatus.isDisconnected()" (click)="startStreamJob(sb.batchId)">
                {{ bgRunning() ? 'Worker Running...' : 'Start Bulk Relist Job (' + (sb.matchedListings || sb.validRows) + ')' }}
              </button>
            }
          }
        </div>
      </div>

      <!-- Mode Switcher: List / Add vs Bulk Delist (100k) vs Bulk Relist (100k) -->
      <div class="polaris-card" style="padding: 8px 12px; display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap;">
        <div class="tab-strip">
          <button type="button" class="tab-btn" [class.active]="studioMode() === 'list'" (click)="studioMode.set('list')">
            List / Add Parts
          </button>
          <button type="button" class="tab-btn" [class.active]="studioMode() === 'delist'" (click)="studioMode.set('delist')">
            Bulk Delist (up to 100k)
            @if (delistRows().length > 0) {
              <span class="tab-count tnum">{{ delistRows().length }}</span>
            }
          </button>
          <button type="button" class="tab-btn" [class.active]="studioMode() === 'relist'" (click)="studioMode.set('relist')">
            Bulk Relist (up to 100k)
          </button>
        </div>
        <div class="muted" style="font-size: 12px;">
          @if (studioMode() === 'list') {
            Supports <span class="code-chip">.csv</span>, <span class="code-chip">.xlsx</span>, <span class="code-chip">.xls</span> · files &gt;2 MB auto-stream to SQL (up to 100k rows)
          } @else if (studioMode() === 'delist') {
            Quick paste for small batches OR stream up to <strong>100,000 rows</strong> via CSV (<span class="code-chip">ItemID</span> or <span class="code-chip">SKU</span>)
          } @else {
            Stream up to <strong>100,000 ended parts</strong> (<span class="code-chip">ItemID</span> or <span class="code-chip">SKU</span>, optional <span class="code-chip">StartPrice</span> &amp; <span class="code-chip">Quantity</span>) with Pre-Flight checks
          }
        </div>
      </div>

      <!-- ==================== GLOBAL LIVE BACKGROUND JOB MONITOR (ALL MODES) ==================== -->
      @if (bgJob(); as job) {
        <div class="polaris-card polaris-card-pad" style="margin-bottom: 14px; border-left: 4px solid var(--accent);">
          <div style="display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; margin-bottom: 10px;">
            <div>
              <div style="display: flex; align-items: center; gap: 8px; flex-wrap: wrap;">
                <strong>Background Bulk Worker — {{ job.fileName }}</strong>
                <span class="pill" [class.info]="job.status === 'Running' || job.status === 'Queued'" [class.warn]="job.status === 'Paused'" [class.ok]="job.status === 'Completed'" [class.danger]="job.status === 'Partial' || job.status === 'Cancelled'">
                  {{ job.status }}
                </span>
                @if (bgThroughputLabel()) {
                  <span class="pill neutral tnum">{{ bgThroughputLabel() }}</span>
                }
              </div>
              <div class="muted tnum" style="font-size: 12px; margin-top: 4px;">
                <strong>{{ bgProgressPercent() }}%</strong> ·
                <span style="color: var(--success);">{{ job.pushedRows | number }} done</span> ·
                <span [style.color]="job.failedRows > 0 ? 'var(--danger)' : null">{{ job.failedRows | number }} failed</span> ·
                {{ Math.max(0, job.totalRows - job.blockedRows - job.pushedRows - job.failedRows) | number }} pending
                (of {{ job.totalRows | number }} total)
              </div>
            </div>
            <div style="display: flex; gap: 8px; flex-wrap: wrap;">
              @if (job.status === 'Running' || job.status === 'Queued') {
                <button type="button" class="btn sm warn" (click)="pauseBackgroundPush()">Pause</button>
                <button type="button" class="btn sm danger" (click)="cancelBackgroundPush()">Cancel Job</button>
              } @else if (job.status === 'Paused') {
                <button type="button" class="btn sm primary" (click)="resumeBackgroundPush()">Resume</button>
                <button type="button" class="btn sm danger" (click)="cancelBackgroundPush()">Cancel Job</button>
              }
              @if (job.failedRows > 0 && job.status !== 'Running' && job.status !== 'Queued') {
                <button type="button" class="btn sm" (click)="retryFailedRowsAsync()">Retry Failed ({{ job.failedRows | number }})</button>
              }
              @if (job.failedRows > 0 || job.blockedRows > 0) {
                <button type="button" class="btn sm" (click)="exportServerFailedCsv(job.batchId)">Export Failed CSV</button>
              }
            </div>
          </div>
          <div style="height: 9px; border-radius: 999px; background: var(--bg-surface-subdued); overflow: hidden;">
            <div
              style="height: 100%; background: var(--accent); transition: width 0.35s ease;"
              [style.width.%]="bgProgressPercent()"
            ></div>
          </div>
          @if (job.status === 'Paused' && job.pausedReason) {
            <div class="banner warn" style="margin: 10px 0 0; justify-content: space-between; align-items: center;">
              <div>
                <strong>Paused Reason:</strong> {{ job.pausedReason }}
              </div>
              <div style="display: flex; gap: 8px; flex-shrink: 0;">
                @if (job.pausedReason.toLowerCase().includes('cap') || job.pausedReason.toLowerCase().includes('switch')) {
                  <a class="btn sm primary" routerLink="/settings">Adjust Cap in Settings &rarr;</a>
                } @else if (job.pausedReason.toLowerCase().includes('disconnect') || job.pausedReason.toLowerCase().includes('oauth') || job.pausedReason.toLowerCase().includes('token')) {
                  <a class="btn sm primary" routerLink="/ebay-connection">Reconnect eBay &rarr;</a>
                }
              </div>
            </div>
          }
        </div>
      }

      <!-- ==================== BULK RELIST MODE (100K STREAMING ENGINE) ==================== -->
      @if (studioMode() === 'relist') {
        <div class="polaris-card polaris-card-pad" style="margin-bottom: 14px;">
          <label
            class="dropzone"
            [class.dragover]="streamDragging()"
            (dragover)="$event.preventDefault(); streamDragging.set(true)"
            (dragleave)="streamDragging.set(false)"
            (drop)="onStreamDrop($event, 'Relist')"
            style="display: block;"
          >
            <input
              type="file"
              accept=".csv,text/csv"
              style="display: none;"
              (change)="onStreamFileSelected($event, 'Relist')"
            />
            <div style="font-weight: 700; font-size: 14.5px; margin-bottom: 6px;">
              {{ streamUploading() ? 'Streaming CSV into SQL & running Pre-Flight matching...' : 'Drop Bulk Relist CSV (up to 100,000 rows / 100 MB) here or click to browse' }}
            </div>
            <div class="muted" style="font-size: 12px;">
              Required: <span class="code-chip">ItemID</span> or <span class="code-chip">CustomLabel</span>/<span class="code-chip">SKU</span> · Optional: <span class="code-chip">StartPrice</span>, <span class="code-chip">Quantity</span> · Streams directly to SQL with zero browser lag.
            </div>
          </label>
        </div>
      }

      <!-- ==================== SERVER-STREAMED 100K BATCH PRE-FLIGHT & PAGINATED INSPECTOR ==================== -->
      @if (streamBatch(); as sb) {
        @if (studioMode() === 'relist' || studioMode() === 'delist' || (studioMode() === 'list' && rows().length === 0)) {
          <section class="metric-strip tnum" style="margin-bottom: 14px;">
            <div class="metric-cell">
              <span class="metric-label">Total Rows ({{ sb.mode }})</span>
              <strong class="metric-val">{{ sb.totalRows | number }}</strong>
              <span class="metric-sub">{{ sb.fileName }}</span>
            </div>
            <div class="metric-cell">
              <span class="metric-label">Matched &amp; Ready</span>
              <strong class="metric-val" style="color: var(--success);">{{ sb.matchedListings | number }}</strong>
              <span class="metric-sub">Verified against SQL catalog</span>
            </div>
            <div class="metric-cell">
              <span class="metric-label">Auto-Skipped</span>
              <strong class="metric-val" style="color: var(--info);">{{ sb.alreadyInTargetState | number }}</strong>
              <span class="metric-sub">Already in target state</span>
            </div>
            <div class="metric-cell">
              <span class="metric-label">Not Found / Blocked</span>
              <strong class="metric-val" [style.color]="sb.blockedRows > 0 ? 'var(--danger)' : 'var(--text-primary)'">{{ sb.blockedRows | number }}</strong>
              <span class="metric-sub">Won't burn eBay API quota</span>
            </div>
          </section>

          <div class="banner info" style="justify-content: space-between; align-items: center; margin-bottom: 14px;">
            <div>
              <strong>Execution Engine:</strong> {{ sb.engineHint }}
              @if (streamPreFlight(); as pf) {
                <div style="font-size: 12px; margin-top: 2px;">
                  Pre-Flight: <strong>{{ pf.readyRows | number }}</strong> pending · Est. <strong>{{ formatDuration(pf.estimatedSeconds) }}</strong> · {{ pf.executionStrategy }}
                </div>
              }
            </div>
            <div style="display: flex; gap: 8px; flex-wrap: wrap;">
              @if (sb.blockedRows > 0) {
                <button type="button" class="btn sm" (click)="exportServerFailedCsv(sb.batchId)">Export Issues CSV</button>
              }
              @if (ebayEnv()?.feedApiAvailable && (streamPreFlight()?.readyRows ?? sb.matchedListings) > 0) {
                <button
                  type="button"
                  class="btn sm accent"
                  [disabled]="submittingFeed() || ebayStatus.isDisconnected()"
                  (click)="submitStreamViaProductionFeed(sb.batchId)"
                  title="Submit directly via eBay Production Sell Feed API (FX_LISTING, up to 150k lines / 14.9 MB per file)"
                >
                  {{ submittingFeed() ? 'Uploading FX Feed...' : 'Submit via Production FX_LISTING Feed' }}
                </button>
              } @else if (ebayEnv(); as env) {
                <span class="pill neutral" style="font-size: 11px;" [title]="env.bulkEngineSummary">
                  {{ env.environment }} Mode · FX_LISTING unlocks in Production
                </span>
              }
              <button
                type="button"
                class="btn sm"
                [class.danger]="sb.mode === 'Delist'"
                [class.primary]="sb.mode !== 'Delist'"
                [disabled]="bgRunning() || ebayStatus.isDisconnected()"
                (click)="startStreamJob(sb.batchId)"
              >
                {{ bgRunning() ? 'Worker Running...' : ('Start ' + sb.mode + ' Job (' + (streamPreFlight()?.readyRows ?? sb.matchedListings) + ' rows)') }}
              </button>
            </div>
          </div>

          @if (feedSubmitResult(); as fr) {
            <div class="banner ok" style="justify-content: space-between; align-items: center; margin-bottom: 14px;">
              <div>
                <strong>FX_LISTING Feed Submitted:</strong> {{ fr.message }}
                <div class="mono" style="font-size: 11.5px; margin-top: 2px;">Task ID(s): {{ fr.taskIds.join(', ') }}</div>
                @if (feedStatusResult(); as fs) {
                  <div style="font-size: 12px; margin-top: 3px;">
                    @for (t of fs.tasks; track t.taskId) {
                      <span class="pill info" style="margin-right: 6px;">{{ t.taskId }}: {{ t.status }}</span>
                    }
                  </div>
                }
              </div>
              <button type="button" class="btn sm primary" [disabled]="checkingFeed()" (click)="pollFeedStatus(fr.batchId, fr.taskIds)">
                {{ checkingFeed() ? 'Polling...' : 'Check Feed Status' }}
              </button>
            </div>
          }

          <!-- Server-Paginated Row Inspector (constant O(25) memory for 100k jobs!) -->
          <div class="polaris-card" style="margin-bottom: 14px;">
            <div class="index-toolbar">
              <div class="tab-strip">
                <button type="button" class="tab-btn" [class.active]="streamRowFilter() === 'all'" (click)="setStreamFilter('all')">All</button>
                <button type="button" class="tab-btn" [class.active]="streamRowFilter() === 'ready'" (click)="setStreamFilter('ready')">Pending</button>
                <button type="button" class="tab-btn" [class.active]="streamRowFilter() === 'pushed'" (click)="setStreamFilter('pushed')">Done / Skipped</button>
                <button type="button" class="tab-btn" [class.active]="streamRowFilter() === 'issues'" (click)="setStreamFilter('issues')">Issues</button>
              </div>
              <div class="inline-search">
                <input type="search" [(ngModel)]="streamRowSearch" (keyup.enter)="loadStreamRowsPage(1)" placeholder="Search SKU or ItemID in SQL..." />
              </div>
            </div>

            <div class="table-scroll">
            <table class="index-table">
              <thead>
                <tr>
                  <th style="width: 80px;">Line</th>
                  <th>SKU / ItemID</th>
                  <th>State</th>
                  <th>eBay Item ID</th>
                  <th>Details / Error</th>
                </tr>
              </thead>
              <tbody>
                @for (r of streamRows(); track r.rowId) {
                  <tr>
                    <td class="mono muted">#{{ r.rowNumber }}</td>
                    <td><span class="code-chip">{{ r.sku || '—' }}</span></td>
                    <td>
                      @if (r.validationErrorsJson !== '[]') {
                        <span class="pill danger">Blocked</span>
                      } @else if (r.pushState === 'pushed') {
                        <span class="pill ok">Done</span>
                      } @else if (r.pushState === 'failed') {
                        <span class="pill danger">Failed</span>
                      } @else {
                        <span class="pill neutral">Pending</span>
                      }
                    </td>
                    <td class="mono">{{ r.createdEbayItemId || '—' }}</td>
                    <td style="font-size: 12px;" [style.color]="r.pushState === 'failed' || r.validationErrorsJson !== '[]' ? 'var(--danger)' : 'var(--text-muted)'">
                      {{ r.pushError || (r.validationErrorsJson !== '[]' ? r.validationErrorsJson : 'Ready for worker') }}
                    </td>
                  </tr>
                } @empty {
                  <tr class="empty-row">
                    <td colspan="5"><div class="empty-box">No rows match this filter.</div></td>
                  </tr>
                }
              </tbody>
            </table>
            </div>

            @if (streamRowsTotal() > 0) {
              <div style="display: flex; justify-content: space-between; align-items: center; gap: 10px; flex-wrap: wrap; padding: 10px 16px; border-top: 1px solid var(--border-hairline); font-size: 12.5px;">
                <span class="muted tnum">Showing page {{ streamPage() }} of {{ streamTotalPages() }} ({{ streamRowsTotal() | number }} rows in SQL)</span>
                <div style="display: inline-flex; gap: 6px;">
                  <button type="button" class="btn sm" [disabled]="streamPage() <= 1" (click)="loadStreamRowsPage(streamPage() - 1)">Prev</button>
                  <button type="button" class="btn sm" [disabled]="streamPage() >= streamTotalPages()" (click)="loadStreamRowsPage(streamPage() + 1)">Next</button>
                </div>
              </div>
            }
          </div>
        }
      }

      <!-- ==================== BULK DELIST MODE ==================== -->
      @if (studioMode() === 'delist') {
        @if (delistSummary(); as ds) {
          <div class="banner" [class.ok]="ds.failed === 0" [class.warn]="ds.failed > 0 && ds.delisted > 0" [class.danger]="ds.failed > 0 && ds.delisted === 0" style="justify-content: space-between; align-items: center;">
            <div>
              <strong>Bulk Delist Complete: {{ ds.delisted }} delisted · {{ ds.skipped }} already ended · {{ ds.failed }} failed</strong>
              @if (ds.pausedReason) {
                <div style="font-size: 12.5px; margin-top: 2px;">Paused by guardrail: {{ ds.pausedReason }}</div>
              }
            </div>
            <div style="display: flex; gap: 8px;">
              @if (ds.failed > 0) {
                <button type="button" class="btn sm" (click)="exportFailedDelistCsv()">Export Failed CSV</button>
              }
              <a class="btn sm primary" routerLink="/listings/ended">View Ended Listings</a>
            </div>
          </div>
        }

        <div class="polaris-card polaris-card-pad">
          <div class="split-grid-2">
            <label
              class="dropzone"
              [class.dragover]="delistDragging()"
              (dragover)="$event.preventDefault(); delistDragging.set(true)"
              (dragleave)="delistDragging.set(false)"
              (drop)="onDelistDrop($event)"
              style="display: block;"
            >
              <input
                type="file"
                accept=".csv,.xlsx,.xls,text/csv,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet,application/vnd.ms-excel"
                style="display: none;"
                (change)="onDelistFileSelected($event)"
              />
              <div style="font-weight: 700; font-size: 14px; margin-bottom: 6px;">
                Drop Delist CSV or Excel (.xlsx / .xls) here or click to browse
              </div>
              <div class="muted" style="font-size: 12px;">
                Only <span class="code-chip">ItemID</span> (or <span class="code-chip">SKU</span> / <span class="code-chip">CustomLabel</span>) is required. Optional <span class="code-chip">Reason</span> / <span class="code-chip">EndCode</span> column supported.
                <strong>Large CSVs (&gt;500 rows / up to 100,000 rows) automatically stream to the 10-way parallel background worker!</strong>
              </div>
            </label>

            <div style="display: flex; flex-direction: column; gap: 8px;">
              <div class="field" style="margin-bottom: 0;">
                <label>Or Paste eBay Item IDs / SKUs (one per line)</label>
                <textarea
                  rows="3"
                  [(ngModel)]="delistPasteText"
                  name="delistPasteText"
                  placeholder="110588219001&#10;110588219002&#10;BNZ-SBX-1003"
                ></textarea>
              </div>
              <div style="display: flex; gap: 8px; align-items: center; justify-content: space-between; flex-wrap: wrap;">
                <select [(ngModel)]="delistDefaultReason" name="delistDefaultReason" style="height: 32px; max-width: 100%; padding: 0 8px; border-radius: 7px; border: 1px solid var(--border-strong); background: var(--bg-input); color: var(--text-primary); font-size: 12px;">
                  <option value="NotAvailable">Default Reason: NotAvailable (Out of Stock)</option>
                  <option value="LostOrBroken">Default Reason: LostOrBroken</option>
                  <option value="Incorrect">Default Reason: Incorrect</option>
                  <option value="OtherListingError">Default Reason: OtherListingError</option>
                </select>
                <button type="button" class="btn sm primary" (click)="addPastedDelistIds()">+ Add to Delist Queue</button>
              </div>
            </div>
          </div>
        </div>

        @if (delistRows().length > 0) {
          <div class="polaris-card">
            <div class="section-card-head">
              <div>
                <h2>Delist Queue ({{ delistRows().length }} rows)</h2>
                <p>Edit ItemID, SKU, or End Reason inline, or remove rows before sending live delist requests to eBay.</p>
              </div>
              <span class="pill neutral tnum">{{ delistPendingCount() }} pending · {{ delistDoneCount() }} delisted · {{ delistFailedCount() }} failed</span>
            </div>
            <div class="table-scroll">
            <table class="index-table">
              <thead>
                <tr>
                  <th style="width: 70px;">Row</th>
                  <th>eBay ItemID</th>
                  <th>SKU (Fallback)</th>
                  <th>End Reason</th>
                  <th>Status</th>
                  <th style="text-align: right; width: 90px;">Remove</th>
                </tr>
              </thead>
              <tbody>
                @for (dr of delistRows(); track dr.id) {
                  <tr>
                    <td class="mono muted">#{{ dr.rowNumber }}</td>
                    <td>
                      <input
                        class="inline-edit-input"
                        style="width: 180px;"
                        [ngModel]="dr.itemId"
                        (ngModelChange)="updateDelistRow(dr.id, 'itemId', $event)"
                        placeholder="e.g. 110588219001"
                        [disabled]="dr.status === 'Delisted'"
                      />
                    </td>
                    <td>
                      <input
                        class="inline-edit-input"
                        style="width: 170px;"
                        [ngModel]="dr.sku"
                        (ngModelChange)="updateDelistRow(dr.id, 'sku', $event)"
                        placeholder="Optional SKU"
                        [disabled]="dr.status === 'Delisted'"
                      />
                    </td>
                    <td>
                      <select
                        [ngModel]="dr.reason"
                        (ngModelChange)="updateDelistRow(dr.id, 'reason', $event)"
                        [disabled]="dr.status === 'Delisted'"
                        style="height: 28px; padding: 0 8px; border-radius: 6px; border: 1px solid var(--border-strong); background: var(--bg-input); color: var(--text-primary); font-size: 12px;"
                      >
                        <option value="NotAvailable">NotAvailable</option>
                        <option value="LostOrBroken">LostOrBroken</option>
                        <option value="Incorrect">Incorrect</option>
                        <option value="OtherListingError">OtherListingError</option>
                      </select>
                    </td>
                    <td>
                      @if (!dr.status) {
                        <span class="pill neutral">Ready</span>
                      } @else if (dr.status === 'Delisted') {
                        <span class="pill ok">Delisted</span>
                      } @else if (dr.status === 'Skipped') {
                        <span class="pill warn">Skipped · {{ dr.error }}</span>
                      } @else {
                        <span class="pill danger">Failed</span>
                        @if (dr.error) {
                          <div style="font-size: 11px; color: var(--danger); margin-top: 2px;">{{ dr.error }}</div>
                        }
                      }
                    </td>
                    <td style="text-align: right;">
                      <button type="button" class="btn sm" (click)="removeDelistRow(dr.id)">&times;</button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
            </div>
          </div>
        }
      }

      @if (studioMode() === 'list') {

      @if (batchBanner(); as b) {
        <div class="banner" [class.ok]="b.kind === 'ok'" [class.warn]="b.kind === 'warn'" [class.danger]="b.kind === 'danger'" style="align-items: center; justify-content: space-between;">
          <div>
            <strong>{{ b.title }}</strong><br />
            <span style="font-size: 12.5px;">{{ b.detail }}</span>
          </div>
          <div style="display: flex; gap: 8px; flex-shrink: 0;">
            @if (issueCount() > 0) {
              <button type="button" class="btn sm" (click)="downloadFailedRowsCsv()">Download Failed Rows CSV</button>
            }
            @if (pushedCount() > 0) {
              <a class="btn sm primary" routerLink="/listings/active">View Active Listings</a>
            }
          </div>
        </div>
      }

      <div class="stepper-row">
        <span class="stepper-pill" [class.done]="rows().length > 0" [class.active]="rows().length === 0">1. Upload CSV</span>
        <span class="stepper-pill" [class.active]="rows().length > 0">2. Remove Unwanted Columns</span>
        <span class="stepper-pill" [class.active]="rows().length > 0">3. Edit Values &amp; Fix Errors Live</span>
        <span class="stepper-pill" [class.done]="pushedCount() > 0">4. Push to Active Listings</span>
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
          <input
            type="file"
            accept=".csv,.xlsx,.xls,text/csv,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet,application/vnd.ms-excel"
            style="display: none;"
            (change)="onFileSelected($event)"
          />
          <div style="font-weight: 700; font-size: 14px; margin-bottom: 6px;">
            Drop your eBay Seller Hub / E-Link CSV or Excel (.xlsx / .xls) here or click to browse
          </div>
          <div class="muted" style="font-size: 12px;">
            Supports <span class="code-chip">.csv</span>, <span class="code-chip">.xlsx</span>, and <span class="code-chip">.xls</span> · 56-column <span class="code-chip">#INFO</span> templates, parent-child <span class="code-chip">Compatibility</span> fitment rows, all custom <span class="code-chip">C:*</span> aspects, and <span class="code-chip">*Action=End</span> rows.
          </div>
        </label>

        @if (excelSheetNames().length > 1) {
          <div style="margin-top: 12px; display: flex; align-items: center; gap: 10px; flex-wrap: wrap;">
            <strong style="font-size: 12.5px;">Excel Sheet:</strong>
            <select
              [ngModel]="activeExcelSheet()"
              (ngModelChange)="selectExcelSheet($event)"
              style="height: 30px; padding: 0 10px; border-radius: 7px; border: 1px solid var(--border-strong); background: var(--bg-input); color: var(--text-primary); font-size: 12.5px;"
            >
              @for (sn of excelSheetNames(); track sn) {
                <option [value]="sn">{{ sn }}</option>
              }
            </select>
            <span class="muted" style="font-size: 12px;">Switching sheet reloads the table from that workbook tab.</span>
          </div>
        }
      </div>

      <!-- ==================== SAVED CSV BATCHES (SQL SERVER HISTORY) ==================== -->
      @if (savedBatches().length > 0) {
        <div class="polaris-card">
          <div class="section-card-head">
            <div>
              <h2>Saved CSV Batches (Stored in SQL Server)</h2>
              <p>Resume any uploaded CSV batch, inspect past push results, or re-download failed rows anytime.</p>
            </div>
            <button type="button" class="btn sm" (click)="loadSavedBatches()">Refresh</button>
          </div>
          <div class="table-scroll">
          <table class="index-table">
            <thead>
              <tr>
                <th>CSV File</th>
                <th>Status</th>
                <th>Rows Summary</th>
                <th>Last Updated</th>
                <th style="text-align: right;">Actions</th>
              </tr>
            </thead>
            <tbody>
              @for (b of savedBatches(); track b.batchId) {
                <tr [style.background]="currentBatchId() === b.batchId ? 'var(--accent-soft)' : null" (click)="openSavedBatch(b.batchId)">
                  <td>
                    <div style="font-weight: 650;">{{ b.fileName }}</div>
                    @if (currentBatchId() === b.batchId) {
                      <span class="pill info" style="padding: 0 6px; font-size: 10px;">Currently Open</span>
                    }
                  </td>
                  <td>
                    <span
                      class="pill"
                      [class.ok]="b.status === 'Completed'"
                      [class.warn]="b.status === 'Partial'"
                      [class.neutral]="b.status === 'Draft'"
                    >{{ b.status }}</span>
                  </td>
                  <td class="tnum" style="font-size: 12px;">
                    <strong>{{ b.totalRows }}</strong> total ·
                    <span style="color: var(--success);">{{ b.pushedRows }} pushed</span> ·
                    <span>{{ b.validRows }} ready</span>
                    @if (b.blockedRows + b.failedRows > 0) {
                      · <span style="color: var(--danger); font-weight: 600;">{{ b.blockedRows + b.failedRows }} issues</span>
                    }
                  </td>
                  <td class="muted tnum" style="font-size: 12px;">{{ b.updatedAt | date:'short' }}</td>
                  <td style="text-align: right;" (click)="$event.stopPropagation()">
                    <div style="display: inline-flex; gap: 6px;">
                      <button type="button" class="btn sm primary" (click)="openSavedBatch(b.batchId)">
                        {{ currentBatchId() === b.batchId ? 'Reload' : 'Open' }}
                      </button>
                      <button type="button" class="btn sm" style="color: var(--danger);" (click)="deleteSavedBatch(b)">Delete</button>
                    </div>
                  </td>
                </tr>
              }
            </tbody>
          </table>
          </div>
        </div>
      }

      @if (rows().length > 0) {
        <section class="metric-strip tnum">
          <div class="metric-cell">
            <span class="metric-label">Loaded File</span>
            <strong class="metric-val" style="font-size: 15px; word-break: break-all;">{{ fileName() }}</strong>
            <span class="metric-sub">{{ rows().length }} products · {{ totalFitmentRows() }} fitment rows</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Columns Kept</span>
            <strong class="metric-val" style="color: var(--accent-text);">{{ activeColumns().length }} <span class="muted" style="font-size: 13px; font-weight: 500;">/ {{ columns().length }}</span></strong>
            <span class="metric-sub">{{ removedColumns().length }} excluded before push</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Ready to Push</span>
            <strong class="metric-val" style="color: var(--success);">{{ readyToPushCount() }}</strong>
            <span class="metric-sub">{{ pushedCount() }} already pushed</span>
          </div>
          <div class="metric-cell">
            <span class="metric-label">Rows with Issues</span>
            <strong class="metric-val" [style.color]="issueCount() > 0 ? 'var(--danger)' : 'var(--text-primary)'">{{ issueCount() }}</strong>
            <span class="metric-sub">{{ blockedCount() }} blocked · {{ pushFailedCount() }} push failed</span>
          </div>
        </section>

        <!-- ==================== INTERACTIVE COLUMN MANAGER ==================== -->
        <div class="polaris-card">
          <div class="section-card-head">
            <div>
              <h2>Column Manager — Remove unwanted or add missing columns before pushing</h2>
              <p>Removed columns are excluded from the editable table, cleaned CSV export, and eBay push payload.</p>
            </div>
            <div style="display: flex; gap: 6px; flex-wrap: wrap; align-items: center;">
              <input
                type="text"
                [(ngModel)]="newColumnName"
                name="newColumnName"
                list="ebayColPresets"
                placeholder="Add column (e.g. C:Brand)"
                style="height: 30px; padding: 0 9px; border: 1px solid var(--border-strong); border-radius: 7px; background: var(--bg-input); color: var(--text-primary); font-size: 12px; width: 175px;"
                (keydown.enter)="$event.preventDefault(); addCustomColumn()"
              />
              <datalist id="ebayColPresets">
                <option value="C:Brand"></option>
                <option value="C:OE/OEM Part Number"></option>
                <option value="C:Manufacturer Part Number"></option>
                <option value="C:Hollander Interchange"></option>
                <option value="C:Donor Vehicle VIN"></option>
                <option value="C:Mileage"></option>
                <option value="C:Grade"></option>
                <option value="C:Stock Number"></option>
                <option value="ConditionDescription"></option>
                <option value="C:California Prop 65 Warning"></option>
                <option value="ShippingProfileName"></option>
                <option value="ReturnProfileName"></option>
                <option value="PaymentProfileName"></option>
                <option value="PicURL"></option>
                <option value="Subtitle"></option>
              </datalist>
              <button type="button" class="btn sm" (click)="addCustomColumn()">+ Add Column</button>
              <button type="button" class="btn sm" (click)="removeEmptyColumns()">Remove Empty Columns</button>
              @if (removedColumns().length > 0) {
                <button type="button" class="btn sm" (click)="restoreAllColumns()">Restore All ({{ removedColumns().length }})</button>
              }
            </div>
          </div>
          <div class="section-card-body">
            <div class="col-chip-wrap">
              @for (col of activeColumns(); track col.id) {
                <span class="col-chip" [class.req]="col.isCore">
                  <span>{{ col.header }}</span>
                  <button
                    type="button"
                    class="col-chip-btn"
                    [title]="'Remove column ' + col.header"
                    (click)="removeColumn(col.id)"
                  >&times;</button>
                </span>
              }
            </div>

            @if (removedColumns().length > 0) {
              <div style="margin-top: 12px; padding-top: 12px; border-top: 1px dashed var(--border-hairline);">
                <div class="muted" style="font-size: 11.5px; font-weight: 600; margin-bottom: 6px;">
                  Removed Columns (click + to restore):
                </div>
                <div class="col-chip-wrap">
                  @for (col of removedColumns(); track col.id) {
                    <span class="col-chip removed">
                      <span>{{ col.header }}</span>
                      <button
                        type="button"
                        class="col-chip-btn"
                        [title]="'Restore column ' + col.header"
                        (click)="restoreColumn(col.id)"
                      >+</button>
                    </span>
                  }
                </div>
              </div>
            }
          </div>
        </div>

        <!-- ==================== EDITABLE SPREADSHEET TABLE ==================== -->
        <div class="polaris-card">
          <div class="index-toolbar">
            <div class="tab-strip">
              <button type="button" class="tab-btn" [class.active]="filter() === 'all'" (click)="filter.set('all')">
                All Rows <span class="tab-count tnum">{{ rows().length }}</span>
              </button>
              <button type="button" class="tab-btn" [class.active]="filter() === 'valid'" (click)="filter.set('valid')">
                Ready <span class="tab-count tnum">{{ readyToPushCount() }}</span>
              </button>
              <button type="button" class="tab-btn" [class.active]="filter() === 'blocked'" (click)="filter.set('blocked')">
                Blocked <span class="tab-count tnum">{{ blockedCount() }}</span>
              </button>
              @if (pushedCount() > 0) {
                <button type="button" class="tab-btn" [class.active]="filter() === 'pushed'" (click)="filter.set('pushed')">
                  Pushed <span class="tab-count tnum">{{ pushedCount() }}</span>
                </button>
              }
              @if (pushFailedCount() > 0) {
                <button type="button" class="tab-btn" [class.active]="filter() === 'push_failed'" (click)="filter.set('push_failed')">
                  Push Failed <span class="tab-count tnum">{{ pushFailedCount() }}</span>
                </button>
              }
            </div>

            <div style="display: flex; gap: 6px; align-items: center; flex-wrap: wrap;">
              <input
                type="search"
                [ngModel]="rowSearch()"
                (ngModelChange)="onRowSearchChange($event)"
                placeholder="Search SKU or cell text..."
                style="height: 30px; padding: 0 9px; border: 1px solid var(--border-strong); border-radius: 7px; background: var(--bg-input); color: var(--text-primary); font-size: 12px; width: 175px;"
              />
              @if (selectedRowIds().size > 0) {
                <button type="button" class="btn sm danger" (click)="deleteSelectedRows()">
                  Remove Selected Rows ({{ selectedRowIds().size }})
                </button>
              }
              @if (blockedCount() > 0) {
                <button type="button" class="btn sm" style="color: var(--danger);" (click)="deleteBlockedRows()">
                  Remove All Blocked ({{ blockedCount() }})
                </button>
              }
              @if (issueCount() > 0) {
                <button type="button" class="btn sm" (click)="downloadFailedRowsCsv()">Export Failed CSV ({{ issueCount() }})</button>
              }
              @if (removedRows().length > 0) {
                <button type="button" class="btn sm" (click)="restoreRemovedRows()">
                  Undo Removed Rows ({{ removedRows().length }})
                </button>
              }
              <button type="button" class="btn sm" (click)="addBlankRow()">+ Add Row</button>
            </div>
          </div>

          <!-- Bulk Fill Column Helper -->
          <div class="bulk-bar">
            <span style="font-size: 12px; font-weight: 650; color: var(--text-secondary);">Bulk Edit Column:</span>
            <select [(ngModel)]="bulkColId" name="bulkColId">
              @for (col of activeColumns(); track col.id) {
                <option [value]="col.id">{{ col.header }}</option>
              }
            </select>
            <input
              type="text"
              [(ngModel)]="bulkValue"
              name="bulkValue"
              placeholder="New value for column..."
              style="min-width: 200px;"
            />
            <button type="button" class="btn sm" (click)="applyBulkFill(true)">Fill Empty Cells</button>
            <button type="button" class="btn sm" (click)="applyBulkFill(false)">Overwrite All Rows</button>
          </div>

          <div class="csv-sheet-wrap">
            <table class="csv-sheet">
              <thead>
                <tr>
                  <th class="sticky-col" style="min-width: 210px;">
                    <div style="display: flex; align-items: center; gap: 8px;">
                      <input
                        type="checkbox"
                        [checked]="allVisibleSelected()"
                        (change)="toggleSelectAllVisible($any($event.target).checked)"
                        title="Select all visible rows"
                      />
                      <span>Row / Status (Pinned)</span>
                    </div>
                  </th>
                  @for (col of activeColumns(); track col.id) {
                    <th>
                      <div class="th-col-flex">
                        <span>{{ col.header }}</span>
                        <button
                          type="button"
                          class="th-remove-btn"
                          [title]="'Remove column ' + col.header + ' before pushing'"
                          (click)="removeColumn(col.id)"
                        >&times;</button>
                      </div>
                    </th>
                  }
                </tr>
              </thead>
              <tbody>
                @for (row of pagedRows(); track row.id) {
                  <tr [class.row-valid]="row.errors.length === 0 && row.pushState !== 'failed'" [class.row-blocked]="row.errors.length > 0 || row.pushState === 'failed'">
                    <td class="sticky-col">
                      <div style="display: flex; align-items: center; gap: 6px;">
                        <input
                          type="checkbox"
                          [checked]="selectedRowIds().has(row.id)"
                          (change)="toggleRowSelection(row.id, $any($event.target).checked)"
                        />
                        <button
                          type="button"
                          class="row-del-btn"
                          title="Remove this row before pushing"
                          (click)="deleteRow(row.id)"
                        >&times;</button>
                        <button type="button" class="btn sm" style="height: 24px; padding: 0 7px; font-size: 11px;" (click)="inspectRow(row)">Edit</button>
                        @if (row.pushState === 'pushed') {
                          <span class="pill info" style="padding: 1px 7px; font-size: 11px;">Pushed &check;</span>
                        } @else if (row.pushState === 'failed') {
                          <span class="pill danger" style="padding: 1px 7px; font-size: 11px;" [title]="row.pushError || 'Push failed'">Push Failed</span>
                        } @else if (row.errors.length === 0) {
                          <span class="pill ok" style="padding: 1px 7px; font-size: 11px;">Ready</span>
                        } @else {
                          <span class="pill danger" style="padding: 1px 7px; font-size: 11px;" [title]="row.errors.join(' | ')">
                            Blocked ({{ row.errors.length }})
                          </span>
                        }
                      </div>
                      <div class="muted tnum" style="font-size: 10.5px; margin-top: 3px; padding-left: 22px;">
                        Line {{ row.rowNumber }}
                        @if (row.fitmentRows.length > 0) {
                          · <span style="color: var(--info); font-weight: 600;">{{ row.fitmentRows.length }} fitment</span>
                        }
                        @if (row.pushTimestamp) {
                          · {{ row.pushTimestamp | date:'shortTime' }}
                        }
                        @if (row.pushState === 'pushed' && row.createdItemId) {
                          <div class="mono" style="color: var(--success);">{{ row.createdItemId }}</div>
                        } @else if (row.pushState === 'failed' && row.pushError) {
                          <div style="color: var(--danger); max-width: 220px; white-space: normal;">{{ row.pushError }}</div>
                        } @else if (row.errors.length > 0) {
                          <div style="color: var(--danger); max-width: 220px; white-space: normal;">{{ row.errors[0] }}</div>
                        }
                      </div>
                    </td>

                    @for (col of activeColumns(); track col.id) {
                      <td>
                        <input
                          class="sheet-input"
                          [class.wide]="isWideColumn(col.normalized)"
                          [class.narrow]="isNarrowColumn(col.normalized)"
                          [ngModel]="row.cells[col.id] ?? ''"
                          (ngModelChange)="updateCell(row.id, col.id, $event)"
                        />
                      </td>
                    }
                  </tr>
                }
              </tbody>
            </table>
          </div>

          <!-- Pagination Footer Bar (handles large 10k-100k catalogs smoothly) -->
          @if (filteredRows().length > pageSize()) {
            <div class="index-toolbar" style="border-top: 1px solid var(--border-hairline); border-bottom: 0;">
              <span class="muted tnum" style="font-size: 12px;">
                Showing {{ (currentPage() - 1) * pageSize() + 1 }}–{{ Math.min(currentPage() * pageSize(), filteredRows().length) }} of {{ filteredRows().length }} rows
              </span>
              <div style="display: flex; align-items: center; gap: 8px;">
                <select
                  [ngModel]="pageSize()"
                  (ngModelChange)="pageSize.set(+$event); currentPage.set(1)"
                  style="height: 28px; padding: 0 8px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--bg-input); color: var(--text-primary); font-size: 12px;"
                >
                  <option [value]="50">50 / page</option>
                  <option [value]="100">100 / page</option>
                  <option [value]="250">250 / page</option>
                </select>
                <button type="button" class="btn sm" [disabled]="currentPage() <= 1" (click)="currentPage.set(currentPage() - 1)">Prev</button>
                <span class="tnum" style="font-size: 12px; font-weight: 600;">Page {{ currentPage() }} / {{ totalPages() }}</span>
                <button type="button" class="btn sm" [disabled]="currentPage() >= totalPages()" (click)="currentPage.set(currentPage() + 1)">Next</button>
              </div>
            </div>
          }
        </div>
      }

      <!-- ==================== ROW INSPECTOR & FITMENT DRAWER ==================== -->
      @if (inspectedRow(); as row) {
        <div class="drawer-backdrop" (click)="inspectedRowId.set(null)">
          <aside class="drawer-panel wide" (click)="$event.stopPropagation()">
            <div class="drawer-head">
              <div>
                <div class="muted" style="font-size: 11.5px;">Row Line {{ row.rowNumber }} Inspector</div>
                <h2>{{ getMappedVal(row, 'title') || 'Untitled CSV Row' }}</h2>
              </div>
              <button class="btn sm" (click)="inspectedRowId.set(null)">Done</button>
            </div>
            <div class="drawer-body">
              @if (row.pushState === 'failed' && row.pushError) {
                <div class="banner danger" style="flex-direction: column; gap: 4px;">
                  <strong>Server / eBay Push Error ({{ row.pushTimestamp | date:'medium' }}):</strong>
                  <div>{{ row.pushError }}</div>
                </div>
              } @else if (row.pushState === 'pushed') {
                <div class="banner info">
                  Pushed cleanly at {{ row.pushTimestamp | date:'medium' }} (Item ID: <span class="mono">{{ row.createdItemId }}</span>).
                </div>
              }

              @if (row.errors.length > 0) {
                <div class="banner danger" style="flex-direction: column; gap: 4px;">
                  <strong>Validation Errors ({{ row.errors.length }}):</strong>
                  @for (err of row.errors; track err) {
                    <div>&bull; {{ err }}</div>
                  }
                </div>
              } @else {
                <div class="banner ok">This row passes all eBay validation checks and is ready to push.</div>
              }

              <!-- Live PicURL Thumbnails -->
              @if (getRowImages(row).length > 0) {
                <div style="margin-bottom: 16px;">
                  <div style="font-weight: 700; font-size: 12.5px; margin-bottom: 8px;">Image URL Previews ({{ getRowImages(row).length }})</div>
                  <div class="photo-grid">
                    @for (u of getRowImages(row); track $index) {
                      <div class="photo-tile" [class.primary]="$index === 0">
                        <img [src]="u" alt="CSV photo preview" />
                        @if ($index === 0) {
                          <span class="photo-badge">Primary</span>
                        }
                      </div>
                    }
                  </div>
                </div>
              }

              <!-- Editable Active Columns for This Row -->
              <div class="form-grid-2">
                @for (col of activeColumns(); track col.id) {
                  <div class="field">
                    <label>{{ col.header }}</label>
                    <input
                      [ngModel]="row.cells[col.id] ?? ''"
                      (ngModelChange)="updateCell(row.id, col.id, $event)"
                    />
                  </div>
                }
              </div>

              <!-- Child Fitment Rows -->
              <div style="margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--border-hairline);">
                <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px;">
                  <strong>Compatibility / Fitment Child Rows ({{ row.fitmentRows.length }})</strong>
                  <button type="button" class="btn sm" (click)="addRowFitment(row.id)">+ Add Fitment Row</button>
                </div>
                @for (fit of row.fitmentRows; track $index) {
                  <div class="url-input-row">
                    <input
                      [ngModel]="row.fitmentRows[$index]"
                      (ngModelChange)="updateRowFitment(row.id, $index, $event)"
                      placeholder="Year=2020|Make=Honda|Model=Accord|Trim=EX|Engine=1.5L"
                    />
                    <button type="button" class="btn sm" (click)="removeRowFitment(row.id, $index)">&times;</button>
                  </div>
                } @empty {
                  <div class="muted" style="font-size: 12px;">No child compatibility rows attached.</div>
                }
              </div>
            </div>
            <div class="drawer-foot">
              <button class="btn primary" (click)="inspectedRowId.set(null)">Done Editing Row</button>
            </div>
          </aside>
        </div>
      }
      }
    </div>
  `
})
export class ImportsComponent implements OnInit, OnDestroy {
  private readonly api = inject(RelisterApiService);
  readonly ebayStatus = inject(EbayStatusService);
  private readonly toast = inject(ToastService);
  private readonly confirm = inject(ConfirmDialogService);

  bgJob = signal<BulkImportBatchSummaryDto | null>(null);
  private pollHandle: ReturnType<typeof setInterval> | null = null;
  private bgStartedAtMs = 0;
  private bgStartProcessed = 0;

  // 100k Streaming Job state
  ebayEnv = signal<EbayEnvironmentDto | null>(null);
  submittingFeed = signal(false);
  checkingFeed = signal(false);
  feedSubmitResult = signal<ProductionFeedSubmitResultDto | null>(null);
  feedStatusResult = signal<ProductionFeedStatusResultDto | null>(null);
  streamDragging = signal(false);
  streamUploading = signal(false);
  streamBatch = signal<StreamingBulkUploadResultDto | null>(null);
  streamPreFlight = signal<BulkBatchPreFlightDto | null>(null);
  streamRows = signal<BulkImportRowDto[]>([]);
  streamRowsTotal = signal(0);
  streamPage = signal(1);
  streamPageSize = 25;
  streamRowFilter = signal<'all' | 'ready' | 'pushed' | 'issues'>('all');
  streamRowSearch = '';

  readonly streamTotalPages = computed(() => Math.max(1, Math.ceil(this.streamRowsTotal() / this.streamPageSize)));

  readonly bgRunning = computed(() => {
    const s = this.bgJob()?.status;
    return s === 'Queued' || s === 'Running';
  });

  readonly bgProgressPercent = computed(() => {
    const job = this.bgJob();
    if (!job) return 0;
    const eligible = Math.max(1, job.totalRows - job.blockedRows);
    return Math.min(100, Math.round(((job.pushedRows + job.failedRows) / eligible) * 100));
  });

  readonly bgThroughputLabel = computed(() => {
    const job = this.bgJob();
    if (!job || (job.status !== 'Running' && job.status !== 'Queued') || this.bgStartedAtMs <= 0) return '';
    const done = job.pushedRows + job.failedRows;
    const delta = done - this.bgStartProcessed;
    const elapsedSec = Math.max(1, (Date.now() - this.bgStartedAtMs) / 1000);
    if (delta <= 0) return 'Starting worker...';
    const perMin = Math.round((delta / elapsedSec) * 60);
    const remaining = Math.max(0, job.totalRows - job.blockedRows - done);
    const etaSec = Math.ceil(remaining / Math.max(0.1, delta / elapsedSec));
    return `${perMin} rows/min · ETA ${this.formatDuration(etaSec)}`;
  });

  studioMode = signal<'list' | 'delist' | 'relist'>('list');

  // Excel workbook state for multi-sheet switching
  private loadedWorkbook: XLSX.WorkBook | null = null;
  excelSheetNames = signal<string[]>([]);
  activeExcelSheet = signal<string>('');

  // Bulk Delist mode state
  delistDragging = signal(false);
  delistPasteText = '';
  delistDefaultReason = 'NotAvailable';
  delistRows = signal<EditableDelistRow[]>([]);
  delisting = signal(false);
  delistSummary = signal<BulkDelistCsvResultDto | null>(null);
  private nextDelistId = 1;

  readonly delistPendingCount = computed(() => this.delistRows().filter(r => r.status !== 'Delisted').length);
  readonly delistDoneCount = computed(() => this.delistRows().filter(r => r.status === 'Delisted').length);
  readonly delistFailedCount = computed(() => this.delistRows().filter(r => r.status === 'Failed').length);

  savedBatches = signal<BulkImportBatchSummaryDto[]>([]);
  currentBatchId = signal<string | null>(null);
  savingBatch = signal(false);
  dirty = signal(false);

  readonly Math = Math;
  fileName = signal('');
  infoPreamble = signal<string | null>(null);
  columns = signal<CsvColumnDef[]>([]);
  rows = signal<EditableCsvRow[]>([]);
  filter = signal<'all' | 'valid' | 'blocked' | 'pushed' | 'push_failed'>('all');
  rowSearch = signal('');
  currentPage = signal(1);
  pageSize = signal(100);
  dragging = signal(false);
  inspectedRowId = signal<number | null>(null);
  selectedRowIds = signal<Set<number>>(new Set());
  removedRows = signal<EditableCsvRow[]>([]);
  newColumnName = '';

  bulkColId = '';
  bulkValue = '';

  pushing = signal(false);
  pushProgress = signal('');
  batchBanner = signal<{ kind: 'ok' | 'warn' | 'danger'; title: string; detail: string } | null>(null);

  private nextRowId = 1;

  readonly activeColumns = computed(() => this.columns().filter(c => c.included));
  readonly removedColumns = computed(() => this.columns().filter(c => !c.included));
  readonly validCount = computed(() => this.rows().filter(r => r.errors.length === 0).length);
  readonly readyToPushCount = computed(() => this.rows().filter(r => r.errors.length === 0 && r.pushState !== 'pushed').length);
  readonly blockedCount = computed(() => this.rows().filter(r => r.errors.length > 0).length);
  readonly pushedCount = computed(() => this.rows().filter(r => r.pushState === 'pushed').length);
  readonly pushFailedCount = computed(() => this.rows().filter(r => r.pushState === 'failed').length);
  readonly issueCount = computed(() => this.rows().filter(r => r.errors.length > 0 || r.pushState === 'failed').length);
  readonly totalFitmentRows = computed(() => this.rows().reduce((acc, r) => acc + r.fitmentRows.length, 0));

  readonly inspectedRow = computed(() => {
    const id = this.inspectedRowId();
    return id === null ? null : this.rows().find(r => r.id === id) ?? null;
  });

  readonly filteredRows = computed(() => {
    let list = this.rows();
    switch (this.filter()) {
      case 'valid': list = list.filter(r => r.errors.length === 0 && r.pushState !== 'pushed'); break;
      case 'blocked': list = list.filter(r => r.errors.length > 0); break;
      case 'pushed': list = list.filter(r => r.pushState === 'pushed'); break;
      case 'push_failed': list = list.filter(r => r.pushState === 'failed'); break;
    }

    const q = this.rowSearch().trim().toLowerCase();
    if (q) {
      list = list.filter(r => Object.values(r.cells).some(v => v.toLowerCase().includes(q)));
    }
    return list;
  });

  readonly totalPages = computed(() => Math.max(1, Math.ceil(this.filteredRows().length / this.pageSize())));

  readonly pagedRows = computed(() => {
    const page = Math.min(this.currentPage(), this.totalPages());
    const start = (page - 1) * this.pageSize();
    return this.filteredRows().slice(start, start + this.pageSize());
  });

  onRowSearchChange(q: string): void {
    this.rowSearch.set(q);
    this.currentPage.set(1);
  }

  readonly allVisibleSelected = computed(() => {
    const visible = this.filteredRows();
    const sel = this.selectedRowIds();
    return visible.length > 0 && visible.every(r => sel.has(r.id));
  });

  async ngOnInit(): Promise<void> {
    await this.loadSavedBatches();
    try {
      this.ebayEnv.set(await firstValueFrom(this.api.getEbayEnvironment()));
    } catch {
      this.ebayEnv.set(null);
    }
  }

  async submitStreamViaProductionFeed(batchId: string): Promise<void> {
    this.submittingFeed.set(true);
    try {
      const res = await firstValueFrom(this.api.submitProductionFeed(batchId));
      this.feedSubmitResult.set(res);
      this.feedStatusResult.set(null);
      await this.loadSavedBatches();
      this.toast.show('ok', 'FX_LISTING Feed submitted', res.message);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Production Feed submission failed.';
      this.toast.show('danger', 'Feed submission blocked', detail);
    } finally {
      this.submittingFeed.set(false);
    }
  }

  async pollFeedStatus(batchId: string, taskIds: string[]): Promise<void> {
    this.checkingFeed.set(true);
    try {
      const res = await firstValueFrom(this.api.getProductionFeedStatus(batchId, taskIds));
      this.feedStatusResult.set(res);
      await this.loadSavedBatches();
      this.toast.show('info', 'Feed status updated', `Checked ${res.tasks.length} eBay FX_LISTING task(s).`);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to check Feed status.';
      this.toast.show('danger', 'Feed status failed', detail);
    } finally {
      this.checkingFeed.set(false);
    }
  }

  ngOnDestroy(): void {
    this.stopPolling();
  }

  private stopPolling(): void {
    if (this.pollHandle !== null) {
      clearInterval(this.pollHandle);
      this.pollHandle = null;
    }
  }

  private startPollingBatch(batchId: string): void {
    this.stopPolling();
    const current = this.bgJob();
    this.bgStartedAtMs = Date.now();
    this.bgStartProcessed = current ? current.pushedRows + current.failedRows : 0;
    this.pollHandle = setInterval(() => {
      void this.pollBatchStatusOnce(batchId);
    }, 1500);
  }

  formatDuration(seconds: number): string {
    if (seconds < 60) return `${seconds}s`;
    const mins = Math.floor(seconds / 60);
    const rem = seconds % 60;
    if (mins < 60) return `${mins}m ${rem}s`;
    const hrs = Math.floor(mins / 60);
    return `${hrs}h ${mins % 60}m`;
  }

  async cancelBackgroundPush(): Promise<void> {
    const id = this.bgJob()?.batchId ?? this.currentBatchId();
    if (!id) return;
    try {
      const res = await firstValueFrom(this.api.cancelBulkImportBatch(id));
      this.bgJob.set(res);
      this.stopPolling();
      this.pushing.set(false);
      await this.loadSavedBatches();
      this.toast.show('info', 'Job cancelled', 'Remaining pending rows will not be sent to eBay.');
    } catch {
      this.toast.show('danger', 'Cancel failed', 'Unable to cancel batch.');
    }
  }

  async exportServerFailedCsv(batchId: string): Promise<void> {
    try {
      const blob = await firstValueFrom(this.api.exportBulkImportFailedCsv(batchId));
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `bulk-failed-rows-${new Date().toISOString().slice(0, 10)}.csv`;
      a.click();
      URL.revokeObjectURL(url);
    } catch {
      this.toast.show('danger', 'Export failed', 'Unable to export failed rows CSV.');
    }
  }

  downloadRelistTemplate(): void {
    const csv = [
      'ItemID,CustomLabel,StartPrice,Quantity',
      '110592257692,BNZ-SBX-1003,89.95,1',
      ',BNZ-XLS-2001,135.99,1'
    ].join('\n');
    this.downloadTextFile('ebay-bulk-relist-template.csv', csv);
    this.toast.show('ok', 'Template downloaded', 'Bulk Relist CSV template saved (ItemID or SKU required; Price & Quantity optional).');
  }

  async onStreamDrop(e: DragEvent, mode: 'Add' | 'Delist' | 'Relist'): Promise<void> {
    e.preventDefault();
    this.streamDragging.set(false);
    const file = e.dataTransfer?.files?.[0];
    if (file) await this.uploadStreamingFile(file, mode);
  }

  async onStreamFileSelected(e: Event, mode: 'Add' | 'Delist' | 'Relist'): Promise<void> {
    const file = (e.target as HTMLInputElement).files?.[0];
    if (file) await this.uploadStreamingFile(file, mode);
  }

  async uploadStreamingFile(file: File, mode: 'Add' | 'Delist' | 'Relist'): Promise<void> {
    this.streamUploading.set(true);
    try {
      const res = await firstValueFrom(this.api.uploadStreamingBulkCsv(file, mode));
      this.streamBatch.set(res);
      this.currentBatchId.set(res.batchId);
      this.rows.set([]);
      const pf = await firstValueFrom(this.api.getBulkBatchPreFlight(res.batchId));
      this.streamPreFlight.set(pf);
      this.streamRowFilter.set('all');
      await this.loadStreamRowsPage(1);
      await this.loadSavedBatches();
      this.toast.show(
        'ok',
        `Streamed ${res.totalRows.toLocaleString()} rows to SQL`,
        `${res.matchedListings.toLocaleString()} matched & ready · ${res.alreadyInTargetState.toLocaleString()} auto-skipped · ${res.blockedRows.toLocaleString()} blocked.`
      );
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Streaming CSV upload failed.';
      this.toast.show('danger', 'Upload failed', detail);
    } finally {
      this.streamUploading.set(false);
    }
  }

  async startStreamJob(batchId: string): Promise<void> {
    try {
      const queued = await firstValueFrom(this.api.pushBulkImportBatchAsync(batchId));
      this.bgJob.set(queued);
      this.currentBatchId.set(batchId);
      this.pushing.set(true);
      this.startPollingBatch(batchId);
      this.toast.show('ok', 'Background job started', `Queued '${queued.fileName}' for 10-way concurrent execution.`);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to start background job.';
      this.toast.show('danger', 'Start failed', detail);
    }
  }

  setStreamFilter(f: 'all' | 'ready' | 'pushed' | 'issues'): void {
    this.streamRowFilter.set(f);
    void this.loadStreamRowsPage(1);
  }

  async loadStreamRowsPage(page: number): Promise<void> {
    const id = this.streamBatch()?.batchId;
    if (!id) return;
    this.streamPage.set(Math.max(1, page));
    const paged = await firstValueFrom(
      this.api.getBulkImportRowsPaged(id, this.streamPage(), this.streamPageSize, this.streamRowFilter(), this.streamRowSearch)
    );
    this.streamRows.set(paged.items);
    this.streamRowsTotal.set(paged.total);
  }

  private async pollBatchStatusOnce(batchId: string): Promise<void> {
    try {
      const status = await firstValueFrom(this.api.getBulkImportBatchStatus(batchId));
      this.bgJob.set(status);
      const done = status.pushedRows + status.failedRows;
      const eligible = Math.max(1, status.totalRows - status.blockedRows);
      this.pushProgress.set(`Worker: ${done}/${eligible}...`);

      if (status.status !== 'Queued' && status.status !== 'Running') {
        this.stopPolling();
        this.pushing.set(false);
        this.pushProgress.set('');
        await this.openSavedBatch(batchId, true);
        await this.loadSavedBatches();

        if (status.status === 'Paused') {
          this.batchBanner.set({
            kind: 'warn',
            title: `Batch paused (${status.pushedRows} pushed, ${status.failedRows} failed)`,
            detail: 'Click Resume Batch to continue remaining pending rows, or inspect failed rows below.'
          });
        } else if (status.failedRows > 0 || status.blockedRows > 0) {
          this.batchBanner.set({
            kind: status.pushedRows > 0 ? 'warn' : 'danger',
            title: `Background push finished: ${status.pushedRows} pushed, ${status.failedRows} failed, ${status.blockedRows} blocked`,
            detail: 'Good rows are live in Active Listings. Fix failed rows inline, click Retry Failed, or Download Failed Rows CSV.'
          });
        } else {
          this.batchBanner.set({
            kind: 'ok',
            title: `All ${status.pushedRows} row(s) pushed cleanly to eBay Active Listings`,
            detail: 'Processed asynchronously by the background worker and tracked under Operations & Audit.'
          });
        }
      }
    } catch {
      this.stopPolling();
      this.pushing.set(false);
    }
  }

  async pauseBackgroundPush(): Promise<void> {
    const id = this.bgJob()?.batchId ?? this.currentBatchId();
    if (!id) return;
    try {
      const res = await firstValueFrom(this.api.pauseBulkImportBatch(id));
      this.bgJob.set(res);
      this.toast.show('info', 'Batch pausing', 'Worker will pause cleanly after the current chunk.');
    } catch {
      this.toast.show('danger', 'Pause failed', 'Unable to pause batch.');
    }
  }

  async resumeBackgroundPush(): Promise<void> {
    const id = this.bgJob()?.batchId ?? this.currentBatchId();
    if (!id) return;
    try {
      const res = await firstValueFrom(this.api.resumeBulkImportBatch(id));
      this.bgJob.set(res);
      this.pushing.set(true);
      this.pushProgress.set('Worker queued...');
      this.startPollingBatch(id);
      this.toast.show('ok', 'Batch resumed', 'Background worker resumed remaining pending rows.');
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to resume batch.';
      this.toast.show('danger', 'Resume failed', detail);
    }
  }

  async retryFailedRowsAsync(): Promise<void> {
    const id = this.streamBatch()?.batchId
      ?? ((!this.currentBatchId() || this.dirty()) ? await this.saveBatchToSql(true) : this.currentBatchId());
    if (!id) return;
    try {
      const res = await firstValueFrom(this.api.retryFailedBulkImportBatch(id));
      this.bgJob.set(res);
      this.pushing.set(true);
      this.pushProgress.set('Retrying failed rows...');
      this.batchBanner.set(null);
      this.startPollingBatch(id);
      this.toast.show('info', 'Retry queued', 'Background worker is retrying failed rows.');
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Unable to retry failed rows.';
      this.toast.show('danger', 'Retry failed', detail);
    }
  }

  async loadSavedBatches(): Promise<void> {
    try {
      const list = await firstValueFrom(this.api.getBulkImportBatches(25));
      this.savedBatches.set(list);
    } catch {
      // Silently ignore if db/005_bulk_import_batches.sql has not been applied yet
    }
  }

  async openSavedBatch(batchId: string, silent = false): Promise<void> {
    try {
      // Check batch summary first: large 500+ row batches open in O(25) server-paginated inspector instead of pulling 100k rows into RAM!
      const summary = await firstValueFrom(this.api.getBulkImportBatchStatus(batchId));
      if (summary.totalRows > 500 || this.streamBatch()?.batchId === batchId) {
        const pf = await firstValueFrom(this.api.getBulkBatchPreFlight(batchId));
        this.currentBatchId.set(batchId);
        this.rows.set([]);
        this.streamPreFlight.set(pf);
        this.streamBatch.set({
          batchId: summary.batchId,
          fileName: summary.fileName,
          mode: pf.mode,
          status: summary.status,
          totalRows: summary.totalRows,
          validRows: summary.validRows,
          blockedRows: summary.blockedRows,
          matchedListings: pf.readyRows,
          alreadyInTargetState: summary.pushedRows,
          notFoundCount: summary.blockedRows,
          willUseFeedApiInProduction: summary.totalRows > 500,
          engineHint: pf.executionStrategy
        });
        await this.loadStreamRowsPage(1);
        if (summary.status === 'Queued' || summary.status === 'Running' || summary.status === 'Paused') {
          this.bgJob.set(summary);
          if (summary.status === 'Queued' || summary.status === 'Running') {
            this.pushing.set(true);
            this.startPollingBatch(batchId);
          }
        }
        if (!silent) {
          this.toast.show('info', 'Large batch opened (server-paginated)', `Inspecting '${summary.fileName}' (${summary.totalRows.toLocaleString()} rows) with zero browser lag.`);
        }
        return;
      }

      const detail = await firstValueFrom(this.api.getBulkImportBatch(batchId));
      this.streamBatch.set(null);
      this.hydrateBatchDetail(detail);
      if (detail.status === 'Queued' || detail.status === 'Running' || detail.status === 'Paused') {
        this.bgJob.set(detail);
        if (detail.status === 'Queued' || detail.status === 'Running') {
          this.pushing.set(true);
          this.startPollingBatch(batchId);
        }
      } else {
        this.bgJob.set(null);
      }
      if (!silent) {
        this.toast.show('info', 'Batch loaded from SQL', `Opened '${detail.fileName}' (${this.rows().length} active rows).`);
      }
    } catch {
      if (!silent) {
        this.toast.show('danger', 'Load failed', 'Unable to load saved CSV batch from SQL Server.');
      }
    }
  }

  async deleteSavedBatch(batch: BulkImportBatchSummaryDto): Promise<void> {
    const ok = await this.confirm.ask({
      title: 'Delete saved batch?',
      message: `Permanently delete '${batch.fileName}' (${batch.totalRows.toLocaleString()} rows) from SQL batch history? Already-pushed live eBay listings will not be affected.`,
      confirmLabel: 'Yes, Delete Batch',
      cancelLabel: 'No, Keep',
      danger: true
    });
    if (!ok) return;

    try {
      await firstValueFrom(this.api.deleteBulkImportBatch(batch.batchId));
      if (this.currentBatchId() === batch.batchId) {
        this.currentBatchId.set(null);
      }
      await this.loadSavedBatches();
      this.toast.show('info', 'Batch deleted', `Removed '${batch.fileName}' from SQL history.`);
    } catch {
      this.toast.show('danger', 'Delete failed', 'Unable to delete batch.');
    }
  }

  async saveBatchToSql(silent = false): Promise<string | null> {
    if (this.rows().length === 0 && this.removedRows().length === 0) return null;
    this.savingBatch.set(true);
    try {
      const payload = this.buildSaveBatchRequest();
      const existingId = this.currentBatchId();
      const saved = existingId
        ? await firstValueFrom(this.api.updateBulkImportBatch(existingId, payload))
        : await firstValueFrom(this.api.createBulkImportBatch(payload));

      this.hydrateBatchDetail(saved);
      this.dirty.set(false);
      await this.loadSavedBatches();
      if (!silent) {
        this.toast.show('ok', 'Saved to SQL Server', `'${saved.fileName}' (${saved.totalRows} rows) persisted safely.`);
      }
      return saved.batchId;
    } catch {
      if (!silent) {
        this.toast.show('danger', 'SQL save failed', 'Ensure db/005_bulk_import_batches.sql has been executed in SSMS.');
      }
      return null;
    } finally {
      this.savingBatch.set(false);
    }
  }

  private buildSaveBatchRequest(): SaveBulkImportBatchRequest {
    const active = this.rows();
    const removed = this.removedRows();
    const all = [
      ...active.map(r => ({ row: r, isDeleted: false })),
      ...removed.map(r => ({ row: r, isDeleted: true }))
    ];

    const pushed = active.filter(r => r.pushState === 'pushed').length;
    const failed = active.filter(r => r.pushState === 'failed').length;
    const blocked = active.filter(r => r.errors.length > 0).length;
    const ready = active.filter(r => r.errors.length === 0 && r.pushState !== 'pushed').length;
    const status = pushed === active.length && active.length > 0
      ? 'Completed'
      : pushed > 0 || failed > 0
        ? 'Partial'
        : 'Draft';

    return {
      fileName: this.fileName() || 'upload.csv',
      infoPreamble: this.infoPreamble() ?? undefined,
      columnsJson: JSON.stringify(this.columns()),
      status,
      totalRows: active.length,
      validRows: ready,
      blockedRows: blocked,
      pushedRows: pushed,
      failedRows: failed,
      rows: all.map(({ row, isDeleted }) => ({
        rowId: row.rowId,
        rowNumber: row.rowNumber,
        sku: this.getMappedVal(row, 'sku') || undefined,
        cellsJson: JSON.stringify(row.cells),
        fitmentJson: JSON.stringify(row.fitmentRows),
        validationErrorsJson: JSON.stringify(row.errors),
        pushState: row.pushState,
        pushError: row.pushError,
        pushTimestamp: row.pushTimestamp,
        createdEbayItemId: row.createdItemId,
        isDeleted
      }))
    };
  }

  private hydrateBatchDetail(detail: BulkImportBatchDetailDto): void {
    const cols: CsvColumnDef[] = JSON.parse(detail.columnsJson || '[]');
    const activeRows: EditableCsvRow[] = [];
    const deletedRows: EditableCsvRow[] = [];
    this.nextRowId = 1;

    for (const r of detail.rows) {
      const mapped: EditableCsvRow = {
        id: this.nextRowId++,
        rowId: r.rowId,
        rowNumber: r.rowNumber,
        cells: JSON.parse(r.cellsJson || '{}'),
        fitmentRows: JSON.parse(r.fitmentJson || '[]'),
        errors: JSON.parse(r.validationErrorsJson || '[]'),
        pushState: (r.pushState as 'pending' | 'pushed' | 'failed') || 'pending',
        pushError: r.pushError,
        pushTimestamp: r.pushTimestamp,
        createdItemId: r.createdEbayItemId
      };
      if (r.isDeleted) deletedRows.push(mapped);
      else activeRows.push(mapped);
    }

    this.currentBatchId.set(detail.batchId);
    this.fileName.set(detail.fileName);
    this.infoPreamble.set(detail.infoPreamble ?? null);
    this.columns.set(cols);
    this.rows.set(activeRows);
    this.removedRows.set(deletedRows);
    this.selectedRowIds.set(new Set());
    this.bulkColId = cols.find(c => c.included)?.id ?? cols[0]?.id ?? '';
    this.dirty.set(false);
    this.revalidateAll();
  }

  onDragOver(e: DragEvent): void {
    e.preventDefault();
    this.dragging.set(true);
  }

  async onDrop(e: DragEvent): Promise<void> {
    e.preventDefault();
    this.dragging.set(false);
    const file = e.dataTransfer?.files?.[0];
    if (file) await this.handleSpreadsheetUpload(file);
  }

  async onFileSelected(e: Event): Promise<void> {
    const file = (e.target as HTMLInputElement).files?.[0];
    if (file) await this.handleSpreadsheetUpload(file);
  }

  private async handleSpreadsheetUpload(file: File): Promise<void> {
    const lower = file.name.toLowerCase();
    // Large CSV files (> 2 MB, e.g. 5k-100k rows) auto-stream directly to SQL so the browser never freezes!
    if (lower.endsWith('.csv') && file.size > 2 * 1024 * 1024) {
      await this.uploadStreamingFile(file, 'Add');
      return;
    }

    if (lower.endsWith('.xlsx') || lower.endsWith('.xls')) {
      try {
        const buffer = await file.arrayBuffer();
        const wb = XLSX.read(buffer, { type: 'array', raw: false });
        this.loadedWorkbook = wb;
        const sheets = wb.SheetNames ?? [];
        this.excelSheetNames.set(sheets);
        if (sheets.length === 0) {
          this.toast.show('danger', 'Empty Excel file', 'No sheets were found in the uploaded workbook.');
          return;
        }
        const firstSheet = sheets[0];
        this.activeExcelSheet.set(firstSheet);
        const csvText = XLSX.utils.sheet_to_csv(wb.Sheets[firstSheet], { blankrows: false });
        await this.parseFile(file.name, csvText);
      } catch {
        this.toast.show('danger', 'Invalid Excel file', 'Unable to read this .xlsx / .xls workbook.');
      }
      return;
    }

    this.loadedWorkbook = null;
    this.excelSheetNames.set([]);
    this.activeExcelSheet.set('');
    await this.parseFile(file.name, await file.text());
  }

  async selectExcelSheet(sheetName: string): Promise<void> {
    if (!this.loadedWorkbook || !this.loadedWorkbook.Sheets[sheetName]) return;
    this.activeExcelSheet.set(sheetName);
    const csvText = XLSX.utils.sheet_to_csv(this.loadedWorkbook.Sheets[sheetName], { blankrows: false });
    await this.parseFile(this.fileName() || 'workbook.xlsx', csvText);
  }

  downloadOfficialTemplate(): void {
    this.downloadTextFile('ebay-autoparts-template.csv', OFFICIAL_TEMPLATE_CSV);
    this.toast.show('ok', 'Template downloaded', 'Official 56-column eBay Motors CSV template saved.');
  }

  downloadOfficialTemplateXlsx(): void {
    const lines = OFFICIAL_TEMPLATE_CSV.split('\n').filter(l => !l.startsWith('#INFO'));
    const aoa = lines.map(l => this.splitLine(l));
    const ws = XLSX.utils.aoa_to_sheet(aoa);
    const wb = XLSX.utils.book_new();
    XLSX.utils.book_append_sheet(wb, ws, 'eBay Listings');
    XLSX.writeFile(wb, 'ebay-autoparts-template.xlsx');
    this.toast.show('ok', 'Excel Template downloaded', 'Ready-to-edit .xlsx template saved.');
  }

  // ==================== BULK DELIST (CSV & EXCEL) ====================
  async onDelistDrop(e: DragEvent): Promise<void> {
    e.preventDefault();
    this.delistDragging.set(false);
    const file = e.dataTransfer?.files?.[0];
    if (file) await this.handleDelistUpload(file);
  }

  async onDelistFileSelected(e: Event): Promise<void> {
    const file = (e.target as HTMLInputElement).files?.[0];
    if (file) await this.handleDelistUpload(file);
  }

  private async handleDelistUpload(file: File): Promise<void> {
    // Large CSV files (> 50 KB / > 500 rows, up to 100k rows) auto-stream to the 10-way concurrent SQL worker!
    if (file.name.toLowerCase().endsWith('.csv') && file.size > 50 * 1024) {
      await this.uploadStreamingFile(file, 'Delist');
      return;
    }
    let csvText = '';
    const lower = file.name.toLowerCase();
    if (lower.endsWith('.xlsx') || lower.endsWith('.xls')) {
      try {
        const wb = XLSX.read(await file.arrayBuffer(), { type: 'array', raw: false });
        const first = wb.SheetNames[0];
        if (!first) return;
        csvText = XLSX.utils.sheet_to_csv(wb.Sheets[first], { blankrows: false });
      } catch {
        this.toast.show('danger', 'Invalid Excel file', 'Unable to read delist workbook.');
        return;
      }
    } else {
      csvText = await file.text();
    }

    const lines = csvText.replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n').filter(l => l.trim() && !l.trimStart().startsWith('#INFO'));
    if (lines.length === 0) {
      this.toast.show('danger', 'Empty file', 'No rows found in uploaded delist file.');
      return;
    }

    const firstCols = this.splitLine(lines[0]).map(c => c.trim().toLowerCase().replace(/^\*/, ''));
    const hasHeader = firstCols.some(c => ['itemid', 'item_id', 'ebayitemid', 'sku', 'customlabel', 'reason', 'endcode', 'endreason'].includes(c));
    const itemIdx = firstCols.findIndex(c => ['itemid', 'item_id', 'ebayitemid'].includes(c));
    const skuIdx = firstCols.findIndex(c => ['sku', 'customlabel', 'inventory_sku'].includes(c));
    const reasonIdx = firstCols.findIndex(c => ['reason', 'endcode', 'endreason'].includes(c));

    const parsed: EditableDelistRow[] = [];
    const startIdx = hasHeader ? 1 : 0;
    for (let i = startIdx; i < lines.length; i++) {
      const cols = this.splitLine(lines[i]);
      let itemId = '';
      let sku = '';
      let reason = this.delistDefaultReason;

      if (hasHeader) {
        if (itemIdx >= 0 && itemIdx < cols.length) itemId = cols[itemIdx].trim();
        if (skuIdx >= 0 && skuIdx < cols.length) sku = cols[skuIdx].trim();
        if (reasonIdx >= 0 && reasonIdx < cols.length && cols[reasonIdx].trim()) reason = cols[reasonIdx].trim();
      } else {
        const firstVal = (cols[0] ?? '').trim();
        if (/^\d+$/.test(firstVal)) itemId = firstVal;
        else sku = firstVal;
        if (cols[1]?.trim()) reason = cols[1].trim();
      }

      if (!itemId && !sku) continue;
      parsed.push({ id: this.nextDelistId++, rowNumber: i + 1, itemId, sku, reason });
    }

    this.delistRows.set(parsed);
    this.delistSummary.set(null);
    this.toast.show('ok', 'Delist file loaded', `Loaded ${parsed.length} row(s) from '${file.name}'. Review and click Delist.`);
  }

  addPastedDelistIds(): void {
    const lines = this.delistPasteText.split(/[\r\n,;]+/).map(s => s.trim()).filter(Boolean);
    if (lines.length === 0) return;

    const baseRow = this.delistRows().length;
    const added: EditableDelistRow[] = lines.map((val, idx) => ({
      id: this.nextDelistId++,
      rowNumber: baseRow + idx + 1,
      itemId: /^\d+$/.test(val) ? val : '',
      sku: /^\d+$/.test(val) ? '' : val,
      reason: this.delistDefaultReason
    }));
    this.delistRows.update(list => [...list, ...added]);
    this.delistPasteText = '';
    this.delistSummary.set(null);
  }

  updateDelistRow(id: number, field: 'itemId' | 'sku' | 'reason', value: string): void {
    this.delistRows.update(list => list.map(r => r.id === id ? { ...r, [field]: value, status: undefined, error: undefined } : r));
  }

  removeDelistRow(id: number): void {
    this.delistRows.update(list => list.filter(r => r.id !== id));
  }

  clearDelistRows(): void {
    this.delistRows.set([]);
    this.delistSummary.set(null);
  }

  downloadDelistTemplate(format: 'csv' | 'xlsx'): void {
    const rows = [
      ['ItemID', 'SKU', 'Reason'],
      ['110588219001', '', 'NotAvailable'],
      ['', 'BNZ-SBX-1002', 'LostOrBroken']
    ];
    if (format === 'xlsx') {
      const ws = XLSX.utils.aoa_to_sheet(rows);
      const wb = XLSX.utils.book_new();
      XLSX.utils.book_append_sheet(wb, ws, 'Bulk Delist');
      XLSX.writeFile(wb, 'ebay-bulk-delist-template.xlsx');
    } else {
      this.downloadTextFile('ebay-bulk-delist-template.csv', rows.map(r => r.join(',')).join('\n'));
    }
    this.toast.show('ok', 'Delist template downloaded', `Saved ebay-bulk-delist-template.${format}`);
  }

  async runBulkDelist(): Promise<void> {
    const pending = this.delistRows().filter(r => r.status !== 'Delisted');
    if (pending.length === 0) return;

    this.delisting.set(true);
    this.delistSummary.set(null);
    try {
      const res = await firstValueFrom(this.api.bulkDelistCsv({
        defaultReason: this.delistDefaultReason,
        rows: pending.map(r => ({
          rowNumber: r.rowNumber,
          itemId: r.itemId.trim() || undefined,
          sku: r.sku.trim() || undefined,
          reason: r.reason.trim() || this.delistDefaultReason
        }))
      }));

      const byRowNum = new Map(res.results.map(x => [x.rowNumber, x]));
      this.delistRows.update(list => list.map(r => {
        const outcome = byRowNum.get(r.rowNumber);
        if (!outcome) return r;
        return {
          ...r,
          itemId: outcome.itemId || r.itemId,
          sku: outcome.sku || r.sku,
          status: outcome.status,
          error: outcome.error,
          timestamp: outcome.timestamp
        };
      }));

      this.delistSummary.set(res);
      this.toast.show(
        res.failed === 0 ? 'ok' : 'info',
        'Bulk Delist Finished',
        `${res.delisted} delisted · ${res.skipped} skipped · ${res.failed} failed.`
      );
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Bulk delist request failed.';
      this.toast.show('danger', 'Bulk Delist Failed', detail);
    } finally {
      this.delisting.set(false);
    }
  }

  exportFailedDelistCsv(): void {
    const failed = this.delistRows().filter(r => r.status === 'Failed');
    if (failed.length === 0) return;
    const lines = [
      'RowNumber,ItemID,SKU,Reason,Error,FailedAt',
      ...failed.map(r => [
        r.rowNumber,
        this.csvCell(r.itemId),
        this.csvCell(r.sku),
        this.csvCell(r.reason),
        this.csvCell(r.error ?? ''),
        this.csvCell(r.timestamp ?? new Date().toISOString())
      ].join(','))
    ];
    this.downloadTextFile(`failed-delist-rows-${new Date().toISOString().slice(0, 10)}.csv`, lines.join('\n'));
  }

  loadSampleCsv(): void {
    const sample = [
      OFFICIAL_TEMPLATE_CSV,
      'Add,,BNZ-BAD-903,Does not apply,,33560,,101,Title With Over 80 Characters Fails Official eBay Limit So This Used Part Row Must Be Fixed Inline,,9999,,FixedPrice,GTC,179.50,0,0,,,1,Desc,http://127.0.0.1/bad.jpg,Rancho Cordova CA,95742,US,1,15,0,lbs,12,12,8,in,LargePackage,0,Standard US Ground,30 Day Returns,Immediate Pay,,AR82100,,,,,,55000 miles,A,ABS Pump,Front,Direct Replacement,No,60 Days,Does not apply,,,'
    ].join('\n');
    void this.parseFile('benzeen-used-autoparts-sample.csv', sample);
  }

  removeColumn(colId: string): void {
    this.columns.update(cols => cols.map(c => c.id === colId ? { ...c, included: false } : c));
    if (this.bulkColId === colId) {
      this.bulkColId = this.activeColumns()[0]?.id ?? '';
    }
    this.dirty.set(true);
    this.revalidateAll();
  }

  restoreColumn(colId: string): void {
    this.columns.update(cols => cols.map(c => c.id === colId ? { ...c, included: true } : c));
    this.dirty.set(true);
    this.revalidateAll();
  }

  restoreAllColumns(): void {
    this.columns.update(cols => cols.map(c => ({ ...c, included: true })));
    this.dirty.set(true);
    this.revalidateAll();
  }

  removeEmptyColumns(): void {
    const currentRows = this.rows();
    let removed = 0;
    this.columns.update(cols => cols.map(c => {
      if (!c.included || c.isCore) return c;
      const hasAnyValue = currentRows.some(r => (r.cells[c.id] ?? '').trim().length > 0);
      if (!hasAnyValue) {
        removed++;
        return { ...c, included: false };
      }
      return c;
    }));
    if (removed > 0) this.dirty.set(true);
    this.revalidateAll();
    this.toast.show('info', 'Empty columns removed', `Excluded ${removed} completely blank column(s).`);
  }

  updateCell(rowId: number, colId: string, value: string): void {
    this.rows.update(list => list.map(r =>
      r.id === rowId
        ? {
            ...r,
            cells: { ...r.cells, [colId]: value },
            pushState: r.pushState === 'failed' ? 'pending' : r.pushState,
            pushError: r.pushState === 'failed' ? undefined : r.pushError
          }
        : r
    ));
    this.dirty.set(true);
    this.revalidateAll();
  }

  applyBulkFill(emptyOnly: boolean): void {
    if (!this.bulkColId) return;
    const colId = this.bulkColId;
    const val = this.bulkValue;
    let count = 0;
    this.rows.update(list => list.map(r => {
      const existing = (r.cells[colId] ?? '').trim();
      if (emptyOnly && existing.length > 0) return r;
      count++;
      return { ...r, cells: { ...r.cells, [colId]: val } };
    }));
    if (count > 0) this.dirty.set(true);
    this.revalidateAll();
    this.toast.show('ok', 'Bulk edit applied', `Updated ${count} row(s).`);
  }

  addBlankRow(): void {
    const cells: Record<string, string> = {};
    for (const c of this.columns()) {
      cells[c.id] = '';
    }
    const actionCol = this.findActiveCol([h => h === 'action' || h.startsWith('action(')]);
    if (actionCol) cells[actionCol.id] = 'Add';
    const condCol = this.findActiveCol([h => h === 'conditionid' || h === 'condition_id' || h === 'condition']);
    if (condCol) cells[condCol.id] = '3000';
    const qtyCol = this.findActiveCol([h => h === 'quantity' || h === 'qty']);
    if (qtyCol) cells[qtyCol.id] = '1';

    const newRow: EditableCsvRow = {
      id: this.nextRowId++,
      rowNumber: this.rows().length + 2,
      cells,
      fitmentRows: [],
      errors: [],
      pushState: 'pending'
    };
    this.rows.update(list => [...list, newRow]);
    this.dirty.set(true);
    this.revalidateAll();
  }

  addCustomColumn(): void {
    const name = this.newColumnName.trim();
    if (!name) return;
    const normalized = name.toLowerCase().replace(/^\*/, '');
    const existing = this.columns().find(c => c.normalized === normalized);
    if (existing) {
      this.restoreColumn(existing.id);
      this.newColumnName = '';
      this.toast.show('info', 'Column restored', `Restored column '${existing.header}'.`);
      return;
    }

    const colId = `col_${Date.now()}`;
    const newCol: CsvColumnDef = {
      id: colId,
      header: name,
      normalized,
      included: true,
      isCore: CORE_MATCHERS.some(fn => fn(normalized))
    };
    this.columns.update(cols => [...cols, newCol]);
    this.rows.update(list => list.map(r => ({ ...r, cells: { ...r.cells, [colId]: '' } })));
    this.bulkColId = colId;
    this.newColumnName = '';
    this.dirty.set(true);
    this.revalidateAll();
    this.toast.show('ok', 'Column added', `Added '${name}' to all rows.`);
  }

  toggleRowSelection(rowId: number, checked: boolean): void {
    const next = new Set(this.selectedRowIds());
    if (checked) next.add(rowId);
    else next.delete(rowId);
    this.selectedRowIds.set(next);
  }

  toggleSelectAllVisible(checked: boolean): void {
    const next = new Set(this.selectedRowIds());
    for (const r of this.filteredRows()) {
      if (checked) next.add(r.id);
      else next.delete(r.id);
    }
    this.selectedRowIds.set(next);
  }

  deleteRow(rowId: number): void {
    const target = this.rows().find(r => r.id === rowId);
    if (!target) return;
    if (this.inspectedRowId() === rowId) this.inspectedRowId.set(null);
    this.removedRows.update(prev => [target, ...prev]);
    this.rows.update(list => list.filter(r => r.id !== rowId));
    const nextSel = new Set(this.selectedRowIds());
    nextSel.delete(rowId);
    this.selectedRowIds.set(nextSel);
    this.dirty.set(true);
    this.revalidateAll();
  }

  deleteSelectedRows(): void {
    const sel = this.selectedRowIds();
    if (sel.size === 0) return;
    const toRemove = this.rows().filter(r => sel.has(r.id));
    this.removedRows.update(prev => [...toRemove, ...prev]);
    this.rows.update(list => list.filter(r => !sel.has(r.id)));
    this.selectedRowIds.set(new Set());
    this.dirty.set(true);
    this.revalidateAll();
    this.toast.show('info', 'Rows removed', `Removed ${toRemove.length} selected row(s). Click Undo to restore.`);
  }

  deleteBlockedRows(): void {
    const blocked = this.rows().filter(r => r.errors.length > 0);
    if (blocked.length === 0) return;
    this.removedRows.update(prev => [...blocked, ...prev]);
    this.rows.update(list => list.filter(r => r.errors.length === 0));
    const blockedIds = new Set(blocked.map(r => r.id));
    const nextSel = new Set([...this.selectedRowIds()].filter(id => !blockedIds.has(id)));
    this.selectedRowIds.set(nextSel);
    this.dirty.set(true);
    this.revalidateAll();
    this.toast.show('info', 'Blocked rows removed', `Removed ${blocked.length} blocked row(s). Click Undo to restore.`);
  }

  restoreRemovedRows(): void {
    const backup = this.removedRows();
    if (backup.length === 0) return;
    this.rows.update(list => [...list, ...backup].sort((a, b) => a.rowNumber - b.rowNumber));
    this.removedRows.set([]);
    this.dirty.set(true);
    this.revalidateAll();
    this.toast.show('ok', 'Rows restored', `Restored ${backup.length} removed row(s).`);
  }

  inspectRow(row: EditableCsvRow): void {
    this.inspectedRowId.set(row.id);
  }

  addRowFitment(rowId: number): void {
    this.rows.update(list => list.map(r =>
      r.id === rowId ? { ...r, fitmentRows: [...r.fitmentRows, 'Year=|Make=|Model='] } : r
    ));
  }

  updateRowFitment(rowId: number, idx: number, val: string): void {
    this.rows.update(list => list.map(r => {
      if (r.id !== rowId) return r;
      const copy = [...r.fitmentRows];
      copy[idx] = val;
      return { ...r, fitmentRows: copy };
    }));
  }

  removeRowFitment(rowId: number, idx: number): void {
    this.rows.update(list => list.map(r => {
      if (r.id !== rowId) return r;
      const copy = [...r.fitmentRows];
      copy.splice(idx, 1);
      return { ...r, fitmentRows: copy };
    }));
  }

  getRowImages(row: EditableCsvRow): string[] {
    const raw = this.getMappedVal(row, 'picurl');
    return raw ? raw.split('|').map(s => s.trim()).filter(u => u.startsWith('https://')) : [];
  }

  isWideColumn(normalized: string): boolean {
    return normalized === 'title' || normalized === 'name' || normalized === 'picurl'
      || normalized === 'description' || normalized === 'subtitle' || normalized.includes('warning');
  }

  isNarrowColumn(normalized: string): boolean {
    return normalized === 'startprice' || normalized === 'price' || normalized === 'quantity' || normalized === 'qty'
      || normalized === 'conditionid' || normalized === 'category' || normalized === 'categoryid'
      || normalized.startsWith('action') || normalized.startsWith('weight') || normalized.startsWith('package');
  }

  downloadCleanedCsv(): void {
    const keptCols = this.activeColumns();
    const out: string[] = [];
    if (this.infoPreamble()) out.push(this.infoPreamble()!);
    out.push(keptCols.map(c => this.csvCell(c.header)).join(','));

    const relColIdx = keptCols.findIndex(c => c.normalized === 'relationship');
    const relDetIdx = keptCols.findIndex(c => c.normalized === 'relationshipdetails');

    for (const r of this.rows()) {
      out.push(keptCols.map(c => this.csvCell(r.cells[c.id] ?? '')).join(','));
      if (relColIdx >= 0 && relDetIdx >= 0) {
        for (const fit of r.fitmentRows) {
          const fitCells = keptCols.map((_, idx) => {
            if (idx === relColIdx) return 'Compatibility';
            if (idx === relDetIdx) return this.csvCell(fit);
            return '';
          });
          out.push(fitCells.join(','));
        }
      }
    }

    const baseName = this.fileName().replace(/\.csv$/i, '') || 'listings';
    this.downloadTextFile(`${baseName}-cleaned.csv`, out.join('\n'));
    this.toast.show('ok', 'Cleaned CSV exported', `Exported ${this.rows().length} rows with ${keptCols.length} kept columns.`);
  }

  downloadFailedRowsCsv(): void {
    const problemRows = this.rows().filter(r => r.errors.length > 0 || r.pushState === 'failed');
    if (problemRows.length === 0) return;

    const keptCols = this.activeColumns();
    const out: string[] = [];
    if (this.infoPreamble()) out.push(this.infoPreamble()!);

    // Preserve ALL original kept columns + diagnostic columns so the user can fix & re-upload this exact CSV
    const headers = [...keptCols.map(c => c.header), 'IssueStage', 'ErrorDetails', 'FailedAt', 'OriginalLineNumber'];
    out.push(headers.map(h => this.csvCell(h)).join(','));

    const relColIdx = keptCols.findIndex(c => c.normalized === 'relationship');
    const relDetIdx = keptCols.findIndex(c => c.normalized === 'relationshipdetails');
    const fallbackNow = new Date().toISOString();

    for (const r of problemRows) {
      const stage = r.pushState === 'failed' ? 'PushFailed' : 'PreValidation';
      const reason = r.pushState === 'failed' ? (r.pushError || 'Server rejected row') : r.errors.join('; ');
      const failedAt = r.pushTimestamp || fallbackNow;

      const baseCells = keptCols.map(c => this.csvCell(r.cells[c.id] ?? ''));
      out.push([...baseCells, this.csvCell(stage), this.csvCell(reason), this.csvCell(failedAt), String(r.rowNumber)].join(','));

      if (relColIdx >= 0 && relDetIdx >= 0) {
        for (const fit of r.fitmentRows) {
          const fitCells = keptCols.map((_, idx) => {
            if (idx === relColIdx) return 'Compatibility';
            if (idx === relDetIdx) return this.csvCell(fit);
            return '';
          });
          out.push([...fitCells, '', '', '', ''].join(','));
        }
      }
    }

    const baseName = this.fileName().replace(/\.csv$/i, '') || 'listings';
    const stamp = new Date().toISOString().slice(0, 10);
    this.downloadTextFile(`${baseName}-failed-rows-${stamp}.csv`, out.join('\n'));
    this.toast.show('info', 'Failed rows exported', `Downloaded ${problemRows.length} issue row(s) with timestamps and all columns for easy fix & re-upload.`);
  }

  async pushValidToWorkspace(): Promise<void> {
    // Persist any unsaved column/cell edits to SQL Server first so the server-side push processes exact edits
    const batchId = (!this.currentBatchId() || this.dirty())
      ? await this.saveBatchToSql(true)
      : this.currentBatchId();

    const queueCount = this.readyToPushCount();
    if (queueCount === 0) return;

    this.pushing.set(true);
    this.batchBanner.set(null);

    try {
      // Non-blocking background worker batch push (supports 500–5,000+ rows with Pause/Resume & live progress bar)
      if (batchId) {
        this.pushProgress.set(`Queueing ${queueCount} row(s)...`);
        const queued = await firstValueFrom(this.api.pushBulkImportBatchAsync(batchId));
        this.bgJob.set(queued);
        this.pushProgress.set(`Worker: ${queued.pushedRows}/${Math.max(1, queued.totalRows - queued.blockedRows)}...`);
        this.startPollingBatch(batchId);
        this.toast.show('info', 'Background push started', `Queued ${queueCount} row(s). You can watch live progress or Pause anytime.`);
        return;
      }

      // Fallback row-by-row push only if SQL batch tables were not yet migrated
      const queue = this.rows().filter(r => r.errors.length === 0 && r.pushState !== 'pushed');
      let batchSucceeded = 0;
      let batchFailed = 0;
      let pausedReason: string | null = null;

      for (let i = 0; i < queue.length; i++) {
        const r = queue[i];
        this.pushProgress.set(`Pushing ${i + 1} / ${queue.length}...`);
        const payload = this.buildCreateRequestFromRow(r);
        try {
          const created = await firstValueFrom(this.api.createListing(payload));
          const nowIso = new Date().toISOString();
          this.rows.update(list => list.map(row =>
            row.id === r.id
              ? { ...row, pushState: 'pushed', pushError: undefined, pushTimestamp: nowIso, createdItemId: created.ebayItemId }
              : row
          ));
          batchSucceeded++;
        } catch (err: unknown) {
          const httpErr = err as { status?: number; error?: { detail?: string; errors?: Record<string, string[]> } };
          const fieldErrs = httpErr?.error?.errors ? Object.values(httpErr.error.errors).flat().join(' ') : null;
          const errMsg = fieldErrs || httpErr?.error?.detail || 'Server rejected this row.';
          const nowIso = new Date().toISOString();
          this.rows.update(list => list.map(row =>
            row.id === r.id
              ? { ...row, pushState: 'failed', pushError: errMsg, pushTimestamp: nowIso }
              : row
          ));
          batchFailed++;
          if (httpErr?.status === 409 || httpErr?.status === 429 || httpErr?.status === 401) {
            pausedReason = errMsg;
            break;
          }
        }
      }

      this.batchBanner.set({
        kind: pausedReason || batchFailed > 0 ? 'warn' : 'ok',
        title: `Push finished: ${batchSucceeded} pushed, ${batchFailed} failed`,
        detail: pausedReason ?? 'Run db/005_bulk_import_batches.sql to enable fast server-side batch pushing.'
      });
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Failed to start background push.';
      this.toast.show('danger', 'Push failed', detail);
      this.pushing.set(false);
      this.pushProgress.set('');
    } finally {
      if (!this.bgRunning()) {
        this.pushing.set(false);
        this.pushProgress.set('');
      }
    }
  }

  private buildCreateRequestFromRow(row: EditableCsvRow): CreateListingRequest {
    const rawPics = this.getMappedVal(row, 'picurl');
    const images = rawPics ? rawPics.split('|').map(s => s.trim()).filter(Boolean) : [];
    const weightMaj = Number(this.getMappedVal(row, 'weightmajor')) || 0;
    const weightMin = Number(this.getMappedVal(row, 'weightminor')) || 0;
    const totalWeight = weightMaj || weightMin ? Number((weightMaj + weightMin / 16).toFixed(2)) : undefined;

    const fitments: FitmentEntryDto[] = row.fitmentRows
      .map(line => this.parseFitmentPipeString(line))
      .filter((f): f is FitmentEntryDto => f !== null);

    return {
      sku: this.getMappedVal(row, 'sku'),
      title: this.getMappedVal(row, 'title'),
      subtitle: this.getMappedVal(row, 'subtitle') || undefined,
      categoryId: this.getMappedVal(row, 'category') || '33576',
      conditionId: this.getMappedVal(row, 'conditionid') || '3000',
      conditionDescription: this.getMappedVal(row, 'conditiondescription') || undefined,
      price: Number(this.getMappedVal(row, 'price')) || 1,
      currency: 'USD',
      quantity: Number(this.getMappedVal(row, 'quantity')) || 1,
      description: this.getMappedVal(row, 'description') || undefined,
      brand: this.getMappedVal(row, 'brand') || 'Unbranded',
      manufacturerPartNumber: this.getMappedVal(row, 'mpn') || undefined,
      oemPartNumber: this.getMappedVal(row, 'oem') || undefined,
      interchangePartNumber: this.getMappedVal(row, 'interchange') || undefined,
      placementOnVehicle: this.getMappedVal(row, 'placement') || undefined,
      universalFitment: this.getMappedVal(row, 'universal').toLowerCase() === 'yes',
      warranty: this.getMappedVal(row, 'warranty') || undefined,
      prop65Warning: this.getMappedVal(row, 'prop65') || undefined,
      imageUrls: images,
      weightLbs: totalWeight,
      packageLengthIn: Number(this.getMappedVal(row, 'packagelength')) || undefined,
      packageWidthIn: Number(this.getMappedVal(row, 'packagewidth')) || undefined,
      packageDepthIn: Number(this.getMappedVal(row, 'packagedepth')) || undefined,
      dispatchTimeMax: Number(this.getMappedVal(row, 'dispatch')) || 1,
      shippingProfileName: this.getMappedVal(row, 'shipping') || undefined,
      returnProfileName: this.getMappedVal(row, 'return') || undefined,
      paymentProfileName: this.getMappedVal(row, 'payment') || undefined,
      fitmentVehicles: fitments,
      source: 'BulkCsv',
      donorVin: this.getMappedVal(row, 'donorvin') || undefined,
      mileage: this.getMappedVal(row, 'mileage') || undefined,
      partGrade: this.getMappedVal(row, 'grade') || undefined,
      hollanderInterchange: this.getMappedVal(row, 'hollander') || undefined,
      stockNumber: this.getMappedVal(row, 'stocknumber') || undefined
    };
  }

  private parseFitmentPipeString(line: string): FitmentEntryDto | null {
    const map: Record<string, string> = {};
    for (const part of line.split('|')) {
      const idx = part.indexOf('=');
      if (idx > 0) {
        map[part.slice(0, idx).trim().toLowerCase()] = part.slice(idx + 1).trim();
      }
    }
    if (!map['year'] || !map['make'] || !map['model']) return null;
    return {
      year: map['year'],
      make: map['make'],
      model: map['model'],
      trim: map['trim'] || undefined,
      engine: map['engine'] || undefined
    };
  }

  getMappedVal(row: EditableCsvRow, field: string): string {
    const matchers: Record<string, ((h: string) => boolean)[]> = {
      action: [h => h === 'action' || h.startsWith('action(')],
      itemid: [h => h === 'itemid' || h === 'item_id' || h === 'ebayitemid'],
      sku: [h => h === 'customlabel' || h === 'sku' || h === 'inventory_sku'],
      category: [h => h === 'category' || h === 'categoryid' || h === 'category_id'],
      title: [h => h === 'title' || h === 'name'],
      subtitle: [h => h === 'subtitle'],
      conditionid: [h => h === 'conditionid' || h === 'condition_id' || h === 'condition'],
      conditiondescription: [h => h === 'conditiondescription'],
      price: [h => h === 'startprice' || h === 'price'],
      quantity: [h => h === 'quantity' || h === 'qty'],
      description: [h => h === 'description'],
      picurl: [h => h === 'picurl' || h === 'imageurls' || h === 'imageurl' || h === 'image_url'],
      brand: [h => h === 'c:brand' || h === 'brand'],
      mpn: [h => h === 'c:manufacturer part number' || h === 'mpn' || h === 'partnumber'],
      oem: [h => h === 'c:oe/oem part number' || h === 'oem'],
      interchange: [h => h === 'c:interchange part number'],
      placement: [h => h === 'c:placement on vehicle'],
      universal: [h => h === 'c:universal fitment' || h === 'universal_fitment'],
      warranty: [h => h === 'c:manufacturer warranty'],
      prop65: [h => h === 'c:california prop 65 warning'],
      weightmajor: [h => h === 'weightmajor'],
      weightminor: [h => h === 'weightminor'],
      packagelength: [h => h === 'packagelength'],
      packagewidth: [h => h === 'packagewidth'],
      packagedepth: [h => h === 'packagedepth'],
      dispatch: [h => h === 'dispatchtimemax'],
      shipping: [h => h === 'shippingprofilename' || h === 'shippingprofileid'],
      return: [h => h === 'returnprofilename' || h === 'returnprofileid'],
      payment: [h => h === 'paymentprofilename' || h === 'paymentprofileid'],
      donorvin: [h => h === 'c:donor vehicle vin' || h === 'c:vin' || h === 'vin' || h === 'donorvin'],
      mileage: [h => h === 'c:mileage' || h === 'mileage'],
      grade: [h => h === 'c:grade' || h === 'c:condition grade' || h === 'grade'],
      hollander: [h => h === 'c:hollander interchange' || h === 'c:hollander' || h === 'hollander'],
      stocknumber: [h => h === 'c:stock number' || h === 'stocknumber' || h === 'stock_number']
    };
    const col = this.findActiveCol(matchers[field] ?? []);
    return col ? (row.cells[col.id] ?? '').trim() : '';
  }

  private findActiveCol(matchers: ((h: string) => boolean)[]): CsvColumnDef | undefined {
    return this.activeColumns().find(c => matchers.some(fn => fn(c.normalized)));
  }

  private revalidateAll(): void {
    const seenSkus = new Set<string>();
    const active = this.activeColumns();
    const hasCol = (matchers: ((h: string) => boolean)[]) => active.some(c => matchers.some(fn => fn(c.normalized)));
    const hasSubtitleCol = hasCol([h => h === 'subtitle']);
    const hasBrandCol = hasCol([h => h === 'c:brand' || h === 'brand']);
    const hasUnivCol = hasCol([h => h === 'c:universal fitment' || h === 'universal_fitment']);

    this.rows.update(list => list.map(row => {
      const errors: string[] = [];
      const action = (this.getMappedVal(row, 'action') || 'Add').toLowerCase();
      const itemId = this.getMappedVal(row, 'itemid');
      const sku = this.getMappedVal(row, 'sku');
      const title = this.getMappedVal(row, 'title');
      const subtitle = this.getMappedVal(row, 'subtitle');
      const cat = this.getMappedVal(row, 'category');
      const cond = this.getMappedVal(row, 'conditionid') || '1000';
      const price = this.getMappedVal(row, 'price');
      const qty = this.getMappedVal(row, 'quantity');
      const brand = this.getMappedVal(row, 'brand');
      const univ = this.getMappedVal(row, 'universal');
      const rawPics = this.getMappedVal(row, 'picurl');
      const pics = rawPics ? rawPics.split('|').map(u => u.trim()).filter(Boolean) : [];

      const isExcelSciNotation = (v: string) => /^\d+(\.\d+)?[eE][+-]\d+$/.test(v);

      if (action === 'end' || action === 'delist') {
        if (!itemId && !sku) {
          errors.push('ItemID or CustomLabel/SKU is required for End/Delist');
        }
        if (itemId && isExcelSciNotation(itemId)) {
          errors.push(`Excel corrupted ItemID (${itemId}) into scientific notation — format column as Text`);
        }
        return { ...row, errors };
      }

      if ((action === 'revise' || action === 'relist') && !itemId) {
        errors.push(`ItemID required for ${action}`);
      }
      if (itemId && isExcelSciNotation(itemId)) {
        errors.push(`Excel corrupted ItemID (${itemId}) into scientific notation — format column as Text`);
      }
      if (!sku) errors.push('Missing CustomLabel/SKU');
      else if (isExcelSciNotation(sku)) errors.push(`Excel corrupted SKU (${sku}) into scientific notation — format column as Text`);
      else if (sku.length > 50) errors.push('SKU exceeds 50 chars');
      else if (/^[=+\-@\t\r]/.test(sku)) errors.push('Formula-injection prefix in SKU');
      else if (seenSkus.has(sku.toLowerCase())) errors.push('Duplicate SKU in batch');
      else seenSkus.add(sku.toLowerCase());

      const mpnVal = this.getMappedVal(row, 'mpn');
      if (mpnVal && isExcelSciNotation(mpnVal)) {
        errors.push(`Excel corrupted MPN (${mpnVal}) into scientific notation`);
      }

      if (!title) errors.push('Missing Title');
      else if (title.length > 80) errors.push(`Title > 80 chars (${title.length})`);

      if (hasSubtitleCol && subtitle.length > 55) errors.push(`Subtitle > 55 chars (${subtitle.length})`);
      if (!cat) errors.push('Missing Category ID');
      if (!VALID_CONDITION_IDS.has(cond)) errors.push(`Invalid ConditionID '${cond}'`);
      if (action === 'add' && hasBrandCol && !brand) errors.push('Missing C:Brand');
      if (hasUnivCol && univ && !['yes', 'no'].includes(univ.toLowerCase())) errors.push('Universal Fitment must be Yes/No');

      const numPrice = Number(price);
      if (!price || Number.isNaN(numPrice) || numPrice <= 0) errors.push('StartPrice must be > 0');

      const numQty = Number(qty);
      if (qty === '' || !Number.isInteger(numQty) || numQty <= 0) errors.push('Quantity must be > 0');

      if (pics.length === 0) {
        errors.push('Min 1 public HTTPS PicURL required');
      } else if (pics.length > 24) {
        errors.push('Max 24 PicURLs allowed');
      } else {
        for (const u of pics) {
          if (/\s/.test(u) || !u.startsWith('https://') || /localhost|127\.0\.0\.1|169\.254\./i.test(u)) {
            errors.push('PicURL must be public HTTPS');
            break;
          }
        }
      }

      return { ...row, errors };
    }));
  }

  private async parseFile(name: string, text: string): Promise<void> {
    const allLines = text.replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n').filter(l => l.trim().length > 0);
    const headerLineIndex = allLines.findIndex(l => !l.trimStart().startsWith('#INFO'));
    if (headerLineIndex < 0 || allLines.length - headerLineIndex < 2) {
      this.toast.show('danger', 'Invalid CSV', 'CSV must include a header row and at least one data row.');
      return;
    }

    this.infoPreamble.set(headerLineIndex > 0 ? allLines[0] : null);
    const lines = allLines.slice(headerLineIndex);
    const rawHeaders = this.splitLine(lines[0]).map(h => h.trim());

    const colDefs: CsvColumnDef[] = rawHeaders.map((header, idx) => {
      const normalized = header.toLowerCase().replace(/^\*/, '');
      return {
        id: `col_${idx}`,
        header: header || `Column_${idx + 1}`,
        normalized,
        included: true,
        isCore: CORE_MATCHERS.some(fn => fn(normalized))
      };
    });

    const relColIdx = colDefs.findIndex(c => c.normalized === 'relationship');
    const relDetIdx = colDefs.findIndex(c => c.normalized === 'relationshipdetails');

    const parsedRows: EditableCsvRow[] = [];
    this.nextRowId = 1;

    for (let i = 1; i < Math.min(lines.length, 2001); i++) {
      const cols = this.splitLine(lines[i]);
      const rel = relColIdx >= 0 && relColIdx < cols.length ? cols[relColIdx].trim() : '';
      const relDet = relDetIdx >= 0 && relDetIdx < cols.length ? cols[relDetIdx].trim() : '';

      if (rel.toLowerCase() === 'compatibility' && parsedRows.length > 0) {
        if (relDet) parsedRows[parsedRows.length - 1].fitmentRows.push(relDet);
        continue;
      }

      const cells: Record<string, string> = {};
      for (let c = 0; c < colDefs.length; c++) {
        cells[colDefs[c].id] = c < cols.length ? cols[c].trim() : '';
      }

      parsedRows.push({
        id: this.nextRowId++,
        rowNumber: headerLineIndex + i + 1,
        cells,
        fitmentRows: [],
        errors: [],
        pushState: 'pending'
      });
    }

    this.currentBatchId.set(null);
    this.fileName.set(name);
    this.columns.set(colDefs);
    this.rows.set(parsedRows);
    this.selectedRowIds.set(new Set());
    this.removedRows.set([]);
    this.batchBanner.set(null);
    this.filter.set('all');
    this.bulkColId = colDefs[0]?.id ?? '';
    this.revalidateAll();
    const savedId = await this.saveBatchToSql(true);
    this.toast.show(
      'info',
      savedId ? 'CSV saved to SQL Server' : 'CSV loaded for editing',
      `${parsedRows.length} product rows · ${colDefs.length} columns ready to edit or push.`
    );
  }

  private csvCell(value: string): string {
    const safe = /^[=+\-@\t\r]/.test(value) ? `'${value}` : value;
    return safe.includes(',') || safe.includes('"') || safe.includes('\n')
      ? `"${safe.replaceAll('"', '""')}"`
      : safe;
  }

  private downloadTextFile(filename: string, content: string): void {
    const blob = new Blob([content], { type: 'text/csv;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    a.click();
    URL.revokeObjectURL(url);
  }

  private splitLine(line: string): string[] {
    const out: string[] = [];
    let cur = '';
    let inQuotes = false;
    for (let i = 0; i < line.length; i++) {
      const c = line[i];
      if (c === '"') {
        if (inQuotes && line[i + 1] === '"') {
          cur += '"';
          i++;
        } else {
          inQuotes = !inQuotes;
        }
      } else if (c === ',' && !inQuotes) {
        out.push(cur);
        cur = '';
      } else {
        cur += c;
      }
    }
    out.push(cur);
    return out;
  }
}
