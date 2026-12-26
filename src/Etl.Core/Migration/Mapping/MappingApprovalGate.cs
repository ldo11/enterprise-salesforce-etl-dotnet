using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

/// <summary>
/// Cryptographic human-approval lock for <c>mapping.yaml</c> (R-01 / Non-Negotiable Condition #2).
/// Computes a canonical line-oriented UTF-8 SHA-256 digest of the mapping specification with the
/// <c>approval</c> block stripped so any post-approval edit invalidates execution until re-approved.
/// </summary>
public static class MappingApprovalGate
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string BuildCanonicalSpecText(MigrationMappingSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MappingYamlSerializer.NormalizeNullCollections(spec);

        var sb = new StringBuilder(2048);
        AppendKv(sb, "schemaVersion", (spec.SchemaVersion ?? string.Empty).Trim());
        AppendKv(sb, "migrationId", (spec.MigrationId ?? string.Empty).Trim());
        AppendKv(sb, "description", string.IsNullOrWhiteSpace(spec.Description) ? string.Empty : spec.Description.Trim());
        AppendKv(sb, "source.provider", (spec.Source.Provider ?? string.Empty).Trim().ToLowerInvariant());
        AppendKv(sb, "source.timezone", (spec.Source.Timezone ?? "UTC").Trim());
        AppendKv(sb, "target.apiVersion", (spec.Target.ApiVersion ?? "v60.0").Trim());
        AppendKv(sb, "target.operation", (spec.Target.Operation ?? "upsert").Trim().ToLowerInvariant());
        AppendKv(sb, "target.externalIdField", (spec.Target.ExternalIdField ?? string.Empty).Trim());
        AppendKv(sb, "target.allowCustomObjects", BoolText(spec.Target.AllowCustomObjects));
        AppendKv(sb, "target.duplicateExternalIdPolicy", (spec.Target.DuplicateExternalIdPolicy ?? "fail").Trim().ToLowerInvariant());
        AppendKv(sb, "entities.count", spec.Entities.Count.ToString(CultureInfo.InvariantCulture));

        for (int i = 0; i < spec.Entities.Count; i++)
        {
            EntityMappingSpec e = spec.Entities[i];
            string ep = string.Create(CultureInfo.InvariantCulture, $"entity[{i}]");

            AppendKv(sb, $"{ep}.id", (e.Id ?? string.Empty).Trim());
            AppendKv(sb, $"{ep}.sourceSchema", (e.SourceSchema ?? string.Empty).Trim());
            AppendKv(sb, $"{ep}.sourceTable", (e.SourceTable ?? string.Empty).Trim());
            AppendKv(sb, $"{ep}.targetObject", (e.TargetObject ?? string.Empty).Trim());
            AppendKv(sb, $"{ep}.externalIdField", e.EffectiveExternalIdField(spec.Target));
            AppendKv(sb, $"{ep}.sourceKeyColumn", (e.SourceKeyColumn ?? string.Empty).Trim());
            AppendKv(sb, $"{ep}.watermarkColumn", string.IsNullOrWhiteSpace(e.WatermarkColumn) ? string.Empty : e.WatermarkColumn.Trim());
            AppendKv(sb, $"{ep}.loadMode", (e.LoadMode ?? "incremental").Trim().ToLowerInvariant());
            AppendKv(sb, $"{ep}.watermarkOverlapSeconds", e.WatermarkOverlapSeconds.ToString(CultureInfo.InvariantCulture));
            AppendKv(sb, $"{ep}.parentSortKey", string.IsNullOrWhiteSpace(e.ParentSortKey) ? string.Empty : e.ParentSortKey.Trim());

            if (e.Filter is null)
            {
                AppendKv(sb, $"{ep}.filter", string.Empty);
            }
            else
            {
                AppendKv(sb, $"{ep}.filter.column", (e.Filter.Column ?? string.Empty).Trim());
                AppendKv(sb, $"{ep}.filter.op", (e.Filter.Op ?? string.Empty).Trim().ToLowerInvariant());
                AppendKv(sb, $"{ep}.filter.value", e.Filter.Value ?? "<null>");
            }

            string deps = string.Join(",", e.DependsOn.Select(d => d.Trim()).Where(d => d.Length > 0).OrderBy(d => d, StringComparer.Ordinal));
            AppendKv(sb, $"{ep}.dependsOn", deps);

            string pass2 = string.Join(",", e.SelfReferencePass2Fields.Select(f => f.Trim()).Where(f => f.Length > 0).OrderBy(f => f, StringComparer.Ordinal));
            AppendKv(sb, $"{ep}.selfReferencePass2Fields", pass2);

            AppendKv(sb, $"{ep}.fields.count", e.Fields.Count.ToString(CultureInfo.InvariantCulture));

            for (int j = 0; j < e.Fields.Count; j++)
            {
                FieldMappingSpec f = e.Fields[j];
                string fp = string.Create(CultureInfo.InvariantCulture, $"{ep}.field[{j}]");

                AppendKv(sb, $"{fp}.target", (f.Target ?? string.Empty).Trim());
                AppendKv(sb, $"{fp}.source", string.IsNullOrWhiteSpace(f.Source) ? string.Empty : f.Source.Trim());
                AppendKv(sb, $"{fp}.sources", string.Join(",", f.Sources.Select(s => s.Trim()).Where(s => s.Length > 0)));
                AppendKv(sb, $"{fp}.transform", (f.Transform ?? "direct").Trim().ToLowerInvariant());

                foreach ((string ak, string av) in f.Args.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    AppendKv(sb, $"{fp}.arg.{ak.Trim()}", av ?? string.Empty);
                }

                foreach ((string vk, string vv) in f.ValueMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    AppendKv(sb, $"{fp}.map.{vk.Trim()}", vv ?? string.Empty);
                }

                AppendKv(sb, $"{fp}.caseInsensitive", BoolText(f.CaseInsensitive));
                AppendKv(sb, $"{fp}.onUnmapped", (f.OnUnmapped ?? "fail").Trim().ToLowerInvariant());
                AppendKv(sb, $"{fp}.nullableClear", BoolText(f.NullableClear));
                AppendKv(sb, $"{fp}.pii", BoolText(f.Pii));
                AppendKv(sb, $"{fp}.confidence", Math.Round(f.Confidence, 4).ToString("F4", CultureInfo.InvariantCulture));
                AppendKv(sb, $"{fp}.rationale", (f.Rationale ?? string.Empty).Trim());
            }
        }

        return sb.ToString();
    }

    public static string ComputeCanonicalSpecSha256(MigrationMappingSpec spec)
    {
        string canonicalText = BuildCanonicalSpecText(spec);
        byte[] utf8Bytes = Utf8NoBom.GetBytes(canonicalText);
        byte[] digest = SHA256.HashData(utf8Bytes);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    public static void ApproveInPlace(
        MigrationMappingSpec spec,
        string approvedBy,
        DateTimeOffset? approvedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(approvedBy))
        {
            throw new ArgumentException("Approver name ('approvedBy') is required for human approval.", nameof(approvedBy));
        }

        string sha256 = ComputeCanonicalSpecSha256(spec);
        DateTimeOffset timestamp = (approvedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        spec.Approval = new MappingApprovalMetadata
        {
            Status = MappingApprovalMetadata.StatusApproved,
            ApprovedBy = approvedBy.Trim(),
            ApprovedAtUtc = timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            SpecSha256 = sha256
        };
    }

    public static bool TryVerifyApproval(MigrationMappingSpec spec, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MappingYamlSerializer.NormalizeNullCollections(spec);

        MappingApprovalMetadata approval = spec.Approval;
        if (!string.Equals(approval.Status, MappingApprovalMetadata.StatusApproved, StringComparison.OrdinalIgnoreCase))
        {
            failureReason = $"Mapping approval.status is '{approval.Status}' (expected 'approved'). Run 'approve-mapping' after human review.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(approval.ApprovedBy))
        {
            failureReason = "Mapping approval.approvedBy is empty. Human approver identity is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(approval.SpecSha256) || approval.SpecSha256.Trim().Length != 64)
        {
            failureReason = "Mapping approval.specSha256 is missing or not a 64-character SHA-256 hex digest.";
            return false;
        }

        string expectedHex = ComputeCanonicalSpecSha256(spec);
        string actualHex = approval.SpecSha256.Trim().ToLowerInvariant();

        byte[] expectedBytes = Encoding.ASCII.GetBytes(expectedHex);
        byte[] actualBytes = Encoding.ASCII.GetBytes(actualHex);

        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        {
            failureReason =
                $"Mapping SHA-256 integrity check failed: mapping.yaml was modified after approval (recorded '{actualHex[..12]}...', computed '{expectedHex[..12]}...'). Re-validate and run 'approve-mapping'.";
            return false;
        }

        failureReason = string.Empty;
        return true;
    }

    public static void VerifyApprovalOrThrow(MigrationMappingSpec spec)
    {
        if (!TryVerifyApproval(spec, out string failureReason))
        {
            throw new InvalidOperationException(failureReason);
        }
    }

    private static string BoolText(bool value) => value ? "true" : "false";

    private static void AppendKv(StringBuilder sb, string key, string value)
    {
        sb.Append(key);
        sb.Append('=');
        sb.Append(EscapeCanonicalValue(value));
        sb.Append('\n');
    }

    private static string EscapeCanonicalValue(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
