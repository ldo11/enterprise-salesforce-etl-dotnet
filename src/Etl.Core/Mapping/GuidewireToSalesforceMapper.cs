using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Core.Mapping;

/// <summary>
/// Pure, deterministic domain mapper translating Guidewire PolicyCenter ODS records
/// into standard Salesforce Bulk API 2.0 DTOs keyed by Legacy_ID__c.
/// </summary>
public static class GuidewireToSalesforceMapper
{
    public const string DefaultAccountType = "Broker";

    public static SalesforceAccountRecord MapAccount(GwProducerCode source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new SalesforceAccountRecord(
            LegacyId: source.ProducerCode.Trim(),
            Name: source.AgencyName.Trim(),
            Type: MapAgencyType(source.AgencyStatus, source.Tier),
            BillingState: source.StateCode.Trim(),
            AnnualRevenue: source.WrittenPremiumYtd);
    }

    public static SalesforceContactRecord MapContact(GwProducerContact source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // Preserve explicit SQL NULL on nullable fields so the CSV writer emits '#N/A',
        // instructing Salesforce Bulk API 2.0 Upsert to clear previously stored field values.
        return new SalesforceContactRecord(
            LegacyId: source.ContactPublicId.Trim(),
            AccountLegacyId: source.ParentProducerCode.Trim(),
            FirstName: source.FirstName?.Trim(),
            LastName: source.LastName.Trim(),
            Email: source.Email?.Trim(),
            Phone: source.Phone?.Trim());
    }

    public static SalesforceOpportunityRecord MapOpportunity(GwJobSubmission source)
    {
        ArgumentNullException.ThrowIfNull(source);

        string resolvedTitle = !string.IsNullOrWhiteSpace(source.SubmissionTitle)
            ? source.SubmissionTitle.Trim()
            : (!string.IsNullOrWhiteSpace(source.InsuredName)
                ? $"{source.InsuredName.Trim()} - {source.LineOfBusiness.Trim()}"
                : string.Empty);

        return new SalesforceOpportunityRecord(
            LegacyId: source.JobNumber.Trim(),
            AccountLegacyId: source.ProducerCode.Trim(),
            Name: resolvedTitle,
            StageName: MapJobStatusToStageName(source.JobStatus),
            Amount: source.QuotedPremiumAmt,
            CloseDate: source.EffectiveDate,
            Description: source.LineOfBusiness.Trim());
    }

    public static string MapAgencyType(string? agencyStatus, string? tier)
    {
        // Guidewire Commercial P&C distribution agencies synchronize to Salesforce Account.Type = 'Broker'.
        _ = agencyStatus;
        _ = tier;
        return DefaultAccountType;
    }

    public static string MapJobStatusToStageName(string jobStatus)
    {
        if (string.IsNullOrWhiteSpace(jobStatus))
        {
            throw new ArgumentException("Guidewire JobStatus cannot be null or whitespace.", nameof(jobStatus));
        }

        return jobStatus.Trim().ToUpperInvariant() switch
        {
            "DRAFT" or "UNDERWRITING" => "Qualification",
            "QUOTED" => "Proposal/Price Quote",
            "BOUND" or "ISSUED" => "Closed Won",
            "DECLINED" or "WITHDRAWN" => "Closed Lost",
            _ => throw new ArgumentOutOfRangeException(
                nameof(jobStatus),
                jobStatus,
                $"Unsupported Guidewire PolicyCenter JobStatus '{jobStatus}'.")
        };
    }
}
