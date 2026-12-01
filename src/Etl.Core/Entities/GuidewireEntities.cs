namespace GuidewireSalesforceEtl.Core.Entities;

/// <summary>
/// Represents a row from dbo.gw_pc_producercode (Commercial Broker Agencies).
/// </summary>
public sealed record GwProducerCode(
    string ProducerCode,
    string AgencyName,
    string AgencyStatus,
    string Tier,
    string StateCode,
    decimal WrittenPremiumYtd,
    DateTime LastModifiedUtc);

/// <summary>
/// Represents a row from dbo.gw_pc_producer_contact (Agency Producers and Underwriters).
/// </summary>
public sealed record GwProducerContact(
    string ContactPublicId,
    string ParentProducerCode,
    string? FirstName,
    string LastName,
    string? Email,
    string? Phone,
    DateTime LastModifiedUtc);

/// <summary>
/// Represents a row from dbo.gw_pc_job_submission (Commercial P&amp;C Submissions and Renewals).
/// </summary>
public sealed record GwJobSubmission(
    string JobNumber,
    string ProducerCode,
    string InsuredName,
    string SubmissionTitle,
    string LineOfBusiness,
    string JobStatus,
    decimal QuotedPremiumAmt,
    DateOnly EffectiveDate,
    DateTime LastModifiedUtc);
