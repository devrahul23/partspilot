export type ListingStatus = 'Unknown' | 'Active' | 'Ended' | 'Relisted';
export type OperationState =
  | 'PendingApproval'
  | 'Approved'
  | 'Queued'
  | 'Running'
  | 'Verifying'
  | 'Succeeded'
  | 'Failed'
  | 'Skipped'
  | 'RequiresReconciliation'
  | 'Cancelled';

export interface EligibilityIssue {
  code: string;
  message: string;
}

export interface ListingDetailsDto {
  subtitle?: string;
  conditionId?: string;
  conditionDescription?: string;
  description?: string;
  brand?: string;
  manufacturerPartNumber?: string;
  oemPartNumber?: string;
  interchangePartNumber?: string;
  placementOnVehicle?: string;
  universalFitment: boolean;
  warranty?: string;
  prop65Warning?: string;
  imageUrls: string[];
  weightLbs?: number;
  packageLengthIn?: number;
  packageWidthIn?: number;
  packageDepthIn?: number;
  dispatchTimeMax?: number;
  shippingProfileName?: string;
  returnProfileName?: string;
  paymentProfileName?: string;
  fitmentVehicles?: FitmentEntryDto[];
  donorVin?: string;
  mileage?: string;
  partGrade?: string;
  hollanderInterchange?: string;
  stockNumber?: string;
  extraAspects?: Record<string, string[]>;
}

export interface ListingDto {
  listingId: string;
  ebayAccountId: string;
  ebayItemId: string;
  sku?: string;
  marketplaceId: string;
  categoryId: string;
  title: string;
  price: number;
  currency: string;
  quantity: number;
  status: ListingStatus;
  format: string;
  managementSource: string;
  hasVariations: boolean;
  hasFitment: boolean;
  endedAt?: string;
  lastSyncedAt: string;
  isEligible: boolean;
  blockers: EligibilityIssue[];
  warnings: EligibilityIssue[];
  imageUrls?: string[];
  details?: ListingDetailsDto;
  ebayItemUrl?: string;
}

export interface RelistPreviewResponse {
  listingId: string;
  ebayItemId: string;
  sku?: string;
  title: string;
  price: number;
  currency: string;
  proposedQuantity: number;
  policyApplied: string;
  inventoryCsvImportId?: string;
  isEligible: boolean;
  blockers: EligibilityIssue[];
  warnings: EligibilityIssue[];
  exactActionSummary: string;
  previewHash: string;
  previewedAt: string;
}

export interface OperationEventDto {
  eventId: string;
  fromState?: OperationState;
  toState: OperationState;
  at: string;
  detailJson?: string;
}

export interface OperationDto {
  operationId: string;
  listingId: string;
  ebayAccountId: string;
  ebayItemId: string;
  action: string;
  state: OperationState;
  attempts: number;
  nextRetryAt?: string;
  externalIdsJson?: string;
  failureCode?: string;
  failureReason?: string;
  approvedAt: string;
  createdAt: string;
  updatedAt: string;
  events?: OperationEventDto[];
}

export interface DashboardSummaryDto {
  lastSyncAt?: string;
  totalListings: number;
  endedCandidatesCount: number;
  eligibleCandidatesCount: number;
  blockedCandidatesCount: number;
  operationsSucceeded: number;
  operationsFailed: number;
  operationsRequiresReconciliation: number;
  dailyOperationCap: number;
  dailyOperationsUsed: number;
  isTenantPaused: boolean;
  isGlobalPaused: boolean;
}

export interface EbayAccountDto {
  ebayAccountId: string;
  ebayUserId: string;
  status: string;
  scopes: string;
  lastSyncAt?: string;
}

export interface InventoryCsvImportDto {
  importId: string;
  fileName: string;
  importedAt: string;
  status: string;
  rowCount: number;
  validationSummary?: string;
}

export interface SkuMappingDto {
  mappingId: string;
  ebaySku: string;
  inventorySku: string;
  status: string;
  updatedAt: string;
}

export interface LoginResponse {
  accessToken: string;
  expiresAt: string;
  userId: string;
  tenantId: string;
  email: string;
  role: string;
  tenantName?: string;
}

export interface RegistrationConfigDto {
  registrationEnabled: boolean;
  inviteCodeRequired: boolean;
  isDevelopment: boolean;
}

export interface PagedResult<T> {
  items: T[];
  page: number;
  pageSize: number;
  total: number;
}

export interface FitmentEntryDto {
  year: string;
  make: string;
  model: string;
  trim?: string;
  engine?: string;
  notes?: string;
}

export interface CreateListingRequest {
  sku: string;
  title: string;
  subtitle?: string;
  categoryId: string;
  conditionId: string;
  conditionDescription?: string;
  price: number;
  currency: string;
  quantity: number;
  description?: string;
  brand: string;
  manufacturerPartNumber?: string;
  oemPartNumber?: string;
  interchangePartNumber?: string;
  placementOnVehicle?: string;
  universalFitment: boolean;
  warranty?: string;
  prop65Warning?: string;
  imageUrls: string[];
  weightLbs?: number;
  packageLengthIn?: number;
  packageWidthIn?: number;
  packageDepthIn?: number;
  dispatchTimeMax: number;
  shippingProfileName?: string;
  returnProfileName?: string;
  paymentProfileName?: string;
  fitmentVehicles?: FitmentEntryDto[];
  source?: string;
  donorVin?: string;
  mileage?: string;
  partGrade?: string;
  hollanderInterchange?: string;
  stockNumber?: string;
  extraAspects?: Record<string, string[]>;
}

export interface UpdateListingRequest {
  title: string;
  price: number;
  quantity: number;
  sku?: string;
  subtitle?: string;
  categoryId?: string;
  conditionId?: string;
  conditionDescription?: string;
  description?: string;
  brand?: string;
  manufacturerPartNumber?: string;
  oemPartNumber?: string;
  interchangePartNumber?: string;
  placementOnVehicle?: string;
  universalFitment?: boolean;
  warranty?: string;
  prop65Warning?: string;
  imageUrls?: string[];
  weightLbs?: number;
  packageLengthIn?: number;
  packageWidthIn?: number;
  packageDepthIn?: number;
  dispatchTimeMax?: number;
  shippingProfileName?: string;
  returnProfileName?: string;
  paymentProfileName?: string;
  fitmentVehicles?: FitmentEntryDto[];
  source?: string;
  donorVin?: string;
  mileage?: string;
  partGrade?: string;
  hollanderInterchange?: string;
  stockNumber?: string;
  extraAspects?: Record<string, string[]>;
}

export interface BulkPriceUpdateRequest {
  listingIds: string[];
  mode: 'Percent' | 'FixedDelta' | 'SetExact';
  value: number;
}

export interface BulkStockUpdateRequest {
  listingIds: string[];
  mode: 'SetExact' | 'Delta';
  value: number;
}

export interface BulkDelistRequest {
  listingIds: string[];
  reason?: string;
}

export interface BulkActionResultDto {
  requested: number;
  succeeded: number;
  failed: number;
  errors: string[];
}

export interface SafetyLimitsDto {
  dailyCreateCap: number;
  dailyReviseCap: number;
  dailyRelistCap: number;
  dailyDelistCap: number;
  createUsedToday: number;
  reviseUsedToday: number;
  relistUsedToday: number;
  delistUsedToday: number;
  csvMaxAgeHours: number;
  inventoryPolicy: string;
  tenantPause: boolean;
  globalPause: boolean;
}

export interface UpdateSafetyLimitsRequest {
  dailyCreateCap: number;
  dailyReviseCap: number;
  dailyRelistCap: number;
  dailyDelistCap: number;
  csvMaxAgeHours: number;
  tenantPause: boolean;
}

export interface BulkImportRowDto {
  rowId: string;
  rowNumber: number;
  sku?: string;
  cellsJson: string;
  fitmentJson: string;
  validationErrorsJson: string;
  pushState: 'pending' | 'pushed' | 'failed';
  pushError?: string;
  pushTimestamp?: string;
  createdEbayItemId?: string;
  isDeleted: boolean;
}

export interface BulkImportBatchSummaryDto {
  batchId: string;
  fileName: string;
  status: string;
  totalRows: number;
  validRows: number;
  blockedRows: number;
  pushedRows: number;
  failedRows: number;
  createdAt: string;
  updatedAt: string;
  pausedReason?: string;
}

export interface BulkImportBatchDetailDto extends BulkImportBatchSummaryDto {
  infoPreamble?: string;
  columnsJson: string;
  rows: BulkImportRowDto[];
}

export interface SaveBulkImportRowInput {
  rowId?: string;
  rowNumber: number;
  sku?: string;
  cellsJson: string;
  fitmentJson: string;
  validationErrorsJson: string;
  pushState: 'pending' | 'pushed' | 'failed';
  pushError?: string;
  pushTimestamp?: string;
  createdEbayItemId?: string;
  isDeleted: boolean;
}

export interface SaveBulkImportBatchRequest {
  fileName: string;
  infoPreamble?: string;
  columnsJson: string;
  status: string;
  totalRows: number;
  validRows: number;
  blockedRows: number;
  pushedRows: number;
  failedRows: number;
  rows: SaveBulkImportRowInput[];
}

export interface UpdateBulkImportRowResultRequest {
  pushState: 'pending' | 'pushed' | 'failed';
  pushError?: string;
  pushTimestamp?: string;
  createdEbayItemId?: string;
}

export interface FieldDiffDto {
  field: string;
  oldValue?: string;
  newValue?: string;
}

export interface ListingHistoryEntryDto {
  operationId: string;
  action: string;
  state: string;
  at: string;
  changes: FieldDiffDto[];
  canRevert: boolean;
  summary?: string;
}

export interface BulkBatchPushResultDto {
  batchId: string;
  status: string;
  totalProcessed: number;
  succeeded: number;
  failed: number;
  remainingPending: number;
  pausedReason?: string;
}

export interface BulkDelistCsvRowRequest {
  rowNumber: number;
  itemId?: string;
  sku?: string;
  reason?: string;
}

export interface BulkDelistCsvRequest {
  rows: BulkDelistCsvRowRequest[];
  defaultReason?: string;
}

export interface BulkDelistCsvRowResultDto {
  rowNumber: number;
  itemId?: string;
  sku?: string;
  status: 'Delisted' | 'Skipped' | 'Failed';
  error?: string;
  timestamp: string;
}

export interface BulkDelistCsvResultDto {
  requested: number;
  delisted: number;
  skipped: number;
  failed: number;
  pausedReason?: string;
  results: BulkDelistCsvRowResultDto[];
}

export interface EbayCategorySuggestionDto {
  categoryId: string;
  categoryName: string;
  categoryTreeId: string;
  ancestorPath: string;
}

export interface EbayCategoryAspectDto {
  name: string;
  required: boolean;
  usage: string;
  sampleValues: string[];
}

export interface EbayConditionOptionDto {
  conditionId: string;
  description: string;
}

export interface EbayCategoryConditionPolicyDto {
  marketplaceId: string;
  categoryId: string;
  conditionRequired: boolean;
  allowedConditions: EbayConditionOptionDto[];
}

export interface EbayCompatibilityValuesResultDto {
  categoryTreeId: string;
  categoryId: string;
  propertyName: string;
  values: string[];
}

export interface EbayPolicyItemDto {
  policyId: string;
  name: string;
  description?: string;
}

export interface EbayBusinessPoliciesResultDto {
  fulfillmentPolicies: EbayPolicyItemDto[];
  paymentPolicies: EbayPolicyItemDto[];
  returnPolicies: EbayPolicyItemDto[];
}

export interface VinDecodeResultDto {
  vin: string;
  year?: string;
  make?: string;
  model?: string;
  trim?: string;
  engine?: string;
  bodyClass?: string;
  driveType?: string;
  summary: string;
}

export interface FitmentTemplate {
  id: string;
  name: string;
  donorVin?: string;
  vehicles: FitmentEntryDto[];
  savedAt: string;
}

export interface PagedListingsResultDto {
  items: ListingDto[];
  page: number;
  pageSize: number;
  totalCount: number;
  allCount: number;
  fitmentCount: number;
  lowStockCount: number;
  withPhotosCount: number;
  eligibleCount: number;
  blockedCount: number;
}

export interface StreamingBulkUploadResultDto {
  batchId: string;
  fileName: string;
  mode: string;
  status: string;
  totalRows: number;
  validRows: number;
  blockedRows: number;
  matchedListings: number;
  alreadyInTargetState: number;
  notFoundCount: number;
  willUseFeedApiInProduction: boolean;
  engineHint: string;
}

export interface BulkBatchPreFlightDto {
  batchId: string;
  fileName: string;
  mode: string;
  totalRows: number;
  readyRows: number;
  blockedRows: number;
  alreadyPushedRows: number;
  failedRows: number;
  estimatedSeconds: number;
  executionStrategy: string;
}

export interface ListingHealthDto {
  activeCount: number;
  endedCount: number;
  healthScore: number;
  missingPhotosCount: number;
  missingFitmentCount: number;
  missingPartNumbersCount: number;
  lowStockCount: number;
  outOfStockCount: number;
}

export interface EbayRateLimitDto {
  apiName: string;
  resourceName: string;
  limit: number;
  remaining: number;
  timeWindowSeconds: number;
  resetAt: string;
}

export interface EbayEnvironmentDto {
  environment: string;
  isProduction: boolean;
  useMock: boolean;
  feedApiAvailable: boolean;
  bulkEngineSummary: string;
}

export interface ProductionFeedSubmitResultDto {
  batchId: string;
  mode: string;
  totalRowsSubmitted: number;
  feedChunksSubmitted: number;
  taskIds: string[];
  status: string;
  message: string;
}

export interface ProductionFeedTaskItemDto {
  taskId: string;
  feedType: string;
  status: string;
  summaryJson?: string;
  hasResultReport: boolean;
}

export interface ProductionFeedStatusResultDto {
  batchId: string;
  tasks: ProductionFeedTaskItemDto[];
  rowsUpdatedFromReport: number;
}

export interface TeamMemberDto {
  userId: string;
  email: string;
  role: 'Owner' | 'Operator' | string;
  createdAt: string;
  isCurrentUser: boolean;
}

export interface AddTeamMemberRequest {
  email: string;
  password: string;
  role: 'Owner' | 'Operator';
}

export interface ForgotPasswordResponse {
  message: string;
  devResetUrl?: string;
}

export interface NotificationSettingsDto {
  enableListingChangeEmails: boolean;
  notifyOnCreate: boolean;
  notifyOnEdit: boolean;
  notifyOnDelist: boolean;
  notifyOnRelist: boolean;
  notifyOnBulkSummary: boolean;
  recipientEmails: string;
  smtpConfigured: boolean;
}

export interface UpdateNotificationSettingsRequest {
  enableListingChangeEmails: boolean;
  notifyOnCreate: boolean;
  notifyOnEdit: boolean;
  notifyOnDelist: boolean;
  notifyOnRelist: boolean;
  notifyOnBulkSummary: boolean;
  recipientEmails?: string;
}

export interface TestEmailResponse {
  sent: boolean;
  mode: string;
  message: string;
}

export interface EbayOrderLineItemDto {
  lineItemId: string;
  legacyItemId?: string;
  sku?: string;
  title: string;
  quantity: number;
  lineTotal: number;
  currency: string;
  fulfillmentStatus: string;
  shipByDate?: string;
  ebayItemUrl?: string;
}

export interface EbayOrderDto {
  orderId: string;
  createdAt: string;
  lastModifiedAt?: string;
  fulfillmentStatus: string;
  paymentStatus: string;
  cancelState: string;
  buyerUsername: string;
  totalAmount: number;
  currency: string;
  shipToName?: string;
  shipToLocation?: string;
  shippingService?: string;
  shipByDate?: string;
  lineItems: EbayOrderLineItemDto[];
}

export interface EbayOrdersSummaryDto {
  totalOrders: number;
  needsShippingCount: number;
  shippedCount: number;
  cancelledCount: number;
  totalRevenue: number;
  currency: string;
  lookbackDays: number;
  orders: EbayOrderDto[];
}
