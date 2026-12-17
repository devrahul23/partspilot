import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { HasUnsavedChanges } from '../../core/guards/unsaved-changes.guard';
import { RelisterApiService } from '../../core/services/relister-api.service';
import { EbayStatusService } from '../../core/services/ebay-status.service';
import { FitmentTemplatesService } from '../../core/services/fitment-templates.service';
import { ToastService } from '../../core/services/toast.service';
import { LightboxService } from '../../core/services/ui-ux.service';
import {
  CreateListingRequest,
  EbayBusinessPoliciesResultDto,
  EbayCategoryAspectDto,
  EbayCategorySuggestionDto,
  EbayConditionOptionDto,
  FitmentEntryDto,
  VinDecodeResultDto
} from '../../core/models/relister.models';

const DEDICATED_ASPECT_NAMES = new Set([
  'brand',
  'manufacturer part number',
  'oe/oem part number',
  'interchange part number',
  'placement on vehicle',
  'universal fitment',
  'manufacturer warranty',
  'california prop 65 warning',
  'hollander interchange',
  'donor vehicle vin',
  'mileage',
  'grade',
  'stock number'
]);

const FALLBACK_CONDITIONS: EbayConditionOptionDto[] = [
  { conditionId: '1000', description: 'New' },
  { conditionId: '1500', description: 'Open Box' },
  { conditionId: '2000', description: 'Manufacturer Refurbished' },
  { conditionId: '2500', description: 'Seller Refurbished / Reman' },
  { conditionId: '3000', description: 'Used' },
  { conditionId: '7000', description: 'For Parts or Not Working' }
];

@Component({
  selector: 'app-add-listing',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  template: `
    <form (ngSubmit)="submit()">
      <div class="page-head">
        <div>
          <h1>Add Used Auto Part</h1>
          <p class="page-head-sub">Create a US eBay Motors Used OEM listing with live eBay category lookup, required specifics, VIN decoder, and fitment picker.</p>
        </div>
        <div style="display: flex; gap: 8px;">
          <a class="btn" routerLink="/listings/active">Cancel</a>
          <button type="submit" class="btn primary" [disabled]="saving() || ebayStatus.isDisconnected()">
            {{ saving() ? 'Creating Listing...' : 'Create Listing' }}
          </button>
        </div>
      </div>

      @if (errorMsg()) {
        <div class="banner danger">{{ errorMsg() }}</div>
      }

      @if (restoredDraft()) {
        <div class="banner info" style="align-items: center; justify-content: space-between; flex-wrap: wrap;">
          <div>
            <strong>Unsaved draft restored</strong> — picked up where you left off in this browser.
          </div>
          <button type="button" class="btn sm" (click)="discardDraft()">Discard Draft</button>
        </div>
      }

      <div class="product-studio-grid">
        <!-- ==================== LEFT MAIN COLUMN ==================== -->
        <div>
          <!-- 1. Product Title & Description -->
          <div class="polaris-card">
            <div class="section-card-head">
              <div>
                <h2>Product details</h2>
                <p>Official eBay 80-character title &amp; 55-character subtitle limits enforced live.</p>
              </div>
              <span class="pill info">EBAY_MOTORS_US</span>
            </div>
            <div class="section-card-body">
              <div class="field">
                <div class="field-head">
                  <label for="title">Listing Title *</label>
                  <span class="char-counter" [class.over]="title.length > 80">{{ title.length }} / 80</span>
                </div>
                <input id="title" [(ngModel)]="title" name="title" placeholder="2019-2021 Mercedes-Benz C300 W205 OEM Alternator 150A Used" required />
              </div>

              <div class="form-grid-2">
                <div class="field">
                  <div class="field-head">
                    <label for="sku">SKU (CustomLabel) *</label>
                    <span class="char-counter" [class.over]="sku.length > 50">{{ sku.length }} / 50</span>
                  </div>
                  <input id="sku" [(ngModel)]="sku" name="sku" placeholder="BNZ-MB-4012" required />
                </div>

                <div class="field">
                  <div class="field-head">
                    <label for="subtitle">Subtitle (optional fee)</label>
                    <span class="char-counter" [class.over]="subtitle.length > 55">{{ subtitle.length }} / 55</span>
                  </div>
                  <input id="subtitle" [(ngModel)]="subtitle" name="subtitle" placeholder="Tested OEM Part Fast Free Shipping" />
                </div>
              </div>

              <div class="field" style="margin-bottom: 0;">
                <label for="desc">Description</label>
                <textarea id="desc" rows="3" [(ngModel)]="description" name="desc" placeholder="Genuine OEM used part removed from donor vehicle. Tested prior to removal. Compare OE part number and photos for exact match..."></textarea>
              </div>
            </div>
          </div>

          <!-- 2. Product Photos (Image URLs) — Prominent Visual Gallery -->
          <div class="polaris-card">
            <div class="section-card-head">
              <div>
                <h2>Product Photos (Image URLs) *</h2>
                <p>Add 1–24 public HTTPS URLs. Drag &amp; drop photos or use &larr;/&rarr; arrows to reposition; #1 is your eBay primary photo.</p>
              </div>
              <div style="display: flex; align-items: center; gap: 8px;">
                <span class="pill" [class.ok]="validImageUrls().length > 0" [class.danger]="validImageUrls().length === 0">
                  {{ validImageUrls().length }} / 24 valid
                </span>
                <button type="button" class="btn sm" (click)="showBulkPaste.set(!showBulkPaste())">
                  {{ showBulkPaste() ? 'Hide Bulk Paste' : 'Bulk Paste URLs' }}
                </button>
              </div>
            </div>
            <div class="section-card-body">
              @if (validImageUrls().length > 0) {
                <div class="photo-grid">
                  @for (img of imageUrls; track $index) {
                    @if (img.trim().length > 0) {
                      <div
                        class="photo-tile draggable"
                        [class.primary]="$index === 0"
                        [class.drag-over]="dragOverImgIndex() === $index"
                        draggable="true"
                        (dragstart)="onImgDragStart($index)"
                        (dragover)="onImgDragOver($event, $index)"
                        (dragleave)="onImgDragLeave($index)"
                        (drop)="onImgDrop($event, $index)"
                        (dragend)="onImgDragEnd()"
                      >
                        @if (!brokenImages().has(img.trim())) {
                          <img
                            [src]="img.trim()"
                            [alt]="'Product photo ' + ($index + 1)"
                            style="cursor: zoom-in;"
                            title="Click to zoom photo"
                            (click)="openGalleryLightbox($index)"
                            (error)="markImageBroken(img.trim())"
                          />
                        } @else {
                          <div style="text-align: center; padding: 8px; color: var(--text-muted); font-size: 11px;">
                            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8">
                              <rect x="3" y="3" width="18" height="18" rx="2" />
                              <circle cx="8.5" cy="8.5" r="1.5" />
                              <path d="m21 15-5-5L5 21" />
                            </svg>
                            <div style="margin-top: 4px;">Preview unavailable</div>
                          </div>
                        }
                        @if ($index === 0) {
                          <span class="photo-badge">Primary</span>
                        }
                        <span class="photo-order-pill tnum">#{{ $index + 1 }}</span>
                        <div class="photo-actions">
                          <div style="display: flex; gap: 3px;">
                            <button type="button" class="photo-action-btn" title="Move left" [disabled]="$index === 0" (click)="moveImage($index, -1)">&larr;</button>
                            <button type="button" class="photo-action-btn" title="Move right" [disabled]="$index === imageUrls.length - 1" (click)="moveImage($index, 1)">&rarr;</button>
                          </div>
                          <button type="button" class="photo-action-btn del" title="Remove photo" (click)="removeImageRow($index)">&times;</button>
                        </div>
                      </div>
                    }
                  }
                </div>
              }

              <div class="url-input-row" style="margin-bottom: 12px;">
                <input
                  type="url"
                  [(ngModel)]="newImageUrl"
                  name="newImageUrl"
                  placeholder="Paste public HTTPS image URL (https://cdn.example.com/part.jpg) and click Add"
                  (keydown.enter)="$event.preventDefault(); appendImageUrl()"
                />
                <button type="button" class="btn sm primary" (click)="appendImageUrl()" [disabled]="imageUrls.length >= 24">
                  + Add URL
                </button>
              </div>

              @if (showBulkPaste()) {
                <div style="padding: 12px; border-radius: 9px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline); margin-bottom: 12px;">
                  <div class="field" style="margin-bottom: 8px;">
                    <label>Paste multiple URLs (separated by newline or pipe <span class="code-chip">|</span> like eBay PicURL)</label>
                    <textarea rows="3" [(ngModel)]="bulkPasteText" name="bulkPasteText" placeholder="https://cdn.example.com/photo-1.jpg|https://cdn.example.com/photo-2.jpg"></textarea>
                  </div>
                  <div style="display: flex; justify-content: flex-end; gap: 8px;">
                    <button type="button" class="btn sm" (click)="showBulkPaste.set(false)">Cancel</button>
                    <button type="button" class="btn sm primary" (click)="applyBulkPaste()">Import URLs</button>
                  </div>
                </div>
              }

              @for (img of imageUrls; track $index) {
                <div class="url-input-row">
                  <span class="pill neutral tnum" style="min-width: 28px; justify-content: center;">{{ $index + 1 }}</span>
                  <input
                    [class.invalid]="img.trim().length > 0 && !isHttpsUrl(img)"
                    [(ngModel)]="imageUrls[$index]"
                    [name]="'img_' + $index"
                    placeholder="https://cdn.example.com/parts/photo.jpg"
                    (ngModelChange)="clearBroken($event)"
                  />
                  @if (img.trim().length > 0 && !isHttpsUrl(img)) {
                    <span class="pill danger">HTTPS only</span>
                  } @else if (img.trim().length > 0) {
                    <span class="pill ok">OK</span>
                  }
                  <button type="button" class="btn sm" title="Move up" [disabled]="$index === 0" (click)="moveImage($index, -1)">&uarr;</button>
                  <button type="button" class="btn sm" title="Move down" [disabled]="$index === imageUrls.length - 1" (click)="moveImage($index, 1)">&darr;</button>
                  @if ($index > 0) {
                    <button type="button" class="btn sm" title="Set as primary photo" (click)="makePrimary($index)">Primary</button>
                  }
                  <button type="button" class="btn sm" (click)="removeImageRow($index)">&times;</button>
                </div>
              } @empty {
                <div class="banner warn" style="margin-bottom: 0;">
                  Add at least one public HTTPS image URL above to publish on eBay Motors.
                </div>
              }
            </div>
          </div>

          <!-- 3. Auto-Parts Item Specifics & Donor Vehicle (C:) + VIN Decoder -->
          <div class="polaris-card">
            <div class="section-card-head">
              <div>
                <h2>Used OEM specifics &amp; donor vehicle</h2>
                <p>Maps directly to eBay <span class="code-chip">C:</span> columns &amp; dismantler fields. Paste a 17-char VIN to auto-fill donor vehicle details.</p>
              </div>
              <span class="pill warn">Used OEM</span>
            </div>
            <div class="section-card-body">
              <!-- 1-Click Donor VIN Decoder Bar -->
              <div style="padding: 12px; border-radius: 9px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline); margin-bottom: 14px;">
                <div class="field-head" style="margin-bottom: 6px;">
                  <label for="donorVin" style="font-weight: 700;">C:Donor Vehicle VIN (17-char) — Instant NHTSA Decoder</label>
                  <span class="char-counter tnum">{{ donorVin.trim().length }} / 17</span>
                </div>
                <div style="display: flex; gap: 8px; align-items: center;">
                  <input
                    id="donorVin"
                    [(ngModel)]="donorVin"
                    name="donorVin"
                    placeholder="e.g. WDDWF8DB5KR491820 or 1HGCV1F30JA104921"
                    maxlength="17"
                    style="font-family: var(--font-mono); text-transform: uppercase;"
                    (keydown.enter)="$event.preventDefault(); decodeDonorVin()"
                  />
                  <button
                    type="button"
                    class="btn sm primary"
                    style="white-space: nowrap;"
                    [disabled]="decodingVin() || donorVin.trim().length !== 17"
                    (click)="decodeDonorVin()"
                  >
                    {{ decodingVin() ? 'Decoding...' : 'Decode VIN' }}
                  </button>
                </div>
                @if (vinError()) {
                  <div style="color: var(--danger); font-size: 12px; margin-top: 6px;">{{ vinError() }}</div>
                }
                @if (decodedVin(); as dv) {
                  <div style="display: flex; align-items: center; justify-content: space-between; gap: 10px; flex-wrap: wrap; margin-top: 8px; padding: 8px 10px; border-radius: 7px; background: var(--bg-surface); border: 1px solid var(--success);">
                    <div>
                      <span class="pill ok" style="margin-right: 6px;">Decoded</span>
                      <strong style="font-size: 13px;">{{ dv.summary }}</strong>
                      @if (dv.bodyClass || dv.driveType) {
                        <div class="muted" style="font-size: 11.5px; margin-top: 2px;">
                          {{ dv.bodyClass }}{{ dv.bodyClass && dv.driveType ? ' · ' : '' }}{{ dv.driveType }}
                        </div>
                      }
                    </div>
                    <button type="button" class="btn sm accent" (click)="applyDecodedVin(dv)">
                      + Apply Brand &amp; Add to Fitment
                    </button>
                  </div>
                }
              </div>

              <div class="form-grid-2">
                <div class="field">
                  <label for="brand">C:Brand (OEM Make) *</label>
                  <input id="brand" [(ngModel)]="brand" name="brand" placeholder="Mercedes-Benz, BMW, Honda, Toyota, Ford" required />
                </div>
                <div class="field">
                  <label for="oem">C:OE/OEM Part Number</label>
                  <input id="oem" [(ngModel)]="oemPartNumber" name="oem" placeholder="A0009067703" />
                </div>
                <div class="field">
                  <label for="mpn">C:Manufacturer Part Number (MPN)</label>
                  <input id="mpn" [(ngModel)]="manufacturerPartNumber" name="mpn" placeholder="0125711103" />
                </div>
                <div class="field">
                  <label for="hollander">C:Hollander Interchange #</label>
                  <input id="hollander" [(ngModel)]="hollanderInterchange" name="hollander" placeholder="601-10421" />
                </div>
                <div class="field">
                  <label for="interchange">C:Interchange Part Number</label>
                  <input id="interchange" [(ngModel)]="interchangePartNumber" name="interchange" placeholder="601-10421, A0009067703" />
                </div>
                <div class="field">
                  <label for="stockNo">C:Stock Number / Yard ID</label>
                  <input id="stockNo" [(ngModel)]="stockNumber" name="stockNo" placeholder="BNZ-240918" />
                </div>
                <div class="field">
                  <label for="mileage">C:Donor Vehicle Mileage</label>
                  <input id="mileage" [(ngModel)]="mileage" name="mileage" placeholder="54,210 miles" />
                </div>
                <div class="field">
                  <label for="grade">C:Part Quality Grade (ARA)</label>
                  <select id="grade" [(ngModel)]="partGrade" name="grade">
                    <option value="A">Grade A — Excellent Used OEM</option>
                    <option value="B">Grade B — Good Used (Normal Wear)</option>
                    <option value="C">Grade C — Fair / Cosmetic Blemish</option>
                  </select>
                </div>
                <div class="field">
                  <label for="placement">C:Placement on Vehicle</label>
                  <input id="placement" [(ngModel)]="placementOnVehicle" name="placement" placeholder="Front, Rear, Left, Right, Engine Bay" />
                </div>
                <div class="field">
                  <label for="warranty">C:Manufacturer / Seller Warranty</label>
                  <input id="warranty" [(ngModel)]="warranty" name="warranty" placeholder="60 Days" />
                </div>
                <div class="field">
                  <label for="univ">C:Universal Fitment</label>
                  <select id="univ" [(ngModel)]="universalFitment" name="univ">
                    <option [ngValue]="false">No (Vehicle Specific OEM)</option>
                    <option [ngValue]="true">Yes (Universal)</option>
                  </select>
                </div>
                <div class="field">
                  <label for="prop65">C:California Prop 65 Warning</label>
                  <input id="prop65" [(ngModel)]="prop65Warning" name="prop65" />
                </div>
              </div>

              <!-- Dynamic eBay Required & Recommended Category Item Specifics -->
              @if (loadingCategoryMeta()) {
                <div class="muted" style="font-size: 12px; margin-top: 8px;">Loading required eBay item specifics for Category {{ categoryId }}...</div>
              } @else if (dynamicCategoryAspects().length > 0) {
                <div style="margin-top: 14px; padding-top: 14px; border-top: 1px solid var(--border-hairline);">
                  <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px;">
                    <div>
                      <strong style="font-size: 13px;">Category {{ categoryId }} eBay Specifics</strong>
                      <div class="muted" style="font-size: 11.5px;">Auto-loaded from eBay Taxonomy API. Fill any required fields to avoid eBay rejections.</div>
                    </div>
                    <span class="pill info">{{ requiredAspectCount() }} required</span>
                  </div>
                  <div class="form-grid-2">
                    @for (asp of dynamicCategoryAspects(); track asp.name) {
                      <div class="field">
                        <div class="field-head">
                          <label [attr.for]="'asp_' + $index">
                            C:{{ asp.name }}
                            @if (asp.required) {
                              <span style="color: var(--danger); font-weight: 700;"> *</span>
                            }
                          </label>
                          @if (asp.required) {
                            <span class="pill danger" style="font-size: 10px; padding: 0 6px;">Required</span>
                          } @else {
                            <span class="pill neutral" style="font-size: 10px; padding: 0 6px;">Recommended</span>
                          }
                        </div>
                        <input
                          [id]="'asp_' + $index"
                          [attr.list]="asp.sampleValues.length > 0 ? 'dl_asp_' + $index : null"
                          [ngModel]="extraAspectValues[asp.name] || ''"
                          (ngModelChange)="extraAspectValues[asp.name] = $event"
                          [name]="'extraAsp_' + $index"
                          [placeholder]="asp.sampleValues.length > 0 ? 'e.g. ' + asp.sampleValues.slice(0, 3).join(', ') : 'Enter ' + asp.name"
                        />
                        @if (asp.sampleValues.length > 0) {
                          <datalist [id]="'dl_asp_' + $index">
                            @for (sv of asp.sampleValues; track sv) {
                              <option [value]="sv"></option>
                            }
                          </datalist>
                        }
                      </div>
                    }
                  </div>
                </div>
              }
            </div>
          </div>

          <!-- 4. Vehicle Fitment (Compatibility) + Cascading Picker + Templates -->
          <div class="polaris-card">
            <div class="section-card-head">
              <div>
                <h2>Vehicle compatibility (Fitment)</h2>
                <p>Pick verified US Motors Year / Make / Model / Trim / Engine values from eBay or apply a saved donor car template.</p>
              </div>
              <div style="display: flex; gap: 6px; flex-wrap: wrap;">
                @if (fitments.length > 0) {
                  <button type="button" class="btn sm" (click)="saveCurrentFitmentTemplate()">Save Template</button>
                }
                <button type="button" class="btn sm" (click)="addFitmentRow()">+ Blank Row</button>
              </div>
            </div>
            <div class="section-card-body">
              <!-- Reusable Donor Fitment Templates Bar -->
              @if (fitmentTemplates.templates().length > 0) {
                <div style="display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin-bottom: 12px; padding: 8px 10px; border-radius: 8px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline);">
                  <span class="muted" style="font-size: 11.5px; font-weight: 600;">Donor Templates:</span>
                  @for (tpl of fitmentTemplates.templates(); track tpl.id) {
                    <span style="display: inline-flex; align-items: center; gap: 4px;">
                      <button type="button" class="btn sm" (click)="applyFitmentTemplate(tpl.id)">
                        {{ tpl.name }} ({{ tpl.vehicles.length }})
                      </button>
                      <button type="button" class="btn sm" title="Delete template" style="padding: 2px 6px;" (click)="fitmentTemplates.deleteTemplate(tpl.id)">&times;</button>
                    </span>
                  }
                </div>
              }

              <!-- Smart Cascading eBay Fitment Picker -->
              <div style="padding: 12px; border-radius: 9px; background: var(--bg-surface-subdued); border: 1px solid var(--border-hairline); margin-bottom: 14px;">
                <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 8px;">
                  <strong style="font-size: 12.5px;">Smart eBay Fitment Picker (Cat {{ categoryId }})</strong>
                  <span class="muted" style="font-size: 11px;">
                    {{ loadingFitment() ? 'Loading eBay values...' : 'Cached 7d via Taxonomy API' }}
                  </span>
                </div>
                <div class="form-grid-3" style="margin-bottom: 8px;">
                  <div class="field" style="margin-bottom: 0;">
                    <label>Year</label>
                    <input
                      list="dl_fit_year"
                      [(ngModel)]="pickerYear"
                      name="pickerYear"
                      placeholder="2020"
                      (ngModelChange)="onPickerYearChange()"
                    />
                    <datalist id="dl_fit_year">
                      @for (y of fitmentYears(); track y) {
                        <option [value]="y"></option>
                      }
                    </datalist>
                  </div>
                  <div class="field" style="margin-bottom: 0;">
                    <label>Make</label>
                    <input
                      list="dl_fit_make"
                      [(ngModel)]="pickerMake"
                      name="pickerMake"
                      placeholder="BMW"
                      (focus)="ensureFitmentMakesLoaded()"
                      (ngModelChange)="onPickerMakeChange()"
                    />
                    <datalist id="dl_fit_make">
                      @for (mk of fitmentMakes(); track mk) {
                        <option [value]="mk"></option>
                      }
                    </datalist>
                  </div>
                  <div class="field" style="margin-bottom: 0;">
                    <label>Model</label>
                    <input
                      list="dl_fit_model"
                      [(ngModel)]="pickerModel"
                      name="pickerModel"
                      placeholder="330i"
                      (ngModelChange)="onPickerModelChange()"
                    />
                    <datalist id="dl_fit_model">
                      @for (md of fitmentModels(); track md) {
                        <option [value]="md"></option>
                      }
                    </datalist>
                  </div>
                </div>
                <div class="form-grid-3">
                  <div class="field" style="margin-bottom: 0;">
                    <label>Trim</label>
                    <input list="dl_fit_trim" [(ngModel)]="pickerTrim" name="pickerTrim" placeholder="Base Sedan 4-Door" />
                    <datalist id="dl_fit_trim">
                      @for (tr of fitmentTrims(); track tr) {
                        <option [value]="tr"></option>
                      }
                    </datalist>
                  </div>
                  <div class="field" style="margin-bottom: 0;">
                    <label>Engine</label>
                    <input list="dl_fit_engine" [(ngModel)]="pickerEngine" name="pickerEngine" placeholder="2.0L 1998CC l4 Turbo" />
                    <datalist id="dl_fit_engine">
                      @for (en of fitmentEngines(); track en) {
                        <option [value]="en"></option>
                      }
                    </datalist>
                  </div>
                  <div style="display: flex; align-items: flex-end;">
                    <button
                      type="button"
                      class="btn sm primary"
                      style="width: 100%;"
                      [disabled]="!pickerYear.trim() || !pickerMake.trim() || !pickerModel.trim()"
                      (click)="addPickedVehicle()"
                    >
                      + Add Picked Vehicle
                    </button>
                  </div>
                </div>
              </div>

              @for (f of fitments; track $index) {
                <div style="padding: 12px; border: 1px solid var(--border-hairline); border-radius: 9px; margin-bottom: 10px; background: var(--bg-surface-subdued);">
                  <div class="form-grid-3">
                    <div class="field">
                      <label>Year</label>
                      <input [(ngModel)]="f.year" [name]="'fy_' + $index" placeholder="2020" />
                    </div>
                    <div class="field">
                      <label>Make</label>
                      <input [(ngModel)]="f.make" [name]="'fma_' + $index" placeholder="Honda" />
                    </div>
                    <div class="field">
                      <label>Model</label>
                      <input [(ngModel)]="f.model" [name]="'fmo_' + $index" placeholder="Accord" />
                    </div>
                  </div>
                  <div class="form-grid-3">
                    <div class="field" style="margin-bottom: 0;">
                      <label>Trim</label>
                      <input [(ngModel)]="f.trim" [name]="'ft_' + $index" placeholder="EX Sedan 4-Door" />
                    </div>
                    <div class="field" style="margin-bottom: 0;">
                      <label>Engine</label>
                      <input [(ngModel)]="f.engine" [name]="'fe_' + $index" placeholder="1.5L l4 Turbo" />
                    </div>
                    <div style="display: flex; align-items: flex-end;">
                      <button type="button" class="btn sm" style="width: 100%;" (click)="removeFitmentRow($index)">Remove Vehicle</button>
                    </div>
                  </div>
                </div>
              } @empty {
                <div class="muted" style="font-size: 12.5px;">
                  No compatible vehicles added yet. Decode a donor VIN or use the Smart Fitment Picker above.
                </div>
              }
            </div>
          </div>
        </div>

        <!-- ==================== RIGHT STICKY RAIL ==================== -->
        <aside class="studio-rail">
          <!-- Live eBay Listing Preview Card -->
          <div class="ebay-preview-card">
            <div class="ebay-preview-media">
              @if (primaryPreviewUrl(); as imgUrl) {
                @if (!brokenImages().has(imgUrl)) {
                  <img [src]="imgUrl" alt="Primary listing preview" (error)="markImageBroken(imgUrl)" />
                } @else {
                  <div class="muted" style="text-align: center; font-size: 12px;">Primary image URL preview unavailable</div>
                }
              } @else {
                <div class="muted" style="text-align: center; font-size: 12px;">
                  Add a public HTTPS image URL to preview
                </div>
              }
              <span class="photo-badge" style="top: 10px; left: 10px;">Live eBay Preview</span>
            </div>
            <div class="ebay-preview-body">
              <div class="ebay-preview-title">{{ title || 'Your auto-parts listing title will appear here' }}</div>
              @if (subtitle) {
                <div class="muted" style="font-size: 11.5px; margin-top: 2px;">{{ subtitle }}</div>
              }
              <div class="ebay-preview-price tnum">{{ price | currency:'USD' }}</div>
              <div style="display: flex; gap: 6px; flex-wrap: wrap; margin-top: 8px;">
                <span class="pill neutral">{{ conditionLabel() }}</span>
                <span class="pill neutral tnum">Qty {{ quantity }}</span>
                @if (validImageUrls().length > 0) {
                  <span class="pill ok tnum">{{ validImageUrls().length }} photo(s)</span>
                }
                @if (fitments.length > 0) {
                  <span class="pill info tnum">{{ fitments.length }} vehicle(s)</span>
                }
              </div>
            </div>
          </div>

          <!-- Pricing & Stock -->
          <div class="polaris-card" style="margin-bottom: 0;">
            <div class="section-card-head">
              <h2>Pricing &amp; Inventory</h2>
            </div>
            <div class="section-card-body">
              <div class="form-grid-2">
                <div class="field">
                  <label for="price">Price (USD) *</label>
                  <input id="price" type="number" step="0.01" min="0.01" [(ngModel)]="price" name="price" required />
                </div>
                <div class="field">
                  <label for="qty">Quantity *</label>
                  <input id="qty" type="number" min="1" [(ngModel)]="quantity" name="qty" required />
                </div>
              </div>
              <div class="field" style="margin-bottom: 0;">
                <label for="dispatch">Handling Time</label>
                <select id="dispatch" [(ngModel)]="dispatchTimeMax" name="dispatch">
                  <option [ngValue]="0">0 — Same Business Day</option>
                  <option [ngValue]="1">1 Business Day</option>
                  <option [ngValue]="2">2 Business Days</option>
                  <option [ngValue]="3">3 Business Days</option>
                  <option [ngValue]="5">5 Business Days</option>
                </select>
              </div>
            </div>
          </div>

          <!-- Smart Category Search & Valid Category Conditions -->
          <div class="polaris-card" style="margin-bottom: 0;">
            <div class="section-card-head">
              <h2>Category &amp; Condition</h2>
              @if (conditionsVerified()) {
                <span class="pill ok" style="font-size: 10.5px;">eBay Verified</span>
              }
            </div>
            <div class="section-card-body">
              <div class="field">
                <label for="catSearch">Search eBay Motors Categories (Tree 100)</label>
                <div style="display: flex; gap: 6px;">
                  <input
                    id="catSearch"
                    [(ngModel)]="categorySearchQuery"
                    name="categorySearchQuery"
                    placeholder="e.g. alternator, headlight, mirror..."
                    (keydown.enter)="$event.preventDefault(); searchCategories()"
                  />
                  <button type="button" class="btn sm primary" [disabled]="searchingCategories()" (click)="searchCategories()">
                    {{ searchingCategories() ? '...' : 'Find' }}
                  </button>
                </div>
              </div>

              @if (categorySuggestions().length > 0) {
                <div style="max-height: 170px; overflow-y: auto; border: 1px solid var(--border-hairline); border-radius: 8px; margin-bottom: 12px; background: var(--bg-surface-subdued);">
                  @for (s of categorySuggestions(); track s.categoryId) {
                    <button
                      type="button"
                      style="display: block; width: 100%; text-align: left; padding: 7px 10px; border: 0; border-bottom: 1px solid var(--border-hairline); background: transparent; cursor: pointer; color: var(--text-primary);"
                      (click)="selectCategorySuggestion(s)"
                    >
                      <div style="font-size: 12.5px; font-weight: 600;">
                        <span class="code-chip">{{ s.categoryId }}</span> {{ s.categoryName }}
                      </div>
                      @if (s.ancestorPath) {
                        <div class="muted" style="font-size: 10.5px; margin-top: 2px;">{{ s.ancestorPath }}</div>
                      }
                    </button>
                  }
                </div>
              }

              <div class="field">
                <label for="categoryPreset">Quick Common Motors Categories</label>
                <select id="categoryPreset" [(ngModel)]="categoryId" name="categoryPreset" (ngModelChange)="onCategoryChanged($event)">
                  <option value="177697">177697 — Alternators &amp; Generators</option>
                  <option value="33710">33710 — Headlight Assemblies</option>
                  <option value="57357">57357 — Brake Pads</option>
                  <option value="33596">33596 — ECUs &amp; Engine Computers</option>
                  <option value="33649">33649 — Side View Mirrors</option>
                  <option value="33543">33543 — A/C Compressors &amp; Clutches</option>
                  <option value="33727">33727 — Automatic Transmissions</option>
                </select>
              </div>
              <div class="field">
                <label for="catCustom">Selected Leaf Category ID *</label>
                <div style="display: flex; gap: 6px;">
                  <input id="catCustom" [(ngModel)]="categoryId" name="catCustom" placeholder="177697" required (blur)="onCategoryChanged(categoryId)" />
                  <button type="button" class="btn sm" (click)="onCategoryChanged(categoryId)" title="Load valid conditions & required specifics">Load Rules</button>
                </div>
                @if (selectedCategoryName()) {
                  <div class="muted" style="font-size: 11px; margin-top: 3px;">{{ selectedCategoryName() }}</div>
                }
              </div>
              <div class="field" [style.margin-bottom.px]="conditionId === '1000' ? 0 : 12">
                <label for="conditionId">Condition *</label>
                <select id="conditionId" [(ngModel)]="conditionId" name="conditionId">
                  @for (c of allowedConditions(); track c.conditionId) {
                    <option [value]="c.conditionId">{{ c.conditionId }} — {{ c.description }}</option>
                  }
                </select>
              </div>
              @if (conditionId !== '1000') {
                <div class="field" style="margin-bottom: 0;">
                  <label for="condDesc">Condition Description (Required for Used Parts)</label>
                  <textarea id="condDesc" rows="2" [(ngModel)]="conditionDescription" name="condDesc" placeholder="Tested OEM used part removed from donor vehicle. Normal wear consistent with mileage; see photos."></textarea>
                </div>
              }
            </div>
          </div>

          <!-- Package & Live eBay Business Policies -->
          <div class="polaris-card" style="margin-bottom: 0;">
            <div class="section-card-head">
              <h2>Shipping &amp; Policies</h2>
              @if (policiesLoaded()) {
                <span class="pill ok" style="font-size: 10.5px;">Live eBay</span>
              }
            </div>
            <div class="section-card-body">
              <div class="form-grid-2">
                <div class="field">
                  <label for="weight">Weight (lbs)</label>
                  <input id="weight" type="number" step="0.1" [(ngModel)]="weightLbs" name="weight" />
                </div>
                <div class="field">
                  <label for="len">L &times; W &times; D (in)</label>
                  <div style="display: grid; grid-template-columns: repeat(3, 1fr); gap: 4px;">
                    <input id="len" type="number" [(ngModel)]="packageLengthIn" name="len" placeholder="L" />
                    <input type="number" [(ngModel)]="packageWidthIn" name="wid" placeholder="W" />
                    <input type="number" [(ngModel)]="packageDepthIn" name="dep" placeholder="D" />
                  </div>
                </div>
              </div>

              <div class="field">
                <label for="shipPol">Shipping Policy</label>
                @if (policies()?.fulfillmentPolicies?.length) {
                  <select id="shipPol" [(ngModel)]="shippingProfileName" name="shipPol">
                    @for (p of policies()!.fulfillmentPolicies; track p.policyId) {
                      <option [value]="p.name">{{ p.name }}</option>
                    }
                  </select>
                } @else {
                  <input id="shipPol" [(ngModel)]="shippingProfileName" name="shipPol" />
                }
              </div>

              <div class="field">
                <label for="retPol">Return Policy</label>
                @if (policies()?.returnPolicies?.length) {
                  <select id="retPol" [(ngModel)]="returnProfileName" name="retPol">
                    @for (p of policies()!.returnPolicies; track p.policyId) {
                      <option [value]="p.name">{{ p.name }}</option>
                    }
                  </select>
                } @else {
                  <input id="retPol" [(ngModel)]="returnProfileName" name="retPol" />
                }
              </div>

              <div class="field" style="margin-bottom: 0;">
                <label for="payPol">Payment Policy</label>
                @if (policies()?.paymentPolicies?.length) {
                  <select id="payPol" [(ngModel)]="paymentProfileName" name="payPol">
                    @for (p of policies()!.paymentPolicies; track p.policyId) {
                      <option [value]="p.name">{{ p.name }}</option>
                    }
                  </select>
                } @else {
                  <input id="payPol" [(ngModel)]="paymentProfileName" name="payPol" />
                }
              </div>
            </div>
          </div>
        </aside>
      </div>

      <div class="sticky-form-bar" style="margin-top: 12px;">
        <span class="muted" style="font-size: 12.5px;">
          Validated against eBay Motors rules (80-char title, public HTTPS images, verified ConditionID &amp; required specifics) before saving.
        </span>
        <div style="display: flex; gap: 8px;">
          <a class="btn" routerLink="/listings/active">Cancel</a>
          <button type="submit" class="btn primary" [disabled]="saving() || ebayStatus.isDisconnected()">
            {{ saving() ? 'Creating...' : 'Create Listing' }}
          </button>
        </div>
      </div>
    </form>
  `
})
export class AddListingComponent implements OnInit, OnDestroy, HasUnsavedChanges {
  private static readonly DraftStorageKey = 'ebay_mgr_add_listing_draft_v1';
  private readonly api = inject(RelisterApiService);
  readonly ebayStatus = inject(EbayStatusService);
  readonly fitmentTemplates = inject(FitmentTemplatesService);
  private readonly router = inject(Router);
  private readonly toast = inject(ToastService);
  private readonly lightbox = inject(LightboxService);
  private draftTimer: ReturnType<typeof setInterval> | null = null;
  private submittedSuccessfully = false;
  restoredDraft = signal(false);

  sku = '';
  title = '';
  subtitle = '';
  categoryId = '177697';
  conditionId = '3000';
  conditionDescription = 'Tested OEM used part removed from donor vehicle. Normal wear consistent with age and mileage. Please verify part number and inspect all photos.';
  price = 149.99;
  quantity = 1;
  description = '';
  brand = '';
  manufacturerPartNumber = '';
  oemPartNumber = '';
  interchangePartNumber = '';
  hollanderInterchange = '';
  donorVin = '';
  mileage = '';
  partGrade = 'A';
  stockNumber = '';
  placementOnVehicle = 'Front';
  universalFitment = false;
  warranty = '60 Days';
  prop65Warning = 'Warning: Cancer and Reproductive Harm - www.P65Warnings.ca.gov';
  extraAspectValues: Record<string, string> = {};

  imageUrls: string[] = [];
  newImageUrl = '';
  bulkPasteText = '';
  showBulkPaste = signal(false);
  brokenImages = signal<Set<string>>(new Set());
  draggedImgIndex = signal<number | null>(null);
  dragOverImgIndex = signal<number | null>(null);

  weightLbs: number | undefined = 4.5;
  packageLengthIn: number | undefined = 10;
  packageWidthIn: number | undefined = 7;
  packageDepthIn: number | undefined = 4;
  dispatchTimeMax = 1;
  shippingProfileName = 'Standard US Ground';
  returnProfileName = '30 Day Free Returns';
  paymentProfileName = 'Immediate Pay';
  fitments: FitmentEntryDto[] = [];

  // Smart eBay Category / Aspects / Conditions / Policies state
  categorySearchQuery = '';
  searchingCategories = signal(false);
  categorySuggestions = signal<EbayCategorySuggestionDto[]>([]);
  selectedCategoryName = signal<string | null>(null);
  loadingCategoryMeta = signal(false);
  allowedConditions = signal<EbayConditionOptionDto[]>(FALLBACK_CONDITIONS);
  conditionsVerified = signal(false);
  rawCategoryAspects = signal<EbayCategoryAspectDto[]>([]);
  policies = signal<EbayBusinessPoliciesResultDto | null>(null);
  policiesLoaded = signal(false);

  // VIN Decoder state
  decodingVin = signal(false);
  decodedVin = signal<VinDecodeResultDto | null>(null);
  vinError = signal<string | null>(null);

  // Smart Fitment Picker state
  loadingFitment = signal(false);
  pickerYear = '';
  pickerMake = '';
  pickerModel = '';
  pickerTrim = '';
  pickerEngine = '';
  fitmentYears = signal<string[]>(this.buildDefaultYears());
  fitmentMakes = signal<string[]>([]);
  fitmentModels = signal<string[]>([]);
  fitmentTrims = signal<string[]>([]);
  fitmentEngines = signal<string[]>([]);

  readonly dynamicCategoryAspects = computed(() =>
    this.rawCategoryAspects()
      .filter(a => !DEDICATED_ASPECT_NAMES.has(a.name.trim().toLowerCase()))
      .slice(0, 14)
  );

  readonly requiredAspectCount = computed(() =>
    this.dynamicCategoryAspects().filter(a => a.required).length
  );

  saving = signal(false);
  errorMsg = signal<string | null>(null);

  async ngOnInit(): Promise<void> {
    this.restoreDraftIfAvailable();
    this.draftTimer = setInterval(() => this.persistDraft(), 3000);
    await Promise.all([
      this.loadBusinessPolicies(),
      this.onCategoryChanged(this.categoryId)
    ]);
  }

  ngOnDestroy(): void {
    if (this.draftTimer) {
      clearInterval(this.draftTimer);
      this.draftTimer = null;
    }
    if (!this.submittedSuccessfully) {
      this.persistDraft();
    }
  }

  hasUnsavedChanges(): boolean {
    if (this.submittedSuccessfully) return false;
    return !!(
      this.title.trim()
      || this.sku.trim()
      || this.brand.trim()
      || this.description.trim()
      || this.imageUrls.some(u => u.trim())
      || this.fitments.length > 0
    );
  }

  openGalleryLightbox(index: number): void {
    const cleaned = this.imageUrls.map(u => u.trim()).filter(Boolean);
    if (cleaned.length > 0) {
      this.lightbox.open(cleaned, index, this.title.trim() || this.sku.trim() || 'Product Photo');
    }
  }

  discardDraft(): void {
    this.clearDraft();
    this.restoredDraft.set(false);
    this.sku = '';
    this.title = '';
    this.subtitle = '';
    this.description = '';
    this.brand = '';
    this.manufacturerPartNumber = '';
    this.oemPartNumber = '';
    this.interchangePartNumber = '';
    this.hollanderInterchange = '';
    this.donorVin = '';
    this.mileage = '';
    this.stockNumber = '';
    this.imageUrls = [];
    this.fitments = [];
    this.toast.show('info', 'Draft cleared', 'Started a fresh product form.');
  }

  private persistDraft(): void {
    if (!this.hasUnsavedChanges()) return;
    try {
      localStorage.setItem(AddListingComponent.DraftStorageKey, JSON.stringify({
        sku: this.sku,
        title: this.title,
        subtitle: this.subtitle,
        categoryId: this.categoryId,
        conditionId: this.conditionId,
        conditionDescription: this.conditionDescription,
        price: this.price,
        quantity: this.quantity,
        description: this.description,
        brand: this.brand,
        manufacturerPartNumber: this.manufacturerPartNumber,
        oemPartNumber: this.oemPartNumber,
        interchangePartNumber: this.interchangePartNumber,
        hollanderInterchange: this.hollanderInterchange,
        donorVin: this.donorVin,
        mileage: this.mileage,
        partGrade: this.partGrade,
        stockNumber: this.stockNumber,
        imageUrls: this.imageUrls,
        fitments: this.fitments
      }));
    } catch {
      // ignore storage quota errors
    }
  }

  private restoreDraftIfAvailable(): void {
    try {
      const raw = localStorage.getItem(AddListingComponent.DraftStorageKey);
      if (!raw) return;
      const d = JSON.parse(raw) as Partial<AddListingComponent>;
      if (d.title || d.sku || d.brand || (d.imageUrls && d.imageUrls.length > 0)) {
        this.sku = d.sku ?? this.sku;
        this.title = d.title ?? this.title;
        this.subtitle = d.subtitle ?? this.subtitle;
        this.categoryId = d.categoryId ?? this.categoryId;
        this.conditionId = d.conditionId ?? this.conditionId;
        this.conditionDescription = d.conditionDescription ?? this.conditionDescription;
        this.price = typeof d.price === 'number' ? d.price : this.price;
        this.quantity = typeof d.quantity === 'number' ? d.quantity : this.quantity;
        this.description = d.description ?? this.description;
        this.brand = d.brand ?? this.brand;
        this.manufacturerPartNumber = d.manufacturerPartNumber ?? this.manufacturerPartNumber;
        this.oemPartNumber = d.oemPartNumber ?? this.oemPartNumber;
        this.interchangePartNumber = d.interchangePartNumber ?? this.interchangePartNumber;
        this.hollanderInterchange = d.hollanderInterchange ?? this.hollanderInterchange;
        this.donorVin = d.donorVin ?? this.donorVin;
        this.mileage = d.mileage ?? this.mileage;
        this.partGrade = d.partGrade ?? this.partGrade;
        this.stockNumber = d.stockNumber ?? this.stockNumber;
        if (Array.isArray(d.imageUrls)) this.imageUrls = d.imageUrls;
        if (Array.isArray(d.fitments)) this.fitments = d.fitments;
        this.restoredDraft.set(true);
      }
    } catch {
      // ignore corrupt draft
    }
  }

  private clearDraft(): void {
    try {
      localStorage.removeItem(AddListingComponent.DraftStorageKey);
    } catch {
      // ignore
    }
  }

  private buildDefaultYears(): string[] {
    const years: string[] = [];
    const current = new Date().getFullYear() + 1;
    for (let y = current; y >= 1985; y--) years.push(String(y));
    return years;
  }

  async loadBusinessPolicies(): Promise<void> {
    try {
      const res = await firstValueFrom(this.api.getBusinessPolicies('EBAY_US'));
      this.policies.set(res);
      this.policiesLoaded.set(true);
      if (res.fulfillmentPolicies.length > 0 && !res.fulfillmentPolicies.some(p => p.name === this.shippingProfileName)) {
        this.shippingProfileName = res.fulfillmentPolicies[0].name;
      }
      if (res.returnPolicies.length > 0 && !res.returnPolicies.some(p => p.name === this.returnProfileName)) {
        this.returnProfileName = res.returnPolicies[0].name;
      }
      if (res.paymentPolicies.length > 0 && !res.paymentPolicies.some(p => p.name === this.paymentProfileName)) {
        this.paymentProfileName = res.paymentPolicies[0].name;
      }
    } catch {
      this.policiesLoaded.set(false);
    }
  }

  async searchCategories(): Promise<void> {
    const q = this.categorySearchQuery.trim() || this.title.trim();
    if (!q) return;
    this.searchingCategories.set(true);
    try {
      const res = await firstValueFrom(this.api.suggestCategories(q, '100'));
      this.categorySuggestions.set(res);
      if (res.length === 0) {
        this.toast.show('info', 'No categories found', `Try a broader part name like "alternator" or "headlight".`);
      }
    } catch {
      this.toast.show('danger', 'Category lookup failed', 'Make sure your eBay account is connected.');
    } finally {
      this.searchingCategories.set(false);
    }
  }

  async selectCategorySuggestion(s: EbayCategorySuggestionDto): Promise<void> {
    this.categoryId = s.categoryId;
    this.selectedCategoryName.set(`${s.categoryName}${s.ancestorPath ? ' — ' + s.ancestorPath : ''}`);
    this.categorySuggestions.set([]);
    await this.onCategoryChanged(s.categoryId);
  }

  async onCategoryChanged(catId: string): Promise<void> {
    const clean = (catId ?? '').trim();
    if (!clean) return;
    this.loadingCategoryMeta.set(true);
    this.fitmentMakes.set([]);
    this.fitmentModels.set([]);
    this.fitmentTrims.set([]);
    this.fitmentEngines.set([]);

    try {
      const [condPolicy, aspects] = await Promise.all([
        firstValueFrom(this.api.getCategoryConditions(clean, 'EBAY_MOTORS_US')).catch(() => null),
        firstValueFrom(this.api.getCategoryAspects(clean, '100')).catch(() => [])
      ]);

      if (condPolicy && condPolicy.allowedConditions?.length > 0) {
        this.allowedConditions.set(condPolicy.allowedConditions);
        this.conditionsVerified.set(true);
        if (!condPolicy.allowedConditions.some(c => c.conditionId === this.conditionId)) {
          const used = condPolicy.allowedConditions.find(c => c.conditionId === '3000');
          this.conditionId = used ? used.conditionId : condPolicy.allowedConditions[0].conditionId;
        }
      } else {
        this.allowedConditions.set(FALLBACK_CONDITIONS);
        this.conditionsVerified.set(false);
      }

      this.rawCategoryAspects.set(aspects ?? []);
    } finally {
      this.loadingCategoryMeta.set(false);
    }
  }

  async decodeDonorVin(): Promise<void> {
    const vin = this.donorVin.trim().toUpperCase();
    this.donorVin = vin;
    this.vinError.set(null);
    this.decodedVin.set(null);
    if (vin.length !== 17) {
      this.vinError.set('VIN must be exactly 17 characters.');
      return;
    }

    this.decodingVin.set(true);
    try {
      const res = await firstValueFrom(this.api.decodeVin(vin));
      this.decodedVin.set(res);
      if (!this.brand.trim() && res.make) {
        this.brand = res.make;
      }
      this.toast.show('ok', 'VIN Decoded', res.summary);
    } catch (err: unknown) {
      const detail = (err as { error?: { detail?: string } })?.error?.detail ?? 'Could not decode VIN.';
      this.vinError.set(detail);
    } finally {
      this.decodingVin.set(false);
    }
  }

  applyDecodedVin(dv: VinDecodeResultDto): void {
    if (dv.make) this.brand = dv.make;
    if (dv.year && dv.make && dv.model) {
      const already = this.fitments.some(f =>
        f.year === dv.year && f.make.toLowerCase() === dv.make!.toLowerCase() && f.model.toLowerCase() === dv.model!.toLowerCase()
      );
      if (!already) {
        this.fitments.push({
          year: dv.year,
          make: dv.make,
          model: dv.model,
          trim: dv.trim ?? '',
          engine: dv.engine ?? ''
        });
      }
      this.pickerYear = dv.year;
      this.pickerMake = dv.make;
      this.pickerModel = dv.model;
      this.pickerTrim = dv.trim ?? '';
      this.pickerEngine = dv.engine ?? '';
      this.toast.show('ok', 'Applied donor vehicle', `Added ${dv.year} ${dv.make} ${dv.model} to fitment.`);
    }
  }

  async ensureFitmentMakesLoaded(): Promise<void> {
    if (this.fitmentMakes().length > 0 || !this.categoryId.trim()) return;
    await this.onPickerYearChange();
  }

  async onPickerYearChange(): Promise<void> {
    if (!this.categoryId.trim()) return;
    this.loadingFitment.set(true);
    try {
      const res = await firstValueFrom(
        this.api.getFitmentValues(this.categoryId.trim(), 'Make', this.pickerYear.trim() ? { year: this.pickerYear.trim() } : undefined)
      );
      this.fitmentMakes.set(res.values ?? []);
    } catch {
      // keep manual entry working
    } finally {
      this.loadingFitment.set(false);
    }
  }

  async onPickerMakeChange(): Promise<void> {
    if (!this.categoryId.trim() || !this.pickerMake.trim()) return;
    this.loadingFitment.set(true);
    try {
      const res = await firstValueFrom(
        this.api.getFitmentValues(this.categoryId.trim(), 'Model', {
          year: this.pickerYear.trim() || undefined,
          make: this.pickerMake.trim()
        })
      );
      this.fitmentModels.set(res.values ?? []);
    } catch {
      // keep manual entry working
    } finally {
      this.loadingFitment.set(false);
    }
  }

  async onPickerModelChange(): Promise<void> {
    if (!this.categoryId.trim() || !this.pickerMake.trim() || !this.pickerModel.trim()) return;
    this.loadingFitment.set(true);
    try {
      const filters = {
        year: this.pickerYear.trim() || undefined,
        make: this.pickerMake.trim(),
        model: this.pickerModel.trim()
      };
      const [trims, engines] = await Promise.all([
        firstValueFrom(this.api.getFitmentValues(this.categoryId.trim(), 'Trim', filters)).catch(() => null),
        firstValueFrom(this.api.getFitmentValues(this.categoryId.trim(), 'Engine', filters)).catch(() => null)
      ]);
      this.fitmentTrims.set(trims?.values ?? []);
      this.fitmentEngines.set(engines?.values ?? []);
    } finally {
      this.loadingFitment.set(false);
    }
  }

  addPickedVehicle(): void {
    const year = this.pickerYear.trim();
    const make = this.pickerMake.trim();
    const model = this.pickerModel.trim();
    if (!year || !make || !model) return;
    this.fitments.push({
      year,
      make,
      model,
      trim: this.pickerTrim.trim(),
      engine: this.pickerEngine.trim()
    });
    if (!this.brand.trim()) this.brand = make;
    this.pickerTrim = '';
    this.pickerEngine = '';
  }

  saveCurrentFitmentTemplate(): void {
    const valid = this.fitments.filter(f => f.year?.trim() && f.make?.trim() && f.model?.trim());
    if (valid.length === 0) return;
    const defaultName = `${valid[0].year} ${valid[0].make} ${valid[0].model}`;
    const name = window.prompt('Template name (e.g. "2019-2021 W205 C300 Donor"):', defaultName);
    if (!name?.trim()) return;
    this.fitmentTemplates.saveTemplate(name.trim(), valid, this.donorVin);
    this.toast.show('ok', 'Template saved', `"${name.trim()}" (${valid.length} vehicle(s)) ready to reuse.`);
  }

  applyFitmentTemplate(id: string): void {
    const tpl = this.fitmentTemplates.templates().find(t => t.id === id);
    if (!tpl) return;
    for (const v of tpl.vehicles) {
      const exists = this.fitments.some(f =>
        f.year === v.year && f.make === v.make && f.model === v.model && (f.trim ?? '') === (v.trim ?? '')
      );
      if (!exists) this.fitments.push({ ...v });
    }
    if (!this.donorVin.trim() && tpl.donorVin) this.donorVin = tpl.donorVin;
    if (!this.brand.trim() && tpl.vehicles[0]?.make) this.brand = tpl.vehicles[0].make;
    this.toast.show('ok', 'Template applied', `Loaded ${tpl.vehicles.length} vehicle(s) from "${tpl.name}".`);
  }

  isHttpsUrl(url: string): boolean {
    const trimmed = url.trim();
    return trimmed.startsWith('https://')
      && !/\s/.test(trimmed)
      && !/localhost|127\.0\.0\.1|169\.254\./i.test(trimmed);
  }

  validImageUrls(): string[] {
    return this.imageUrls.map(u => u.trim()).filter(u => this.isHttpsUrl(u));
  }

  primaryPreviewUrl(): string | null {
    return this.validImageUrls()[0] ?? null;
  }

  conditionLabel(): string {
    const found = this.allowedConditions().find(c => c.conditionId === this.conditionId);
    return found ? found.description : `Condition ${this.conditionId}`;
  }

  appendImageUrl(): void {
    const trimmed = this.newImageUrl.trim();
    if (!trimmed) return;
    if (this.imageUrls.length >= 24) {
      this.toast.show('danger', 'Image limit', 'Maximum 24 images allowed per eBay listing.');
      return;
    }
    this.imageUrls.push(trimmed);
    this.clearBroken(trimmed);
    this.newImageUrl = '';
  }

  applyBulkPaste(): void {
    const parts = this.bulkPasteText
      .split(/[\n|]+/)
      .map(s => s.trim())
      .filter(Boolean);

    for (const p of parts) {
      if (this.imageUrls.length >= 24) break;
      if (!this.imageUrls.includes(p)) {
        this.imageUrls.push(p);
      }
    }
    this.bulkPasteText = '';
    this.showBulkPaste.set(false);
  }

  makePrimary(index: number): void {
    if (index <= 0 || index >= this.imageUrls.length) return;
    const [picked] = this.imageUrls.splice(index, 1);
    this.imageUrls.unshift(picked);
  }

  moveImage(index: number, delta: -1 | 1): void {
    const target = index + delta;
    if (target < 0 || target >= this.imageUrls.length) return;
    const [picked] = this.imageUrls.splice(index, 1);
    this.imageUrls.splice(target, 0, picked);
  }

  onImgDragStart(index: number): void {
    this.draggedImgIndex.set(index);
  }

  onImgDragOver(event: DragEvent, index: number): void {
    event.preventDefault();
    this.dragOverImgIndex.set(index);
  }

  onImgDragLeave(index: number): void {
    if (this.dragOverImgIndex() === index) this.dragOverImgIndex.set(null);
  }

  onImgDrop(event: DragEvent, dropIndex: number): void {
    event.preventDefault();
    const fromIndex = this.draggedImgIndex();
    this.draggedImgIndex.set(null);
    this.dragOverImgIndex.set(null);
    if (fromIndex === null || fromIndex === dropIndex) return;
    const [moved] = this.imageUrls.splice(fromIndex, 1);
    this.imageUrls.splice(dropIndex, 0, moved);
  }

  onImgDragEnd(): void {
    this.draggedImgIndex.set(null);
    this.dragOverImgIndex.set(null);
  }

  removeImageRow(index: number): void {
    this.imageUrls.splice(index, 1);
  }

  markImageBroken(url: string): void {
    const next = new Set(this.brokenImages());
    next.add(url);
    this.brokenImages.set(next);
  }

  clearBroken(url: string): void {
    const trimmed = url.trim();
    if (this.brokenImages().has(trimmed)) {
      const next = new Set(this.brokenImages());
      next.delete(trimmed);
      this.brokenImages.set(next);
    }
  }

  addFitmentRow(): void {
    this.fitments.push({ year: '', make: '', model: '', trim: '', engine: '' });
  }

  removeFitmentRow(index: number): void {
    this.fitments.splice(index, 1);
  }

  async submit(): Promise<void> {
    this.errorMsg.set(null);

    if (this.newImageUrl.trim()) {
      this.appendImageUrl();
    }

    const cleanedImages = this.imageUrls.map(u => u.trim()).filter(Boolean);
    if (cleanedImages.length === 0) {
      this.errorMsg.set('Please add at least 1 public HTTPS Image URL in the Product Photos section.');
      return;
    }

    const extraAspects: Record<string, string[]> = {};
    for (const [key, val] of Object.entries(this.extraAspectValues)) {
      const clean = (val ?? '').trim();
      if (clean) extraAspects[key] = [clean];
    }

    this.saving.set(true);
    try {
      const payload: CreateListingRequest = {
        sku: this.sku.trim(),
        title: this.title.trim(),
        subtitle: this.subtitle.trim() || undefined,
        categoryId: this.categoryId.trim(),
        conditionId: this.conditionId,
        conditionDescription: this.conditionDescription.trim() || undefined,
        price: Number(this.price),
        currency: 'USD',
        quantity: Number(this.quantity),
        description: this.description.trim() || undefined,
        brand: this.brand.trim(),
        manufacturerPartNumber: this.manufacturerPartNumber.trim() || undefined,
        oemPartNumber: this.oemPartNumber.trim() || undefined,
        interchangePartNumber: this.interchangePartNumber.trim() || undefined,
        placementOnVehicle: this.placementOnVehicle.trim() || undefined,
        universalFitment: this.universalFitment,
        warranty: this.warranty.trim() || undefined,
        prop65Warning: this.prop65Warning.trim() || undefined,
        imageUrls: cleanedImages,
        weightLbs: this.weightLbs,
        packageLengthIn: this.packageLengthIn,
        packageWidthIn: this.packageWidthIn,
        packageDepthIn: this.packageDepthIn,
        dispatchTimeMax: this.dispatchTimeMax,
        shippingProfileName: this.shippingProfileName.trim() || undefined,
        returnProfileName: this.returnProfileName.trim() || undefined,
        paymentProfileName: this.paymentProfileName.trim() || undefined,
        fitmentVehicles: this.fitments.filter(f => f.year && f.make && f.model),
        donorVin: this.donorVin.trim() || undefined,
        mileage: this.mileage.trim() || undefined,
        partGrade: this.partGrade || undefined,
        hollanderInterchange: this.hollanderInterchange.trim() || undefined,
        stockNumber: this.stockNumber.trim() || undefined,
        extraAspects: Object.keys(extraAspects).length > 0 ? extraAspects : undefined
      };

      const created = await firstValueFrom(this.api.createListing(payload));
      this.submittedSuccessfully = true;
      this.clearDraft();
      this.toast.show('ok', 'Product created', `${created.sku} published live to Active Listings.`);
      await this.router.navigateByUrl('/listings/active');
    } catch (err: unknown) {
      const e = err as { error?: { detail?: string; errors?: Record<string, string[]> } };
      const fieldErrors = e?.error?.errors ? Object.values(e.error.errors).flat().join(' ') : null;
      this.errorMsg.set(fieldErrors || e?.error?.detail || 'Failed to create listing. Check required fields and eBay connection.');
    } finally {
      this.saving.set(false);
    }
  }
}
