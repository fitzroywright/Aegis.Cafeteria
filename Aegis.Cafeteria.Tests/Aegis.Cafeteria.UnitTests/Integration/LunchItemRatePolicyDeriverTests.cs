namespace Aegis.Cafeteria.UnitTests.Integration;

using Aegis.Cafeteria.Application.Integration;

public sealed class LunchItemRatePolicyDeriverTests
{
    [Fact]
    public void DefaultRatesSeparateCompanyAndEmployeeFunding()
    {
        var rates = LunchItemRatePolicyDeriver.GetRates([("FFP00", 650m), ("ffp02", 1000m)]);
        var month = new Aegis.Cafeteria.Domain.Accounts.MonthlyCreditAllocation(
            61, 2026, 12, 22, true, rates.Credit, rates.Subsidy, DateTimeOffset.UtcNow);
        Assert.Equal(22000m, month.TotalCreditLimit);
        Assert.Equal(14300m, month.SubsidyAllocation);
        Assert.Equal(7700m, month.EmployeeFundedAllocation);
    }

    [Fact]
    public void RejectsMissingDuplicateAndInconsistentPolicyRows()
    {
        Assert.Throws<InvalidOperationException>(() => LunchItemRatePolicyDeriver.GetRates([("FFP00", 650m)]));
        Assert.Throws<InvalidOperationException>(() => LunchItemRatePolicyDeriver.GetRates([("FFP02", 800m)]));
        Assert.Throws<InvalidOperationException>(() => LunchItemRatePolicyDeriver.GetRates(
            [("FFP02", 800m), ("ffp02", 900m), ("FFP00", 650m)]));
        Assert.Throws<InvalidOperationException>(() => LunchItemRatePolicyDeriver.GetRates([("FFP02", 500m), ("FFP00", 650m)]));
    }

    [Fact]
    public void Derive_UsesConfiguredCreditAndSubsidyCodes_AndExcludesAllFfpPrefixedRowsFromSaleCatalog()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CafeteriaCatalogSnapshot snapshot = LunchItemRatePolicyDeriver.Derive
        (
            [
                  new ExternalProductSnapshot(1, "FFP00", "Cafeteria Policy", 600m, 500m)
                , new ExternalProductSnapshot(2, "FFP02", "Other System Row", 800m, 100m)
                , new ExternalProductSnapshot(3, "ffptest", "Lowercase System Row", 300m, 100m)
                , new ExternalProductSnapshot(4, "LUNCH", "Lunch", 750m, 500m)
            ],
            now,
            creditLimitLunchItemCode: "FFP02",
            subsidyLunchItemCode: "FFP00"
        );

        Assert.Equal("FFP02", snapshot.CreditLimitLunchItemCode);
        Assert.Equal(800m, snapshot.CreditLimitPrice);
        Assert.Equal("FFP00", snapshot.SubsidyLunchItemCode);
        Assert.Equal(600m, snapshot.SubsidyCost);
        ExternalProductSnapshot sale = Assert.Single(snapshot.Products);
        Assert.Equal("LUNCH", sale.Code);
    }
}
