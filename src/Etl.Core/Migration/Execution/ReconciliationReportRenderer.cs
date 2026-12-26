using System.Globalization;
using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Core.Migration.Execution;

/// <summary>
/// Renders zero-PII Markdown reconciliation reports and formula-neutralized human CSV exports
/// from persisted local migration state (<see cref="IMigrationStateStore"/>).
/// </summary>
public static class ReconciliationReportRenderer
{
    public static string RenderMarkdown(
        StoredRunSummary stored,
        IReadOnlyList<DeadLetterRecord> deadLetters,
        IReadOnlyList<ManifestEntry> manifestEntries)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(deadLetters);
        ArgumentNullException.ThrowIfNull(manifestEntries);

        EtlRunSummary run = stored.Summary;
        int totalExtracted = run.EntityMetrics.Sum(m => m.ExtractedCount);
        int totalInserted = run.EntityMetrics.Sum(m => m.InsertedCount);
        int totalUpdated = run.EntityMetrics.Sum(m => m.UpdatedCount);
        int totalFailed = run.EntityMetrics.Sum(m => m.FailedCount);
        int totalUnprocessed = run.EntityMetrics.Sum(m => m.UnprocessedCount);
        bool countsReconcile = run.EntityMetrics.All(m => m.ExtractedCount == m.InsertedCount + m.UpdatedCount + m.FailedCount);

        var sb = new StringBuilder(2048);
        AppendLf(sb, "# Salesforce Migration Reconciliation Report");
        AppendLf(sb);
        AppendLf(sb, $"- **Migration ID**: `{stored.MigrationId}`");
        AppendLf(sb, $"- **Job Run ID**: `{run.JobRunId}`");
        AppendLf(sb, $"- **Target Mode**: `{(stored.MockMode ? "MockSalesforceBulkClient (Dry-Run)" : "Live Salesforce Sandbox/Dev Org")}`");
        AppendLf(sb, $"- **Pipeline Succeeded**: `{(run.Succeeded ? "YES" : "NO")}`");
        AppendLf(sb, $"- **Exact Count Reconciliation**: `{(countsReconcile ? "PASS (Extracted == Inserted + Updated + Failed)" : "MISMATCH")}`");
        AppendLf(sb, string.Create(CultureInfo.InvariantCulture, $"- **Started (UTC)**: `{run.StartedAtUtc:yyyy-MM-ddTHH:mm:ssZ}`"));
        AppendLf(sb, string.Create(CultureInfo.InvariantCulture, $"- **Completed (UTC)**: `{run.CompletedAtUtc:yyyy-MM-ddTHH:mm:ssZ}` (`{run.TotalDuration.TotalMilliseconds:F0} ms`)"));
        AppendLf(sb, string.Create(CultureInfo.InvariantCulture, $"- **Manifest Records Persisted**: `{manifestEntries.Count}` (`{manifestEntries.Count(m => m.Created)}` created, `{manifestEntries.Count(m => !m.Created)}` updated)"));
        AppendLf(sb);

        AppendLf(sb, "## Entity Reconciliation Summary");
        AppendLf(sb);
        AppendLf(sb, "| Entity Step | Extracted | Inserted | Updated | Failed -> DLQ | Unprocessed | Chunks | Status |");
        AppendLf(sb, "|---|---:|---:|---:|---:|---:|---:|---|");

        foreach (EntitySyncMetrics m in run.EntityMetrics)
        {
            AppendLf(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"| `{m.EntityName}` | {m.ExtractedCount} | {m.InsertedCount} | {m.UpdatedCount} | {m.FailedCount} | {m.UnprocessedCount} | {m.ChunkCount} | `{m.Status}` |"));
        }

        AppendLf(
            sb,
            string.Create(
                CultureInfo.InvariantCulture,
                $"| **TOTAL** | **{totalExtracted}** | **{totalInserted}** | **{totalUpdated}** | **{totalFailed}** | **{totalUnprocessed}** | **{run.EntityMetrics.Sum(m => m.ChunkCount)}** | `{(countsReconcile ? "RECONCILED" : "CHECK")}` |"));
        AppendLf(sb);

        AppendLf(sb, "## Dead-Letter Queue Breakdown (Zero-PII)");
        AppendLf(sb);
        if (deadLetters.Count == 0)
        {
            AppendLf(sb, "Zero records routed to Dead-Letter Queue for this run.");
        }
        else
        {
            AppendLf(sb, "| Entity Step | Error Code | Count | Sample Non-PII Legacy IDs |");
            AppendLf(sb, "|---|---|---:|---|");

            var grouped = deadLetters
                .GroupBy(d => (d.EntityName, d.ErrorCode))
                .OrderBy(g => g.Key.EntityName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Key.ErrorCode, StringComparer.OrdinalIgnoreCase);

            foreach (var group in grouped)
            {
                string sampleIds = string.Join(
                    ", ",
                    group.Select(d => $"`{PiiRedactor.SanitizeErrorMessage(d.LegacyId, 48)}`").Distinct(StringComparer.Ordinal).Take(5));
                AppendLf(
                    sb,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"| `{group.Key.EntityName}` | `{group.Key.ErrorCode}` | {group.Count()} | {sampleIds} |"));
            }
        }

        AppendLf(sb);
        return sb.ToString();
    }

    public static string RenderSafeDlqCsv(IReadOnlyList<DeadLetterRecord> deadLetters)
    {
        ArgumentNullException.ThrowIfNull(deadLetters);

        IReadOnlyList<string> headers =
        [
            "JobRunId",
            "EntityName",
            "SalesforceJobId",
            "LegacyId",
            "ErrorCode",
            "SanitizedErrorMessage",
            "CapturedAtUtc"
        ];

        IEnumerable<IReadOnlyList<string?>> rows = deadLetters.Select(d => (IReadOnlyList<string?>)
        [
            d.JobRunId.ToString(),
            d.EntityName,
            d.SalesforceJobId,
            PiiRedactor.SanitizeErrorMessage(d.LegacyId, 64),
            d.ErrorCode,
            PiiRedactor.SanitizeErrorMessage(d.ErrorMessage, 240),
            d.CapturedAtUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        ]);

        return SafeReportCsvWriter.FormatReportCsv(headers, rows);
    }

    private static void AppendLf(StringBuilder sb, string line = "")
    {
        sb.Append(line);
        sb.Append('\n');
    }
}
