using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Mapping;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Tests.Mapping;

public sealed class GuidewireToSalesforceMapperTests
{
    [Theory]
    [InlineData("Draft", "Qualification")]
    [InlineData("Underwriting", "Qualification")]
    [InlineData("  underwriting  ", "Qualification")]
    [InlineData("Quoted", "Proposal/Price Quote")]
    [InlineData("Bound", "Closed Won")]
    [InlineData("Issued", "Closed Won")]
    [InlineData("Declined", "Closed Lost")]
    [InlineData("Withdrawn", "Closed Lost")]
    public void MapJobStatusToStageName_TranslatesAllCommercialStatuses(string guidewireStatus, string expectedStage)
    {
        string actual = GuidewireToSalesforceMapper.MapJobStatusToStageName(guidewireStatus);

        Assert.Equal(expectedStage, actual);
    }

    [Fact]
    public void MapJobStatusToStageName_ThrowsOnUnsupportedStatus()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GuidewireToSalesforceMapper.MapJobStatusToStageName("ArchivedLegacy"));
    }

    [Fact]
    public void MapAccount_MapsProducerCodeToBrokerAccountFields()
    {
        var source = new GwProducerCode(
            ProducerCode: "GW-AGY-1001",
            AgencyName: "Marsh & Harbor Risk Partners, LLC",
            AgencyStatus: "Active",
            Tier: "Platinum",
            StateCode: "IL",
            WrittenPremiumYtd: 14_250_500.75m,
            LastModifiedUtc: new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc));

        SalesforceAccountRecord mapped = GuidewireToSalesforceMapper.MapAccount(source);

        Assert.Equal("GW-AGY-1001", mapped.LegacyId);
        Assert.Equal("Marsh & Harbor Risk Partners, LLC", mapped.Name);
        Assert.Equal("Broker", mapped.Type);
        Assert.Equal("IL", mapped.BillingState);
        Assert.Equal(14_250_500.75m, mapped.AnnualRevenue);
    }

    [Fact]
    public void MapContact_PreservesExplicitNullsForBulkApiNullClearingAndRedactsPii()
    {
        var source = new GwProducerContact(
            ContactPublicId: "GW-CNT-5001",
            ParentProducerCode: "GW-AGY-1001",
            FirstName: "Evelyn",
            LastName: "Vance",
            Email: null,
            Phone: "312-555-0199",
            LastModifiedUtc: new DateTime(2026, 11, 20, 12, 5, 0, DateTimeKind.Utc));

        SalesforceContactRecord mapped = GuidewireToSalesforceMapper.MapContact(source);

        Assert.Equal("GW-CNT-5001", mapped.LegacyId);
        Assert.Equal("GW-AGY-1001", mapped.AccountLegacyId);
        Assert.Equal("Evelyn", mapped.FirstName);
        Assert.Equal("Vance", mapped.LastName);
        Assert.Null(mapped.Email);
        Assert.Equal("312-555-0199", mapped.Phone);

        string diagnosticJson = mapped.ToRedactedDiagnosticJson();
        Assert.DoesNotContain("Evelyn", diagnosticJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Vance", diagnosticJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("312-555-0199", diagnosticJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NULL_CLEAR", diagnosticJson, StringComparison.Ordinal);
    }

    [Fact]
    public void MapOpportunity_MapsCommercialSubmissionAndSynthesizesTitleWhenNeeded()
    {
        var source = new GwJobSubmission(
            JobNumber: "SUB-2026-00001",
            ProducerCode: "GW-AGY-1001",
            InsuredName: "Midwest Precision Stamping LLC",
            SubmissionTitle: string.Empty,
            LineOfBusiness: "Workers' Compensation",
            JobStatus: "Quoted",
            QuotedPremiumAmt: 84_500.00m,
            EffectiveDate: new DateOnly(2026, 12, 15),
            LastModifiedUtc: new DateTime(2026, 11, 20, 13, 0, 0, DateTimeKind.Utc));

        SalesforceOpportunityRecord mapped = GuidewireToSalesforceMapper.MapOpportunity(source);

        Assert.Equal("SUB-2026-00001", mapped.LegacyId);
        Assert.Equal("GW-AGY-1001", mapped.AccountLegacyId);
        Assert.Equal("Midwest Precision Stamping LLC - Workers' Compensation", mapped.Name);
        Assert.Equal("Proposal/Price Quote", mapped.StageName);
        Assert.Equal(84_500.00m, mapped.Amount);
        Assert.Equal(new DateOnly(2026, 12, 15), mapped.CloseDate);
        Assert.Equal("Workers' Compensation", mapped.Description);
    }
}
