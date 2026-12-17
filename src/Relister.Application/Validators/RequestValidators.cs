using FluentValidation;
using Relister.Contracts.Dtos;

namespace Relister.Application.Validators;

public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(320);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8).MaximumLength(256);
    }
}

public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.WorkspaceName).NotEmpty().MinimumLength(2).MaximumLength(100);
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(320);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8).MaximumLength(256);
        RuleFor(x => x.InviteCode).MaximumLength(128);
    }
}

public sealed class RelistApprovalRequestValidator : AbstractValidator<RelistApprovalRequest>
{
    public RelistApprovalRequestValidator()
    {
        RuleFor(x => x.PreviewHash)
            .NotEmpty()
            .Length(64)
            .Matches("^[0-9a-fA-F]{64}$")
            .WithMessage("PreviewHash must be a valid 64-character SHA-256 hex string.");
        RuleFor(x => x.Notes).MaximumLength(500);
    }
}

public sealed class UpdateSkuMappingRequestValidator : AbstractValidator<UpdateSkuMappingRequest>
{
    public UpdateSkuMappingRequestValidator()
    {
        RuleFor(x => x.InventorySku).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Status)
            .NotEmpty()
            .Must(s => s is "Active" or "Inactive")
            .WithMessage("Status must be 'Active' or 'Inactive'.");
    }
}

public sealed class DeleteAccountRequestValidator : AbstractValidator<DeleteAccountRequest>
{
    public DeleteAccountRequestValidator()
    {
        RuleFor(x => x.Password).NotEmpty().MaximumLength(256);
    }
}

public sealed class AddTeamMemberRequestValidator : AbstractValidator<AddTeamMemberRequest>
{
    public AddTeamMemberRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(320);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8).MaximumLength(256);
        RuleFor(x => x.Role)
            .NotEmpty()
            .Must(r => r is "Owner" or "Operator")
            .WithMessage("Role must be 'Owner' or 'Operator'.");
    }
}

public sealed class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(320);
    }
}

public sealed class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.Token).NotEmpty().MinimumLength(16).MaximumLength(256);
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8).MaximumLength(256);
    }
}

public sealed class ChangePasswordRequestValidator : AbstractValidator<ChangePasswordRequest>
{
    public ChangePasswordRequestValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty().MaximumLength(256);
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8).MaximumLength(256);
    }
}

public sealed class ChangeEmailRequestValidator : AbstractValidator<ChangeEmailRequest>
{
    public ChangeEmailRequestValidator()
    {
        RuleFor(x => x.NewEmail).NotEmpty().EmailAddress().MaximumLength(320);
        RuleFor(x => x.CurrentPassword).NotEmpty().MaximumLength(256);
    }
}

public sealed class OwnerResetMemberPasswordRequestValidator : AbstractValidator<OwnerResetMemberPasswordRequest>
{
    public OwnerResetMemberPasswordRequestValidator()
    {
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8).MaximumLength(256);
    }
}

public static class EbayPartsReturnsPolicyRule
{
    // Verified official fallback condition IDs when per-category Metadata API getItemConditionPolicies is not yet cached.
    // Note: 3500 removed because it is not confirmed on official developer.ebay.com Motors P&A condition tables.
    public static readonly HashSet<string> FallbackValidConditions = ["1000", "1500", "2000", "2500", "3000", "7000"];

    // Official eBay US P&A mandatory 30+ day free-returns exemptions (freight/heavy assemblies & wheels/tires).
    private static readonly HashSet<string> ExemptHeavyOrFreightCategories =
    [
        "33615",  // Complete Engines
        "33727",  // Automatic & Manual Transmissions
        "179680", // Wheels, Tires & Parts
        "66471",  // Tires
        "66473",  // Wheels
        "66475"   // Wheel & Tire Packages
    ];

    public static bool RequiresFree30DayReturns(string? conditionId, decimal price, string? categoryId)
    {
        if (conditionId is not ("1000" or "1500")) return false; // Used (3000), Refurbished, For Parts (7000) are exempt
        if (price <= 10.00m) return false;                       // <= $10 USD (excluding shipping) is exempt
        if (!string.IsNullOrWhiteSpace(categoryId) && ExemptHeavyOrFreightCategories.Contains(categoryId.Trim())) return false;
        return true;
    }

    public static bool IsReturnProfileCompliant(string? returnProfileName, string? conditionId, decimal price, string? categoryId)
    {
        if (!RequiresFree30DayReturns(conditionId, price, categoryId)) return true;
        if (string.IsNullOrWhiteSpace(returnProfileName)) return true; // Defer to seller's eBay Business Policy if omitted in quick form

        var normalized = returnProfileName.Trim().ToLowerInvariant();
        if (normalized.Contains("no return") || normalized.Contains("buyer pays") || normalized.Contains("14 day"))
        {
            return false;
        }

        // Require explicit "free" and 30+ day indicator when naming a return policy for New/New other US P&A > $10
        return normalized.Contains("free") && (normalized.Contains("30") || normalized.Contains("60"));
    }
}

public sealed class CreateListingRequestValidator : AbstractValidator<CreateListingRequest>
{
    public CreateListingRequestValidator()
    {
        RuleFor(x => x.Sku).NotEmpty().MaximumLength(50)
            .Must(s => !Relister.Domain.Services.CsvSafetyValidator.IsPotentialFormula(s))
            .WithMessage("SKU cannot start with spreadsheet formula characters.");
        RuleFor(x => x.Title).NotEmpty().MaximumLength(80);
        RuleFor(x => x.Subtitle).MaximumLength(55);
        RuleFor(x => x.CategoryId).NotEmpty().MaximumLength(32);
        RuleFor(x => x.ConditionId).NotEmpty().Must(c => EbayPartsReturnsPolicyRule.FallbackValidConditions.Contains(c))
            .WithMessage("ConditionId must be a verified eBay condition code (1000, 1500, 2000, 2500, 3000, 7000) or confirmed by Metadata API getItemConditionPolicies.");
        RuleFor(x => x.Price).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().MaximumLength(10);
        RuleFor(x => x.Quantity).GreaterThan(0);
        RuleFor(x => x.Brand).NotEmpty().MaximumLength(65);
        RuleFor(x => x)
            .Must(x => EbayPartsReturnsPolicyRule.IsReturnProfileCompliant(x.ReturnProfileName, x.ConditionId, x.Price, x.CategoryId))
            .WithMessage("US Parts & Accessories listings in New (1000) or New other (1500) condition priced over $10 require a 30+ day free returns policy (Used condition 3000 is exempt).");
        RuleFor(x => x.ImageUrls)
            .NotEmpty().WithMessage("At least 1 HTTPS image URL is required.")
            .Must(urls => urls.Count <= 24).WithMessage("Maximum 24 images allowed per listing.");
        RuleForEach(x => x.ImageUrls).Must(IsSafeHttpsUrl)
            .WithMessage("Each image URL must be a public HTTPS URL (no localhost or private IPs).");
    }

    private static bool IsSafeHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        var host = uri.Host.ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" || host.StartsWith("169.254.") || host.StartsWith("10.") || host.StartsWith("192.168."))
            return false;
        return !url.Any(char.IsWhiteSpace);
    }
}

public sealed class UpdateListingRequestValidator : AbstractValidator<UpdateListingRequest>
{
    public UpdateListingRequestValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(80);
        RuleFor(x => x.Subtitle).MaximumLength(55);
        RuleFor(x => x.Price).GreaterThan(0);
        RuleFor(x => x.Quantity).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Sku).MaximumLength(50)
            .Must(s => string.IsNullOrEmpty(s) || !Relister.Domain.Services.CsvSafetyValidator.IsPotentialFormula(s))
            .WithMessage("SKU cannot start with spreadsheet formula characters.");
        RuleFor(x => x.CategoryId).MaximumLength(32);
        RuleFor(x => x.ConditionId)
            .Must(c => string.IsNullOrEmpty(c) || EbayPartsReturnsPolicyRule.FallbackValidConditions.Contains(c))
            .WithMessage("ConditionId must be a verified eBay condition code (1000, 1500, 2000, 2500, 3000, 7000) or confirmed by Metadata API getItemConditionPolicies.");
        RuleFor(x => x)
            .Must(x => EbayPartsReturnsPolicyRule.IsReturnProfileCompliant(x.ReturnProfileName, x.ConditionId, x.Price, x.CategoryId))
            .WithMessage("US Parts & Accessories listings in New (1000) or New other (1500) condition priced over $10 require a 30+ day free returns policy (Used condition 3000 is exempt).");
        RuleFor(x => x.ImageUrls)
            .Must(urls => urls is null || urls.Count <= 24)
            .WithMessage("Maximum 24 images allowed per listing.");
        RuleForEach(x => x.ImageUrls)
            .Must(IsSafeHttpsUrl)
            .When(x => x.ImageUrls is not null)
            .WithMessage("Each image URL must be a public HTTPS URL (no localhost or private IPs).");
    }

    private static bool IsSafeHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        var host = uri.Host.ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" || host.StartsWith("169.254.") || host.StartsWith("10.") || host.StartsWith("192.168."))
            return false;
        return !url.Any(char.IsWhiteSpace);
    }
}

public sealed class BulkPriceUpdateRequestValidator : AbstractValidator<BulkPriceUpdateRequest>
{
    public BulkPriceUpdateRequestValidator()
    {
        RuleFor(x => x.ListingIds).NotEmpty().Must(ids => ids.Count <= 500)
            .WithMessage("Select between 1 and 500 listings per bulk price batch.");
        RuleFor(x => x.Mode).NotEmpty().Must(m => m is "Percent" or "FixedDelta" or "SetExact")
            .WithMessage("Mode must be Percent, FixedDelta, or SetExact.");
        RuleFor(x => x.Value).GreaterThan(0).When(x => x.Mode == "SetExact")
            .WithMessage("Exact price must be greater than 0.");
        RuleFor(x => x.Value).InclusiveBetween(-90, 500).When(x => x.Mode == "Percent")
            .WithMessage("Percent change must be between -90% and +500%.");
    }
}

public sealed class BulkStockUpdateRequestValidator : AbstractValidator<BulkStockUpdateRequest>
{
    public BulkStockUpdateRequestValidator()
    {
        RuleFor(x => x.ListingIds).NotEmpty().Must(ids => ids.Count <= 500)
            .WithMessage("Select between 1 and 500 listings per bulk stock batch.");
        RuleFor(x => x.Mode).NotEmpty().Must(m => m is "SetExact" or "Delta")
            .WithMessage("Mode must be SetExact or Delta.");
        RuleFor(x => x.Value).GreaterThanOrEqualTo(0).When(x => x.Mode == "SetExact")
            .WithMessage("Exact stock quantity cannot be negative.");
    }
}

public sealed class BulkDelistRequestValidator : AbstractValidator<BulkDelistRequest>
{
    public BulkDelistRequestValidator()
    {
        RuleFor(x => x.ListingIds).NotEmpty().Must(ids => ids.Count <= 500)
            .WithMessage("Select between 1 and 500 listings per bulk delist batch.");
        RuleFor(x => x.Reason).MaximumLength(64);
    }
}

public sealed class UpdateSafetyLimitsRequestValidator : AbstractValidator<UpdateSafetyLimitsRequest>
{
    public UpdateSafetyLimitsRequestValidator()
    {
        RuleFor(x => x.DailyCreateCap).InclusiveBetween(1, 50000);
        RuleFor(x => x.DailyReviseCap).InclusiveBetween(1, 100000);
        RuleFor(x => x.DailyRelistCap).InclusiveBetween(1, 50000);
        RuleFor(x => x.DailyDelistCap).InclusiveBetween(1, 50000);
        RuleFor(x => x.CsvMaxAgeHours).InclusiveBetween(1, 720);
    }
}
