using System.Globalization;
using System.Text.Json;

namespace GuidewireSalesforceEtl.Core.Models;

public static class SalesforceEntityNames
{
    public const string Account = "Account";
    public const string Contact = "Contact";
    public const string Opportunity = "Opportunity";
    public const string ExternalIdField = "Legacy_ID__c";
}

public interface ISalesforceCsvRecord
{
    string LegacyId { get; }

    void WriteValues(string?[] buffer);

    /// <summary>
    /// Produces a strictly PII-free JSON diagnostic payload suitable for Dead-Letter Queue storage.
    /// </summary>
    string ToRedactedDiagnosticJson();
}

public sealed record SalesforceAccountRecord(
    string LegacyId,
    string Name,
    string Type,
    string BillingState,
    decimal AnnualRevenue) : ISalesforceCsvRecord
{
    public static readonly IReadOnlyList<string> Headers =
    [
        "Legacy_ID__c",
        "Name",
        "Type",
        "BillingState",
        "AnnualRevenue"
    ];

    public void WriteValues(string?[] buffer)
    {
        buffer[0] = LegacyId;
        buffer[1] = Name;
        buffer[2] = Type;
        buffer[3] = BillingState;
        buffer[4] = AnnualRevenue.ToString("F2", CultureInfo.InvariantCulture);
    }

    public string ToRedactedDiagnosticJson() =>
        JsonSerializer.Serialize(new
        {
            entity = SalesforceEntityNames.Account,
            legacyId = LegacyId,
            type = Type,
            billingState = BillingState,
            hasName = !string.IsNullOrWhiteSpace(Name),
            annualRevenue = AnnualRevenue
        });
}

public sealed record SalesforceContactRecord(
    string LegacyId,
    string AccountLegacyId,
    string? FirstName,
    string LastName,
    string? Email,
    string? Phone) : ISalesforceCsvRecord
{
    public static readonly IReadOnlyList<string> Headers =
    [
        "Legacy_ID__c",
        "Account.Legacy_ID__c",
        "FirstName",
        "LastName",
        "Email",
        "Phone"
    ];

    public void WriteValues(string?[] buffer)
    {
        buffer[0] = LegacyId;
        buffer[1] = AccountLegacyId;
        buffer[2] = FirstName;
        buffer[3] = LastName;
        buffer[4] = Email;
        buffer[5] = Phone;
    }

    public string ToRedactedDiagnosticJson() =>
        JsonSerializer.Serialize(new
        {
            entity = SalesforceEntityNames.Contact,
            legacyId = LegacyId,
            accountLegacyId = AccountLegacyId,
            hasFirstName = !string.IsNullOrWhiteSpace(FirstName),
            hasLastName = !string.IsNullOrWhiteSpace(LastName),
            emailState = Email is null ? "NULL_CLEAR" : (string.IsNullOrWhiteSpace(Email) ? "EMPTY" : "REDACTED_PRESENT"),
            phoneState = Phone is null ? "NULL_CLEAR" : (string.IsNullOrWhiteSpace(Phone) ? "EMPTY" : "REDACTED_PRESENT")
        });
}

public sealed record SalesforceOpportunityRecord(
    string LegacyId,
    string AccountLegacyId,
    string Name,
    string StageName,
    decimal Amount,
    DateOnly CloseDate,
    string Description) : ISalesforceCsvRecord
{
    public static readonly IReadOnlyList<string> Headers =
    [
        "Legacy_ID__c",
        "Account.Legacy_ID__c",
        "Name",
        "StageName",
        "Amount",
        "CloseDate",
        "Description"
    ];

    public void WriteValues(string?[] buffer)
    {
        buffer[0] = LegacyId;
        buffer[1] = AccountLegacyId;
        buffer[2] = Name;
        buffer[3] = StageName;
        buffer[4] = Amount.ToString("F2", CultureInfo.InvariantCulture);
        buffer[5] = CloseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        buffer[6] = Description;
    }

    public string ToRedactedDiagnosticJson() =>
        JsonSerializer.Serialize(new
        {
            entity = SalesforceEntityNames.Opportunity,
            legacyId = LegacyId,
            accountLegacyId = AccountLegacyId,
            hasName = !string.IsNullOrWhiteSpace(Name),
            stageName = StageName,
            amount = Amount,
            closeDate = CloseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            lineOfBusiness = Description
        });
}
