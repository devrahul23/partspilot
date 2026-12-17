using System.Text;
using Microsoft.Extensions.Options;
using Relister.Application.Validators;
using Relister.Contracts.Dtos;
using Relister.Domain.Entities;
using Relister.Domain.Enums;
using Relister.Domain.Services;
using Relister.Infrastructure.Security;

namespace Relister.UnitTests;

public sealed class DomainSafetyTests
{
    [Fact]
    public void StateMachine_AllowsDocumentedForwardTransitions()
    {
        var now = DateTimeOffset.UtcNow;
        var op = new ListingOperation
        {
            OperationId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            State = OperationState.Approved
        };

        OperationStateMachine.Transition(op, OperationState.Queued, now);
        OperationStateMachine.Transition(op, OperationState.Running, now);
        OperationStateMachine.Transition(op, OperationState.Verifying, now);
        var doneEvt = OperationStateMachine.Transition(op, OperationState.Succeeded, now);

        Assert.Equal(OperationState.Succeeded, op.State);
        Assert.Equal(OperationState.Verifying, doneEvt.FromState);
    }

    [Theory]
    [InlineData(OperationState.Succeeded, OperationState.Queued)]
    [InlineData(OperationState.Failed, OperationState.Running)]
    [InlineData(OperationState.Cancelled, OperationState.Approved)]
    [InlineData(OperationState.Skipped, OperationState.Queued)]
    [InlineData(OperationState.Queued, OperationState.Succeeded)]
    public void StateMachine_RejectsIllegalAndTerminalTransitions(OperationState from, OperationState to)
    {
        var op = new ListingOperation
        {
            OperationId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            State = from
        };

        Assert.Throws<InvalidOperationTransitionException>(() =>
            OperationStateMachine.Transition(op, to, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Eligibility_BlocksMultiVariationAndStaleCsv_AndWarnsOnFitment()
    {
        var now = DateTimeOffset.UtcNow;
        var account = new EbayAccount { EbayAccountId = Guid.NewGuid(), Status = EbayAccountStatus.Active };

        var multiVar = new Listing
        {
            ListingId = Guid.NewGuid(),
            EbayItemId = "1001",
            Sku = "SKU-VAR",
            Price = 50m,
            Currency = "USD",
            Quantity = 5,
            Status = ListingStatus.Ended,
            Format = ListingFormat.MultiVariation,
            HasVariations = true,
            HasFitment = true
        };

        var multiResult = RelistEligibilityEvaluator.Evaluate(new EligibilityContext(
            multiVar, account, InventoryPolicyMode.EbayOnly, null, [], null, 24,
            false, false, false, false, now));

        Assert.False(multiResult.IsEligible);
        Assert.Contains(multiResult.Blockers, b => b.Code == "UNSUPPORTED_LISTING_FORMAT");
        Assert.Contains(multiResult.Warnings, w => w.Code == "FITMENT_PRESERVATION_CHECK");

        var validFixed = new Listing
        {
            ListingId = Guid.NewGuid(),
            EbayItemId = "1002",
            Sku = "SKU-1",
            Price = 50m,
            Currency = "USD",
            Quantity = 5,
            Status = ListingStatus.Ended,
            Format = ListingFormat.FixedPrice,
            HasVariations = false,
            HasFitment = true
        };

        var staleCsv = new InventoryCsvImport
        {
            ImportId = Guid.NewGuid(),
            Status = "Valid",
            ImportedAt = now.AddHours(-48)
        };
        var mapping = new SkuMapping { EbaySku = "SKU-1", InventorySku = "SKU-1", Status = "Active" };
        var rows = new List<InventoryCsvRow> { new() { Sku = "SKU-1", Quantity = 3 } };

        var staleResult = RelistEligibilityEvaluator.Evaluate(new EligibilityContext(
            validFixed, account, InventoryPolicyMode.FailClosedCsv, staleCsv, rows, mapping, 24,
            false, false, false, false, now));

        Assert.False(staleResult.IsEligible);
        Assert.Contains(staleResult.Blockers, b => b.Code == "CSV_STALE");
    }

    [Fact]
    public void CsvValidator_RejectsFormulaInjectionAndNegativeQty()
    {
        var badCsv = "sku,quantity\n=CMD('calc'),5\nAP-100,-2\n";
        var result = CsvSafetyValidator.ValidateAndParse(badCsv, Encoding.UTF8.GetByteCount(badCsv));

        Assert.False(result.IsValid);
        Assert.Equal(2, result.Errors.Count);
    }

    [Fact]
    public void PreviewHash_ChangesWhenQuantityOrRowVersionChanges()
    {
        var tenantId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var listingId = Guid.NewGuid();

        var h1 = PreviewHashCalculator.Compute(tenantId, accountId, listingId, "123", OperationAction.Relist, 19.99m, "USD", 5, 1, InventoryPolicyMode.EbayOnly, null);
        var h2 = PreviewHashCalculator.Compute(tenantId, accountId, listingId, "123", OperationAction.Relist, 19.99m, "USD", 4, 1, InventoryPolicyMode.EbayOnly, null);
        var h3 = PreviewHashCalculator.Compute(tenantId, accountId, listingId, "123", OperationAction.Relist, 19.99m, "USD", 5, 2, InventoryPolicyMode.EbayOnly, null);

        Assert.NotEqual(h1, h2);
        Assert.NotEqual(h1, h3);
    }

    [Fact]
    public void TokenVault_EnvelopeEncryptionRoundTripsAndSupportsRotation()
    {
        var key1 = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var key2 = Convert.ToBase64String(Enumerable.Range(10, 32).Select(i => (byte)i).ToArray());

        var vaultV1 = new AesGcmTokenVault(Options.Create(new TokenVaultOptions
        {
            CurrentKeyVersion = 1,
            Keys = new Dictionary<int, string> { [1] = key1, [2] = key2 }
        }));

        var protectedV1 = vaultV1.Protect("ebay-refresh-secret-token");
        Assert.Equal(1, protectedV1.KeyVersion);
        Assert.DoesNotContain("ebay-refresh-secret-token", protectedV1.Ciphertext);

        var vaultV2 = new AesGcmTokenVault(Options.Create(new TokenVaultOptions
        {
            CurrentKeyVersion = 2,
            Keys = new Dictionary<int, string> { [1] = key1, [2] = key2 }
        }));

        Assert.Equal("ebay-refresh-secret-token", vaultV2.Unprotect(protectedV1.Ciphertext, protectedV1.KeyVersion));
    }

    [Fact]
    public void PasswordHasher_VerifiesCorrectPasswordAndRejectsWrongOne()
    {
        var hash = PasswordHasher.Hash("StrongAutoParts!2026");
        Assert.True(PasswordHasher.Verify("StrongAutoParts!2026", hash));
        Assert.False(PasswordHasher.Verify("WrongPassword!2026", hash));
    }

    [Fact]
    public void ListingValidator_RejectsUnverifiedCondition3500_AndEnforcesUsPartsFreeReturnsRule()
    {
        var validator = new CreateListingRequestValidator();

        CreateListingRequest MakeReq(string conditionId, decimal price, string categoryId, string? returnPolicy) => new(
            Sku: "BNZ-TEST-1",
            Title: "2020 BMW 330i G20 Alternator OEM",
            Subtitle: null,
            CategoryId: categoryId,
            ConditionId: conditionId,
            ConditionDescription: null,
            Price: price,
            Currency: "USD",
            Quantity: 1,
            Description: "OEM part",
            Brand: "BMW",
            ManufacturerPartNumber: "12345",
            OemPartNumber: null,
            InterchangePartNumber: null,
            PlacementOnVehicle: null,
            UniversalFitment: false,
            Warranty: null,
            Prop65Warning: null,
            ImageUrls: ["https://cdn.example.com/part.jpg"],
            WeightLbs: null,
            PackageLengthIn: null,
            PackageWidthIn: null,
            PackageDepthIn: null,
            DispatchTimeMax: 1,
            ShippingProfileName: "Standard US Ground",
            ReturnProfileName: returnPolicy,
            PaymentProfileName: "Immediate Pay");

        // 1. Condition 3500 must be rejected (removed from verified fallback list)
        var res3500 = validator.Validate(MakeReq("3500", 149.99m, "33576", "30 Day Returns"));
        Assert.False(res3500.IsValid);

        // 2. US P&A New (1000) > $10 with non-free returns must be rejected
        var resNewBuyerPays = validator.Validate(MakeReq("1000", 54.99m, "33564", "30 Day Buyer Pays Returns"));
        Assert.False(resNewBuyerPays.IsValid);

        // 3. US P&A New other (1500) > $10 with No Returns must be rejected
        var resNewOtherNoRet = validator.Validate(MakeReq("1500", 25.00m, "33564", "No Returns"));
        Assert.False(resNewOtherNoRet.IsValid);

        // 4. US P&A New (1000) > $10 with 30 Day Free Returns is compliant
        var resNewFree = validator.Validate(MakeReq("1000", 54.99m, "33564", "30 Day Free Returns"));
        Assert.True(resNewFree.IsValid);

        // 5. Used (3000) is exempt from mandatory free returns
        var resUsed = validator.Validate(MakeReq("3000", 149.99m, "33576", "30 Day Buyer Pays Returns"));
        Assert.True(resUsed.IsValid);

        // 6. New (1000) priced <= $10 is exempt
        var resUnder10 = validator.Validate(MakeReq("1000", 9.99m, "33564", "No Returns"));
        Assert.True(resUnder10.IsValid);

        // 7. Exempt heavy/freight category (33727 Transmissions) is exempt
        var resTransmission = validator.Validate(MakeReq("1000", 899.00m, "33727", "No Returns"));
        Assert.True(resTransmission.IsValid);
    }
}
