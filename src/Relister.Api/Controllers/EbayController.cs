using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Relister.Application.Abstractions;
using Relister.Application.Services;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Integrations.Ebay;

namespace Relister.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/ebay")]
public sealed class EbayController : ControllerBase
{
    private const string OAuthStateCookie = "ebay_oauth_state";
    private readonly ITenantContext _tenant;
    private readonly IRelisterRepository _repo;
    private readonly IEbayListingOperations _ebay;
    private readonly EbayMetadataCacheService _metadataCache;
    private readonly EbayIntegrationOptions _ebayOptions;
    private readonly ITokenVault _vault;
    private readonly IClock _clock;
    private readonly IHttpClientFactory _httpClientFactory;

    public EbayController(
        ITenantContext tenant,
        IRelisterRepository repo,
        IEbayListingOperations ebay,
        EbayMetadataCacheService metadataCache,
        IOptions<EbayIntegrationOptions> ebayOptions,
        ITokenVault vault,
        IClock clock,
        IHttpClientFactory httpClientFactory)
    {
        _tenant = tenant;
        _repo = repo;
        _ebay = ebay;
        _metadataCache = metadataCache;
        _ebayOptions = ebayOptions.Value;
        _vault = vault;
        _clock = clock;
        _httpClientFactory = httpClientFactory;
    }

    [HttpGet("connect")]
    public ActionResult<EbayConnectUrlResponse> Connect([FromQuery] string? redirectUri = null)
    {
        var state = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        Response.Cookies.Append(OAuthStateCookie, state, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = TimeSpan.FromMinutes(10)
        });

        var callback = string.IsNullOrWhiteSpace(redirectUri)
            ? $"{Request.Scheme}://{Request.Host}/api/v1/ebay/callback"
            : redirectUri;
        var url = _ebay.BuildAuthorizationUrl(state, callback);
        return Ok(new EbayConnectUrlResponse(url, state));
    }

    [HttpGet("callback")]
    public async Task<ActionResult<EbayAccountDto>> Callback(
        [FromQuery] string code,
        [FromQuery] string state,
        [FromQuery] string? redirectUri = null,
        CancellationToken ct = default)
    {
        if (!Request.Cookies.TryGetValue(OAuthStateCookie, out var expectedState) ||
            !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(expectedState ?? string.Empty),
                System.Text.Encoding.UTF8.GetBytes(state ?? string.Empty)))
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "INVALID_OAUTH_STATE", Detail = "OAuth state verification failed." });
        }

        Response.Cookies.Delete(OAuthStateCookie);

        var callback = string.IsNullOrWhiteSpace(redirectUri)
            ? $"{Request.Scheme}://{Request.Host}/api/v1/ebay/callback"
            : redirectUri;

        var tokenResult = await _ebay.ExchangeAuthorizationCodeAsync(code, callback, ct);

        // Enforce 1 active workspace per eBay seller store to prevent conflicting writes, double syncs, and cap bypass.
        var existingOther = await _repo.FindActiveEbayAccountInOtherTenantAsync(
            _tenant.TenantId!.Value,
            tokenResult.EbayUserId,
            ct);
        if (existingOther is not null)
        {
            return Conflict(new ProblemDetails
            {
                Status = 409,
                Title = "EBAY_ACCOUNT_ALREADY_CONNECTED",
                Detail = $"eBay seller account '{tokenResult.EbayUserId}' is already connected to another workspace. Ask that workspace owner to add you under Settings -> Team Members, or disconnect it from the other workspace first."
            });
        }

        var encrypted = _vault.Protect(tokenResult.RefreshToken);
        var now = _clock.UtcNow;

        var account = new EbayAccount
        {
            EbayAccountId = Guid.NewGuid(),
            TenantId = _tenant.TenantId!.Value,
            EbayUserId = tokenResult.EbayUserId,
            EncryptedRefreshToken = encrypted.Ciphertext,
            KeyVersion = encrypted.KeyVersion,
            Scopes = tokenResult.Scopes,
            Status = EbayAccountStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };

        var audit = new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = _tenant.TenantId.Value,
            UserId = _tenant.UserId,
            Action = "EbayAccountConnected",
            EntityType = "EbayAccount",
            EntityId = account.EbayAccountId.ToString("N"),
            At = now
        };

        await _repo.UpsertEbayAccountAsync(account, audit, ct);
        return Ok(new EbayAccountDto(account.EbayAccountId, account.EbayUserId, account.Status, account.Scopes, account.LastSyncAt));
    }

    [HttpGet("environment")]
    public ActionResult<EbayEnvironmentDto> GetEnvironment()
    {
        var feedAvailable = _ebayOptions.IsProduction || _ebayOptions.UseMock;
        var summary = _ebayOptions.UseMock
            ? "Mock Mode — simulated eBay API & Sell Feed"
            : _ebayOptions.IsProduction
                ? "Production eBay — 25-item Bulk Inventory API + FX_LISTING Feed API (150k lines / 14.9 MB)"
                : "Sandbox eBay — 25-item Bulk Inventory API + 10-way concurrent worker (FX_LISTING is Production-only)";

        return Ok(new EbayEnvironmentDto(
            _ebayOptions.Environment,
            _ebayOptions.IsProduction,
            _ebayOptions.UseMock,
            feedAvailable,
            summary));
    }

    [HttpGet("account")]
    public async Task<ActionResult<EbayAccountDto>> GetAccount(CancellationToken ct)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(_tenant.TenantId!.Value, ct);
        if (account is null) return NotFound();

        return Ok(new EbayAccountDto(account.EbayAccountId, account.EbayUserId, account.Status, account.Scopes, account.LastSyncAt));
    }

    [HttpGet("orders")]
    public async Task<ActionResult<EbayOrdersSummaryDto>> GetOrders(
        [FromServices] ListingSyncService syncService,
        [FromQuery] int days = 30,
        CancellationToken ct = default)
    {
        var summary = await syncService.GetRecentOrdersAsync(_tenant.TenantId!.Value, days, ct);
        return Ok(summary);
    }

    [HttpGet("policies")]
    public async Task<ActionResult<EbayBusinessPoliciesResult>> GetPolicies(
        [FromQuery] string marketplaceId = "EBAY_US",
        CancellationToken ct = default)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(_tenant.TenantId!.Value, ct);
        if (account is null || account.Status != EbayAccountStatus.Active)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EBAY_NOT_CONNECTED", Detail = "Connect an active eBay seller account first." });
        }

        // Sell Account Business Policies for US Motors listings live under EBAY_US
        var policyMarketplace = string.Equals(marketplaceId, "EBAY_MOTORS_US", StringComparison.OrdinalIgnoreCase)
            || string.Equals(marketplaceId, "EBAY_MOTORS", StringComparison.OrdinalIgnoreCase)
            ? "EBAY_US"
            : marketplaceId;

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokens = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var policies = await _ebay.GetBusinessPoliciesAsync(tokens.AccessToken, policyMarketplace, ct);
        return Ok(policies);
    }

    [HttpPost("bootstrap-seller")]
    public async Task<ActionResult<EbaySellerBootstrapResult>> BootstrapSeller(CancellationToken ct = default)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(_tenant.TenantId!.Value, ct);
        if (account is null || account.Status != EbayAccountStatus.Active)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EBAY_NOT_CONNECTED", Detail = "Connect an active eBay seller account first." });
        }

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokens = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var result = await _ebay.EnsureSellerSetupAsync(tokens.AccessToken, ct);
        return Ok(result);
    }

    [HttpGet("metadata/conditions")]
    public async Task<ActionResult<EbayCategoryConditionPolicy>> GetCategoryConditions(
        [FromQuery] string categoryId,
        [FromQuery] string marketplaceId = "EBAY_MOTORS_US",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(categoryId))
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "CATEGORY_REQUIRED", Detail = "categoryId is required." });
        }

        var policy = await _metadataCache.GetCategoryConditionPolicyCachedAsync(
            _tenant.TenantId!.Value,
            marketplaceId,
            categoryId,
            _ebayOptions.Limits.ConditionPolicyCacheTtlHours,
            ct);
        return Ok(policy);
    }

    [HttpGet("fitment/values")]
    public async Task<ActionResult<EbayCompatibilityValuesResult>> GetFitmentValues(
        [FromQuery] string categoryId,
        [FromQuery] string property = "Make",
        [FromQuery] string? year = null,
        [FromQuery] string? make = null,
        [FromQuery] string? model = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(categoryId))
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "CATEGORY_REQUIRED", Detail = "categoryId is required." });
        }

        var filter = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(year)) filter["Year"] = year.Trim();
        if (!string.IsNullOrWhiteSpace(make)) filter["Make"] = make.Trim();
        if (!string.IsNullOrWhiteSpace(model)) filter["Model"] = model.Trim();

        var values = await _metadataCache.GetFitmentValuesCachedAsync(
            _tenant.TenantId!.Value,
            categoryId,
            property,
            filter,
            _ebayOptions.Limits.FitmentCacheTtlHours,
            ct);
        return Ok(values);
    }

    [HttpGet("rate-limits")]
    public async Task<ActionResult<IReadOnlyList<EbayRateLimitEntry>>> GetRateLimits(
        [FromQuery] string? apiName = null,
        CancellationToken ct = default)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(_tenant.TenantId!.Value, ct);
        if (account is null || account.Status != EbayAccountStatus.Active || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
        {
            return Ok(Array.Empty<EbayRateLimitEntry>());
        }

        try
        {
            var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
            var tokens = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
            var limits = await _ebay.GetRateLimitsAsync(tokens.AccessToken, apiName, ct);
            return Ok(limits);
        }
        catch
        {
            return Ok(Array.Empty<EbayRateLimitEntry>());
        }
    }

    [HttpGet("categories/suggest")]
    public async Task<ActionResult<IReadOnlyList<EbayCategorySuggestion>>> SuggestCategories(
        [FromQuery] string q,
        [FromQuery] string treeId = "100",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "QUERY_REQUIRED", Detail = "Query parameter 'q' is required." });
        }

        var account = await _repo.GetPrimaryEbayAccountAsync(_tenant.TenantId!.Value, ct);
        if (account is null || account.Status != EbayAccountStatus.Active)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EBAY_NOT_CONNECTED", Detail = "Connect an active eBay seller account first." });
        }

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokens = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var suggestions = await _ebay.GetCategorySuggestionsAsync(tokens.AccessToken, q.Trim(), treeId, ct);
        return Ok(suggestions);
    }

    [HttpGet("categories/{categoryId}/aspects")]
    public async Task<ActionResult<IReadOnlyList<EbayCategoryAspect>>> GetCategoryAspects(
        string categoryId,
        [FromQuery] string treeId = "100",
        CancellationToken ct = default)
    {
        var account = await _repo.GetPrimaryEbayAccountAsync(_tenant.TenantId!.Value, ct);
        if (account is null || account.Status != EbayAccountStatus.Active)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "EBAY_NOT_CONNECTED", Detail = "Connect an active eBay seller account first." });
        }

        var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
        var tokens = await _ebay.RefreshAccessTokenAsync(refreshToken, ct);
        var aspects = await _ebay.GetItemAspectsForCategoryAsync(tokens.AccessToken, treeId, categoryId, ct);
        return Ok(aspects);
    }

    /// <summary>
    /// Decodes a 17-character US donor vehicle VIN via the official free NHTSA vPIC API
    /// to auto-fill Year, Make, Model, Trim, Engine, and Fitment for dismantled auto parts.
    /// </summary>
    [HttpGet("vin/{vin}")]
    public async Task<ActionResult<VinDecodeResultDto>> DecodeVin(string vin, CancellationToken ct = default)
    {
        var normalized = (vin ?? string.Empty).Trim().ToUpperInvariant();
        if (!Regex.IsMatch(normalized, "^[A-HJ-NPR-Z0-9]{17}$"))
        {
            return BadRequest(new ProblemDetails
            {
                Status = 400,
                Title = "INVALID_VIN",
                Detail = "Enter a valid 17-character VIN (letters A-Z excluding I, O, Q and digits 0-9)."
            });
        }

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            var url = $"https://vpic.nhtsa.dot.gov/api/vehicles/decodevinvalues/{Uri.EscapeDataString(normalized)}?format=json";
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return StatusCode(502, new ProblemDetails
                {
                    Status = 502,
                    Title = "VIN_DECODE_UNAVAILABLE",
                    Detail = "NHTSA VIN decoder service returned an unexpected error. Try again shortly."
                });
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("Results", out var results)
                || results.ValueKind != JsonValueKind.Array
                || results.GetArrayLength() == 0)
            {
                return NotFound(new ProblemDetails { Status = 404, Title = "VIN_NOT_FOUND", Detail = "No vehicle data found for that VIN." });
            }

            var r = results[0];
            string? Get(string prop)
            {
                if (!r.TryGetProperty(prop, out var el)) return null;
                var val = el.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(val) || val.Equals("Not Applicable", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : val;
            }

            var year = Get("ModelYear");
            var make = FormatVehicleMake(Get("Make"));
            var model = Get("Model");
            var trim = Get("Trim") ?? Get("Series");
            var bodyClass = Get("BodyClass");
            var driveType = Get("DriveType");

            var engineParts = new List<string>();
            var dispL = Get("DisplacementL");
            if (!string.IsNullOrWhiteSpace(dispL) && decimal.TryParse(dispL, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var liters))
            {
                engineParts.Add($"{liters:0.0}L");
            }
            var cyl = Get("EngineCylinders");
            if (!string.IsNullOrWhiteSpace(cyl)) engineParts.Add($"{cyl}-Cyl");
            var fuel = Get("FuelTypePrimary");
            if (!string.IsNullOrWhiteSpace(fuel)) engineParts.Add(fuel);
            var turbo = Get("Turbo");
            if (string.Equals(turbo, "Yes", StringComparison.OrdinalIgnoreCase)) engineParts.Add("Turbo");
            var engine = engineParts.Count > 0 ? string.Join(" ", engineParts) : Get("EngineModel");

            var summaryParts = new[] { year, make, model, trim, engine }.Where(s => !string.IsNullOrWhiteSpace(s));
            var summary = string.Join(" ", summaryParts);
            if (string.IsNullOrWhiteSpace(summary))
            {
                return NotFound(new ProblemDetails { Status = 404, Title = "VIN_NOT_DECODED", Detail = "VIN did not decode to a recognized vehicle." });
            }

            return Ok(new VinDecodeResultDto(
                normalized,
                year,
                make,
                model,
                trim,
                engine,
                bodyClass,
                driveType,
                summary));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return StatusCode(504, new ProblemDetails
            {
                Status = 504,
                Title = "VIN_DECODE_TIMEOUT",
                Detail = "Timed out contacting NHTSA VIN decoder service."
            });
        }
    }

    private static string? FormatVehicleMake(string? rawMake)
    {
        if (string.IsNullOrWhiteSpace(rawMake)) return null;
        return rawMake.ToUpperInvariant() switch
        {
            "BMW" => "BMW",
            "GMC" => "GMC",
            "RAM" => "Ram",
            "MERCEDES-BENZ" => "Mercedes-Benz",
            "LAND ROVER" => "Land Rover",
            "ALFA ROMEO" => "Alfa Romeo",
            "ASTON MARTIN" => "Aston Martin",
            "ROLLS-ROYCE" => "Rolls-Royce",
            _ => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(rawMake.ToLowerInvariant())
        };
    }

    [HttpDelete("account")]
    public async Task<IActionResult> Disconnect(CancellationToken ct)
    {
        var tenantId = _tenant.TenantId!.Value;
        var account = await _repo.GetPrimaryEbayAccountAsync(tenantId, ct);
        if (account is null) return NoContent();

        try
        {
            var refreshToken = _vault.Unprotect(account.EncryptedRefreshToken, account.KeyVersion);
            await _ebay.RevokeTokenAsync(refreshToken, ct);
        }
        catch
        {
            // Continue disconnecting locally even if remote revoke fails
        }

        var now = _clock.UtcNow;
        account.Status = EbayAccountStatus.Disconnected;
        account.EncryptedRefreshToken = string.Empty;
        account.UpdatedAt = now;

        var audit = new AuditLog
        {
            AuditLogId = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = _tenant.UserId,
            Action = "EbayAccountDisconnected",
            EntityType = "EbayAccount",
            EntityId = account.EbayAccountId.ToString("N"),
            At = now
        };

        await _repo.UpsertEbayAccountAsync(account, audit, ct);
        return NoContent();
    }
}
