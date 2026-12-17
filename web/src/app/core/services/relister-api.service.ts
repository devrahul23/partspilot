import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable } from 'rxjs';
import {
  DashboardSummaryDto,
  EbayAccountDto,
  InventoryCsvImportDto,
  ListingDto,
  OperationDto,
  PagedResult,
  RelistPreviewResponse,
  SkuMappingDto
} from '../models/relister.models';
import { API_BASE_URL } from './auth.service';

@Injectable({ providedIn: 'root' })
export class RelisterApiService {
  private readonly http = inject(HttpClient);

  getDashboardSummary(): Observable<DashboardSummaryDto> {
    return this.http.get<DashboardSummaryDto>(`${API_BASE_URL}/dashboard/summary`);
  }

  getListingHealth(): Observable<import('../models/relister.models').ListingHealthDto> {
    return this.http.get<import('../models/relister.models').ListingHealthDto>(`${API_BASE_URL}/dashboard/health`);
  }

  getEbayRateLimits(apiName = ''): Observable<import('../models/relister.models').EbayRateLimitDto[]> {
    const qs = apiName ? `?apiName=${encodeURIComponent(apiName)}` : '';
    return this.http.get<import('../models/relister.models').EbayRateLimitDto[]>(`${API_BASE_URL}/ebay/rate-limits${qs}`);
  }

  getEbayEnvironment(): Observable<import('../models/relister.models').EbayEnvironmentDto> {
    return this.http.get<import('../models/relister.models').EbayEnvironmentDto>(`${API_BASE_URL}/ebay/environment`);
  }

  getEbayAccount(): Observable<EbayAccountDto> {
    return this.http.get<EbayAccountDto>(`${API_BASE_URL}/ebay/account`);
  }

  getConnectUrl(redirectUri: string): Observable<{ authorizationUrl: string; state: string }> {
    return this.http.get<{ authorizationUrl: string; state: string }>(
      `${API_BASE_URL}/ebay/connect?redirectUri=${encodeURIComponent(redirectUri)}`
    );
  }

  completeEbayCallback(code: string, state: string, redirectUri: string): Observable<EbayAccountDto> {
    return this.http.get<EbayAccountDto>(
      `${API_BASE_URL}/ebay/callback?code=${encodeURIComponent(code)}&state=${encodeURIComponent(state)}&redirectUri=${encodeURIComponent(redirectUri)}`
    );
  }

  disconnectEbay(): Observable<void> {
    return this.http.delete<void>(`${API_BASE_URL}/ebay/account`);
  }

  bootstrapEbaySeller(): Observable<{
    merchantLocationKey: string;
    locationReady: boolean;
    policiesOptedIn: boolean;
    fulfillmentPolicyId?: string;
    paymentPolicyId?: string;
    returnPolicyId?: string;
    message: string;
  }> {
    return this.http.post<{
      merchantLocationKey: string;
      locationReady: boolean;
      policiesOptedIn: boolean;
      fulfillmentPolicyId?: string;
      paymentPolicyId?: string;
      returnPolicyId?: string;
      message: string;
    }>(`${API_BASE_URL}/ebay/bootstrap-seller`, {});
  }

  syncListings(): Observable<{ syncedCount: number }> {
    return this.http.post<{ syncedCount: number }>(`${API_BASE_URL}/listings/sync`, {});
  }

  syncSoldOrders(lookbackDays = 14): Observable<{ ordersChecked: number; listingsMarkedSold: number; listingsDecremented: number; alreadyProcessed: number }> {
    return this.http.post<{ ordersChecked: number; listingsMarkedSold: number; listingsDecremented: number; alreadyProcessed: number }>(
      `${API_BASE_URL}/listings/sync-orders?lookbackDays=${lookbackDays}`,
      {}
    );
  }

  getListings(status = '', search = ''): Observable<ListingDto[]> {
    const params = new URLSearchParams();
    if (status) params.set('status', status);
    if (search) params.set('search', search);
    const qs = params.toString();
    return this.http.get<ListingDto[]>(`${API_BASE_URL}/listings${qs ? `?${qs}` : ''}`);
  }

  getActiveListings(search = ''): Observable<ListingDto[]> {
    const query = search ? `?search=${encodeURIComponent(search)}` : '';
    return this.http.get<ListingDto[]>(`${API_BASE_URL}/listings/active${query}`);
  }

  getActiveListingsPaged(page = 1, pageSize = 25, tab = 'all', search = '', sort = 'newest'): Observable<import('../models/relister.models').PagedListingsResultDto> {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize), tab, sort });
    if (search.trim()) params.set('search', search.trim());
    return this.http.get<import('../models/relister.models').PagedListingsResultDto>(`${API_BASE_URL}/listings/active/paged?${params.toString()}`);
  }

  getEndedListings(search = ''): Observable<ListingDto[]> {
    const query = search ? `?search=${encodeURIComponent(search)}` : '';
    return this.http.get<ListingDto[]>(`${API_BASE_URL}/listings/ended${query}`);
  }

  getEndedListingsPaged(page = 1, pageSize = 25, tab = 'all', search = '', sort = 'newest'): Observable<import('../models/relister.models').PagedListingsResultDto> {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize), tab, sort });
    if (search.trim()) params.set('search', search.trim());
    return this.http.get<import('../models/relister.models').PagedListingsResultDto>(`${API_BASE_URL}/listings/ended/paged?${params.toString()}`);
  }

  createListing(payload: import('../models/relister.models').CreateListingRequest): Observable<ListingDto> {
    return this.http.post<ListingDto>(`${API_BASE_URL}/listings`, payload);
  }

  updateListing(listingId: string, payload: import('../models/relister.models').UpdateListingRequest): Observable<ListingDto> {
    return this.http.put<ListingDto>(`${API_BASE_URL}/listings/${listingId}`, payload);
  }

  delistListing(listingId: string, reason = 'NotAvailable'): Observable<ListingDto> {
    return this.http.post<ListingDto>(`${API_BASE_URL}/listings/${listingId}/delist`, { reason });
  }

  getListingHistory(listingId: string): Observable<import('../models/relister.models').ListingHistoryEntryDto[]> {
    return this.http.get<import('../models/relister.models').ListingHistoryEntryDto[]>(`${API_BASE_URL}/listings/${listingId}/history`);
  }

  revertListingOperation(listingId: string, operationId: string): Observable<ListingDto> {
    return this.http.post<ListingDto>(`${API_BASE_URL}/listings/${listingId}/revert/${operationId}`, {});
  }

  bulkUpdatePrice(payload: import('../models/relister.models').BulkPriceUpdateRequest): Observable<import('../models/relister.models').BulkActionResultDto> {
    return this.http.post<import('../models/relister.models').BulkActionResultDto>(`${API_BASE_URL}/listings/bulk-price`, payload);
  }

  bulkUpdateStock(payload: import('../models/relister.models').BulkStockUpdateRequest): Observable<import('../models/relister.models').BulkActionResultDto> {
    return this.http.post<import('../models/relister.models').BulkActionResultDto>(`${API_BASE_URL}/listings/bulk-stock`, payload);
  }

  bulkDelist(payload: import('../models/relister.models').BulkDelistRequest): Observable<import('../models/relister.models').BulkActionResultDto> {
    return this.http.post<import('../models/relister.models').BulkActionResultDto>(`${API_BASE_URL}/listings/bulk-delist`, payload);
  }

  getSafetyLimits(): Observable<import('../models/relister.models').SafetyLimitsDto> {
    return this.http.get<import('../models/relister.models').SafetyLimitsDto>(`${API_BASE_URL}/account/safety-limits`);
  }

  updateSafetyLimits(payload: import('../models/relister.models').UpdateSafetyLimitsRequest): Observable<import('../models/relister.models').SafetyLimitsDto> {
    return this.http.put<import('../models/relister.models').SafetyLimitsDto>(`${API_BASE_URL}/account/safety-limits`, payload);
  }

  previewRelist(listingId: string): Observable<RelistPreviewResponse> {
    return this.http.post<RelistPreviewResponse>(`${API_BASE_URL}/listings/${listingId}/relist-preview`, {});
  }

  approveRelist(listingId: string, previewHash: string, idempotencyKey: string): Observable<OperationDto> {
    return this.http.post<OperationDto>(
      `${API_BASE_URL}/listings/${listingId}/relist-approval`,
      { previewHash },
      { headers: { 'Idempotency-Key': idempotencyKey } }
    );
  }

  getOperations(page = 1, pageSize = 25): Observable<PagedResult<OperationDto>> {
    return this.http.get<PagedResult<OperationDto>>(`${API_BASE_URL}/operations?page=${page}&pageSize=${pageSize}`);
  }

  getOperationById(operationId: string): Observable<OperationDto> {
    return this.http.get<OperationDto>(`${API_BASE_URL}/operations/${operationId}`);
  }

  reconcileOperation(operationId: string, approveRetryIfNotExecuted: boolean): Observable<OperationDto> {
    return this.http.post<OperationDto>(
      `${API_BASE_URL}/operations/${operationId}/reconcile?approveRetryIfNotExecuted=${approveRetryIfNotExecuted}`,
      {}
    );
  }

  cancelOperation(operationId: string): Observable<OperationDto> {
    return this.http.post<OperationDto>(`${API_BASE_URL}/operations/${operationId}/cancel`, {});
  }

  exportAccountCsv(): Observable<Blob> {
    return this.http.get(`${API_BASE_URL}/account/export`, { responseType: 'blob' });
  }

  deleteAccount(password: string): Observable<void> {
    return this.http.delete<void>(`${API_BASE_URL}/account`, { body: { password } });
  }

  uploadCsv(file: File): Observable<InventoryCsvImportDto> {
    const form = new FormData();
    form.append('file', file);
    return this.http.post<InventoryCsvImportDto>(`${API_BASE_URL}/inventory/imports`, form);
  }

  getLatestCsv(): Observable<InventoryCsvImportDto> {
    return this.http.get<InventoryCsvImportDto>(`${API_BASE_URL}/inventory/imports/latest`);
  }

  getSkuMappings(): Observable<SkuMappingDto[]> {
    return this.http.get<SkuMappingDto[]>(`${API_BASE_URL}/inventory/mappings`);
  }

  getSkuMappingsPaged(page = 1, pageSize = 25, search = ''): Observable<PagedResult<SkuMappingDto>> {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
    if (search.trim()) params.set('search', search.trim());
    return this.http.get<PagedResult<SkuMappingDto>>(`${API_BASE_URL}/inventory/mappings/paged?${params.toString()}`);
  }

  getBulkImportBatches(limit = 25): Observable<import('../models/relister.models').BulkImportBatchSummaryDto[]> {
    return this.http.get<import('../models/relister.models').BulkImportBatchSummaryDto[]>(`${API_BASE_URL}/bulk-imports?limit=${limit}`);
  }

  getBulkImportBatch(batchId: string): Observable<import('../models/relister.models').BulkImportBatchDetailDto> {
    return this.http.get<import('../models/relister.models').BulkImportBatchDetailDto>(`${API_BASE_URL}/bulk-imports/${batchId}`);
  }

  createBulkImportBatch(payload: import('../models/relister.models').SaveBulkImportBatchRequest): Observable<import('../models/relister.models').BulkImportBatchDetailDto> {
    return this.http.post<import('../models/relister.models').BulkImportBatchDetailDto>(`${API_BASE_URL}/bulk-imports`, payload);
  }

  updateBulkImportBatch(batchId: string, payload: import('../models/relister.models').SaveBulkImportBatchRequest): Observable<import('../models/relister.models').BulkImportBatchDetailDto> {
    return this.http.put<import('../models/relister.models').BulkImportBatchDetailDto>(`${API_BASE_URL}/bulk-imports/${batchId}`, payload);
  }

  updateBulkImportRowResult(batchId: string, rowId: string, payload: import('../models/relister.models').UpdateBulkImportRowResultRequest): Observable<void> {
    return this.http.patch<void>(`${API_BASE_URL}/bulk-imports/${batchId}/rows/${rowId}`, payload);
  }

  deleteBulkImportBatch(batchId: string): Observable<void> {
    return this.http.delete<void>(`${API_BASE_URL}/bulk-imports/${batchId}`);
  }

  getBulkImportRowsPaged(batchId: string, page = 1, pageSize = 100, filter = 'all', search = ''): Observable<PagedResult<import('../models/relister.models').BulkImportRowDto>> {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize), filter });
    if (search.trim()) params.set('search', search.trim());
    return this.http.get<PagedResult<import('../models/relister.models').BulkImportRowDto>>(`${API_BASE_URL}/bulk-imports/${batchId}/rows?${params.toString()}`);
  }

  pushBulkImportBatch(batchId: string): Observable<import('../models/relister.models').BulkBatchPushResultDto> {
    return this.http.post<import('../models/relister.models').BulkBatchPushResultDto>(`${API_BASE_URL}/bulk-imports/${batchId}/push`, {});
  }

  pushBulkImportBatchAsync(batchId: string): Observable<import('../models/relister.models').BulkImportBatchSummaryDto> {
    return this.http.post<import('../models/relister.models').BulkImportBatchSummaryDto>(`${API_BASE_URL}/bulk-imports/${batchId}/push-async`, {});
  }

  pauseBulkImportBatch(batchId: string): Observable<import('../models/relister.models').BulkImportBatchSummaryDto> {
    return this.http.post<import('../models/relister.models').BulkImportBatchSummaryDto>(`${API_BASE_URL}/bulk-imports/${batchId}/pause`, {});
  }

  cancelBulkImportBatch(batchId: string): Observable<import('../models/relister.models').BulkImportBatchSummaryDto> {
    return this.http.post<import('../models/relister.models').BulkImportBatchSummaryDto>(`${API_BASE_URL}/bulk-imports/${batchId}/cancel`, {});
  }

  getBulkBatchPreFlight(batchId: string): Observable<import('../models/relister.models').BulkBatchPreFlightDto> {
    return this.http.get<import('../models/relister.models').BulkBatchPreFlightDto>(`${API_BASE_URL}/bulk-imports/${batchId}/preflight`);
  }

  submitProductionFeed(batchId: string): Observable<import('../models/relister.models').ProductionFeedSubmitResultDto> {
    return this.http.post<import('../models/relister.models').ProductionFeedSubmitResultDto>(`${API_BASE_URL}/bulk-imports/${batchId}/submit-feed`, {});
  }

  getProductionFeedStatus(batchId: string, taskIds: string[]): Observable<import('../models/relister.models').ProductionFeedStatusResultDto> {
    return this.http.get<import('../models/relister.models').ProductionFeedStatusResultDto>(
      `${API_BASE_URL}/bulk-imports/${batchId}/feed-status?taskIds=${encodeURIComponent(taskIds.join(','))}`
    );
  }

  uploadStreamingBulkCsv(file: File, mode: 'Add' | 'Delist' | 'Relist'): Observable<import('../models/relister.models').StreamingBulkUploadResultDto> {
    const form = new FormData();
    form.append('file', file);
    return this.http.post<import('../models/relister.models').StreamingBulkUploadResultDto>(
      `${API_BASE_URL}/bulk-imports/upload-stream?mode=${encodeURIComponent(mode)}`,
      form
    );
  }

  resumeBulkImportBatch(batchId: string): Observable<import('../models/relister.models').BulkImportBatchSummaryDto> {
    return this.http.post<import('../models/relister.models').BulkImportBatchSummaryDto>(`${API_BASE_URL}/bulk-imports/${batchId}/resume`, {});
  }

  retryFailedBulkImportBatch(batchId: string): Observable<import('../models/relister.models').BulkImportBatchSummaryDto> {
    return this.http.post<import('../models/relister.models').BulkImportBatchSummaryDto>(`${API_BASE_URL}/bulk-imports/${batchId}/retry-failed`, {});
  }

  getBulkImportBatchStatus(batchId: string): Observable<import('../models/relister.models').BulkImportBatchSummaryDto> {
    return this.http.get<import('../models/relister.models').BulkImportBatchSummaryDto>(`${API_BASE_URL}/bulk-imports/${batchId}/status`);
  }

  exportBulkImportFailedCsv(batchId: string): Observable<Blob> {
    return this.http.get(`${API_BASE_URL}/bulk-imports/${batchId}/export-failed`, { responseType: 'blob' });
  }

  bulkDelistCsv(payload: import('../models/relister.models').BulkDelistCsvRequest): Observable<import('../models/relister.models').BulkDelistCsvResultDto> {
    return this.http.post<import('../models/relister.models').BulkDelistCsvResultDto>(`${API_BASE_URL}/listings/bulk-delist-csv`, payload);
  }

  suggestCategories(q: string, treeId = '100'): Observable<import('../models/relister.models').EbayCategorySuggestionDto[]> {
    return this.http.get<import('../models/relister.models').EbayCategorySuggestionDto[]>(
      `${API_BASE_URL}/ebay/categories/suggest?q=${encodeURIComponent(q)}&treeId=${encodeURIComponent(treeId)}`
    );
  }

  getCategoryAspects(categoryId: string, treeId = '100'): Observable<import('../models/relister.models').EbayCategoryAspectDto[]> {
    return this.http.get<import('../models/relister.models').EbayCategoryAspectDto[]>(
      `${API_BASE_URL}/ebay/categories/${encodeURIComponent(categoryId)}/aspects?treeId=${encodeURIComponent(treeId)}`
    );
  }

  getCategoryConditions(categoryId: string, marketplaceId = 'EBAY_MOTORS_US'): Observable<import('../models/relister.models').EbayCategoryConditionPolicyDto> {
    return this.http.get<import('../models/relister.models').EbayCategoryConditionPolicyDto>(
      `${API_BASE_URL}/ebay/metadata/conditions?categoryId=${encodeURIComponent(categoryId)}&marketplaceId=${encodeURIComponent(marketplaceId)}`
    );
  }

  getFitmentValues(
    categoryId: string,
    property: string,
    filters?: { year?: string; make?: string; model?: string }
  ): Observable<import('../models/relister.models').EbayCompatibilityValuesResultDto> {
    const params = new URLSearchParams({ categoryId, property });
    if (filters?.year) params.set('year', filters.year);
    if (filters?.make) params.set('make', filters.make);
    if (filters?.model) params.set('model', filters.model);
    return this.http.get<import('../models/relister.models').EbayCompatibilityValuesResultDto>(
      `${API_BASE_URL}/ebay/fitment/values?${params.toString()}`
    );
  }

  getBusinessPolicies(marketplaceId = 'EBAY_US'): Observable<import('../models/relister.models').EbayBusinessPoliciesResultDto> {
    return this.http.get<import('../models/relister.models').EbayBusinessPoliciesResultDto>(
      `${API_BASE_URL}/ebay/policies?marketplaceId=${encodeURIComponent(marketplaceId)}`
    );
  }

  decodeVin(vin: string): Observable<import('../models/relister.models').VinDecodeResultDto> {
    return this.http.get<import('../models/relister.models').VinDecodeResultDto>(
      `${API_BASE_URL}/ebay/vin/${encodeURIComponent(vin.trim())}`
    );
  }

  getTeamMembers(): Observable<import('../models/relister.models').TeamMemberDto[]> {
    return this.http.get<import('../models/relister.models').TeamMemberDto[]>(`${API_BASE_URL}/account/team`);
  }

  addTeamMember(payload: import('../models/relister.models').AddTeamMemberRequest): Observable<import('../models/relister.models').TeamMemberDto> {
    return this.http.post<import('../models/relister.models').TeamMemberDto>(`${API_BASE_URL}/account/team`, payload);
  }

  removeTeamMember(userId: string): Observable<void> {
    return this.http.delete<void>(`${API_BASE_URL}/account/team/${userId}`);
  }

  resetTeamMemberPassword(userId: string, newPassword: string): Observable<void> {
    return this.http.post<void>(`${API_BASE_URL}/account/team/${userId}/reset-password`, { newPassword });
  }

  getNotificationSettings(): Observable<import('../models/relister.models').NotificationSettingsDto> {
    return this.http.get<import('../models/relister.models').NotificationSettingsDto>(`${API_BASE_URL}/account/notifications`);
  }

  updateNotificationSettings(
    payload: import('../models/relister.models').UpdateNotificationSettingsRequest
  ): Observable<import('../models/relister.models').NotificationSettingsDto> {
    return this.http.put<import('../models/relister.models').NotificationSettingsDto>(`${API_BASE_URL}/account/notifications`, payload);
  }

  sendTestNotification(): Observable<import('../models/relister.models').TestEmailResponse> {
    return this.http.post<import('../models/relister.models').TestEmailResponse>(`${API_BASE_URL}/account/notifications/test`, {});
  }

  getEbayOrders(days = 30): Observable<import('../models/relister.models').EbayOrdersSummaryDto> {
    return this.http.get<import('../models/relister.models').EbayOrdersSummaryDto>(
      `${API_BASE_URL}/ebay/orders?days=${days}`
    );
  }
}
