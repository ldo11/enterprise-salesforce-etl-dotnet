using GuidewireSalesforceEtl.Core.Entities;

namespace GuidewireSalesforceEtl.Infrastructure.SqlServer;

public sealed record GeneratedGuidewireDataset(
    IReadOnlyList<GwProducerCode> Agencies,
    IReadOnlyList<GwProducerContact> Contacts,
    IReadOnlyList<GwJobSubmission> Submissions,
    int IntentionalInvalidRows);

/// <summary>
/// Generates a deterministic, realistic Guidewire PolicyCenter Commercial Lines dataset
/// (300 Broker Agencies, 1,200 Producer Contacts, 2,500 Commercial Submissions),
/// including 12 intentionally invalid rows to verify partial-failure isolation and DLQ capture.
/// </summary>
public static class GuidewireSampleDataGenerator
{
    private static readonly string[] BrokeragePrefixes =
    [
        "Marsh & Harbor",
        "Gallagher Apex",
        "Aon Heartland",
        "Willis Coastal",
        "Lockton Keystone",
        "Brown & Sterling",
        "Hub Continental",
        "Acrisure Summit",
        "Amwins Specialty",
        "CRC Commercial"
    ];

    private static readonly string[] BrokerageSuffixes =
    [
        "Risk Partners, LLC",
        "Commercial Insurance Services",
        "Specialty Brokers, Inc.",
        "Underwriting Managers",
        "Insurance Advisory Group"
    ];

    private static readonly string[] AgencyStatuses = ["Active", "Active", "Active", "Preferred", "Probation"];
    private static readonly string[] Tiers = ["Platinum", "Gold", "Silver", "Standard"];
    private static readonly string[] States = ["NY", "IL", "TX", "CA", "FL", "PA", "OH", "GA", "NC", "NJ", "MA", "WA", "CO", "VA"];

    private static readonly string[] FirstNames =
    [
        "Evelyn", "Marcus", "Sophia", "Liam", "Nadia", "Devon", "Claire", "Julian",
        "Hannah", "Mateo", "Rachel", "Owen", "Priya", "Caleb", "Tessa", "Victor"
    ];

    private static readonly string[] LastNames =
    [
        "Vance", "Kowalski", "Chen", "Delgado", "O'Connor", "Patel", "Lindqvist", "Brooks",
        "Thornton", "Mercer", "Nakamura", "Alvarez", "brennan", "Gallagher", "Sutton", "Reeves"
    ];

    private static readonly string[] InsuredIndustries =
    [
        "Midwest Precision Stamping LLC",
        "Pacific Cold-Chain Logistics Inc.",
        "Great Lakes Structural Steel Corp.",
        "Apex Cloud BioHealth Systems",
        "Sunbelt Heavy Civil Contractors",
        "NorthStar FinTech Clearinghouse",
        "Keystone Regional Hospitality Group",
        "Tri-State Fleet Distribution Co.",
        "Cascade Timber & Millworks",
        "MetroGrid Electrical Utilities"
    ];

    private static readonly string[] LinesOfBusiness =
    [
        "Workers' Compensation",
        "General Liability",
        "Commercial Auto",
        "Cyber"
    ];

    private static readonly string[] JobStatuses =
    [
        "Draft",
        "Underwriting",
        "Quoted",
        "Bound",
        "Issued",
        "Declined",
        "Withdrawn"
    ];

    public static GeneratedGuidewireDataset Generate(
        int agencyCount = 300,
        int contactCount = 1200,
        int submissionCount = 2500,
        int randomSeed = 42)
    {
        var rng = new Random(randomSeed);
        var baseTimestampUtc = new DateTime(2026, 11, 15, 8, 0, 0, DateTimeKind.Utc);

        var agencies = new List<GwProducerCode>(agencyCount);
        for (int i = 1; i <= agencyCount; i++)
        {
            string code = $"GW-AGY-{1000 + i}";
            string prefix = BrokeragePrefixes[(i - 1) % BrokeragePrefixes.Length];
            string suffix = BrokerageSuffixes[(i - 1) % BrokerageSuffixes.Length];
            string agencyName = i % 25 == 0
                ? $"{prefix} \"Premier\" {suffix} #{1000 + i}"
                : $"{prefix} {suffix} #{1000 + i}";

            decimal writtenPremium = Math.Round((decimal)(rng.NextDouble() * 24_500_000 + 500_000), 2);
            DateTime modifiedUtc = baseTimestampUtc.AddMinutes(i);

            agencies.Add(new GwProducerCode(
                ProducerCode: code,
                AgencyName: agencyName,
                AgencyStatus: AgencyStatuses[rng.Next(AgencyStatuses.Length)],
                Tier: Tiers[rng.Next(Tiers.Length)],
                StateCode: States[rng.Next(States.Length)],
                WrittenPremiumYtd: writtenPremium,
                LastModifiedUtc: modifiedUtc));
        }

        // Select deterministic indices for the 12 intentionally malformed rows when counts allow:
        //   - 4 Contacts with missing LastName ("")
        //   - 4 Contacts with malformed Email ("not-a-valid-email")
        //   - 2 Submissions with unresolvable parent ProducerCode ("GW-AGY-9999")
        //   - 2 Submissions with missing InsuredName & SubmissionTitle ("")
        HashSet<int> missingLastNameContactIndices = PickIndices(contactCount, [100, 400, 700, 1000]);
        HashSet<int> malformedEmailContactIndices = PickIndices(contactCount, [200, 500, 800, 1100]);
        HashSet<int> orphanSubmissionIndices = PickIndices(submissionCount, [500, 1500]);
        HashSet<int> missingTitleSubmissionIndices = PickIndices(submissionCount, [1000, 2000]);

        int invalidRowsCreated = 0;

        var contacts = new List<GwProducerContact>(contactCount);
        for (int i = 1; i <= contactCount; i++)
        {
            string contactId = $"GW-CNT-{5000 + i}";
            string parentAgencyCode = agencies[(i - 1) % agencies.Count].ProducerCode;
            string? firstName = i % 15 == 0 ? null : FirstNames[rng.Next(FirstNames.Length)];
            string lastName = LastNames[rng.Next(LastNames.Length)];
            lastName = char.ToUpperInvariant(lastName[0]) + lastName[1..];

            // Every 10th valid contact has explicit SQL NULL email -> maps to '#N/A' in Salesforce CSV.
            string? email = i % 10 == 0
                ? null
                : $"producer.{5000 + i}@broker-network.example.com";

            string? phone = i % 12 == 0
                ? null
                : $"312-555-{(1000 + (i % 9000)):D4}";

            if (missingLastNameContactIndices.Contains(i))
            {
                lastName = string.Empty;
                invalidRowsCreated++;
            }
            else if (malformedEmailContactIndices.Contains(i))
            {
                email = "invalid-email-without-domain";
                invalidRowsCreated++;
            }

            contacts.Add(new GwProducerContact(
                ContactPublicId: contactId,
                ParentProducerCode: parentAgencyCode,
                FirstName: firstName,
                LastName: lastName,
                Email: email,
                Phone: phone,
                LastModifiedUtc: baseTimestampUtc.AddMinutes(500 + i)));
        }

        var submissions = new List<GwJobSubmission>(submissionCount);
        var baseEffectiveDate = new DateOnly(2026, 12, 1);

        for (int i = 1; i <= submissionCount; i++)
        {
            string jobNumber = $"SUB-2026-{i:D5}";
            string producerCode = agencies[(i - 1) % agencies.Count].ProducerCode;
            string lob = LinesOfBusiness[(i - 1) % LinesOfBusiness.Length];
            string insured = $"{InsuredIndustries[(i - 1) % InsuredIndustries.Length]} #{i}";
            string title = $"{insured} - {lob}";
            string jobStatus = JobStatuses[(i - 1) % JobStatuses.Length];
            decimal quotedPremium = Math.Round((decimal)(rng.NextDouble() * 490_000 + 8_500), 2);
            DateOnly effectiveDate = baseEffectiveDate.AddDays(i % 180);

            if (orphanSubmissionIndices.Contains(i))
            {
                producerCode = "GW-AGY-9999";
                invalidRowsCreated++;
            }
            else if (missingTitleSubmissionIndices.Contains(i))
            {
                insured = string.Empty;
                title = string.Empty;
                invalidRowsCreated++;
            }

            submissions.Add(new GwJobSubmission(
                JobNumber: jobNumber,
                ProducerCode: producerCode,
                InsuredName: insured,
                SubmissionTitle: title,
                LineOfBusiness: lob,
                JobStatus: jobStatus,
                QuotedPremiumAmt: quotedPremium,
                EffectiveDate: effectiveDate,
                LastModifiedUtc: baseTimestampUtc.AddMinutes(2_000 + i)));
        }

        return new GeneratedGuidewireDataset(agencies, contacts, submissions, invalidRowsCreated);
    }

    private static HashSet<int> PickIndices(int totalCount, ReadOnlySpan<int> preferredOneBasedIndices)
    {
        var result = new HashSet<int>();
        foreach (int idx in preferredOneBasedIndices)
        {
            if (idx >= 1 && idx <= totalCount)
            {
                result.Add(idx);
            }
        }

        return result;
    }
}
