using System.Globalization;
using System.Text;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Worker.Cli;

public static class ReconciliationTableRenderer
{
    public static string FormatSeedSummary(SeedSummary summary, bool inMemoryOds)
    {
        ArgumentNullException.ThrowIfNull(summary);
        int total = summary.AgenciesSeeded + summary.ContactsSeeded + summary.SubmissionsSeeded;

        var sb = new StringBuilder(512);
        sb.AppendLine();
        sb.AppendLine("+-------------------------------------------------------------------------+");
        sb.AppendLine($"| GUIDEWIRE POLICYCENTER ODS SEED SUMMARY ({(inMemoryOds ? "IN-MEMORY" : "SQL SERVER 2022"),-15})          |");
        sb.AppendLine("+-----------------------------------+-----------------+-------------------+");
        sb.AppendLine("| ODS Staging Table                 | Target Object   |       Seeded Rows |");
        sb.AppendLine("+-----------------------------------+-----------------+-------------------+");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| gw_pc_producercode                | Account         | {summary.AgenciesSeeded,17:N0} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| gw_pc_producer_contact            | Contact         | {summary.ContactsSeeded,17:N0} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| gw_pc_job_submission              | Opportunity     | {summary.SubmissionsSeeded,17:N0} |");
        sb.AppendLine("+-----------------------------------+-----------------+-------------------+");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| TOTAL GENERATED                   |                 | {total,17:N0} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Intentional Invalid Rows (DLQ QA) |                 | {summary.IntentionalInvalidRows,17:N0} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Seed Duration                     |                 | {summary.Duration.TotalMilliseconds,14:F0} ms |");
        sb.AppendLine("+-----------------------------------+-----------------+-------------------+");
        return sb.ToString();
    }

    public static string FormatRunSummary(EtlRunSummary summary, bool mockSalesforce)
    {
        ArgumentNullException.ThrowIfNull(summary);

        int totalExtracted = summary.EntityMetrics.Sum(m => m.ExtractedCount);
        int totalInserted = summary.EntityMetrics.Sum(m => m.InsertedCount);
        int totalUpdated = summary.EntityMetrics.Sum(m => m.UpdatedCount);
        int totalFailed = summary.EntityMetrics.Sum(m => m.FailedCount);

        var sb = new StringBuilder(1024);
        sb.AppendLine();
        sb.AppendLine("+----------------------------------------------------------------------------------------------+");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| SALESFORCE BULK API 2.0 RECONCILIATION SUMMARY  | JobRunId: {summary.JobRunId}    |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Target Mode: {(mockSalesforce ? "MOCK CLIENT (CI/Local)" : "LIVE SALESFORCE ORG   "),-24}           | Watermarks Advanced: {(summary.Succeeded ? "YES" : "NO "),-3}                   |");
        sb.AppendLine("+---------------+------------+------------+------------+---------------+-----------------------+");
        sb.AppendLine("| Entity        |  Extracted |   Inserted |    Updated | Failed -> DLQ |              Duration |");
        sb.AppendLine("+---------------+------------+------------+------------+---------------+-----------------------+");

        foreach (EntitySyncMetrics m in summary.EntityMetrics)
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {m.EntityName,-13} | {m.ExtractedCount,10:N0} | {m.InsertedCount,10:N0} | {m.UpdatedCount,10:N0} | {m.FailedCount,13:N0} | {m.Duration.TotalMilliseconds,18:F0} ms |");
        }

        sb.AppendLine("+---------------+------------+------------+------------+---------------+-----------------------+");
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"| TOTAL         | {totalExtracted,10:N0} | {totalInserted,10:N0} | {totalUpdated,10:N0} | {totalFailed,13:N0} | {summary.TotalDuration.TotalMilliseconds,18:F0} ms |");
        sb.AppendLine("+---------------+------------+------------+------------+---------------+-----------------------+");
        return sb.ToString();
    }
}
