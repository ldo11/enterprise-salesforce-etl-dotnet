using System.Text;
using System.Text.Json;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Infrastructure.Migration;

/// <summary>
/// Local atomic JSON/JSONL migration state store under <c>.migration-state/&lt;migrationId&gt;/</c>
/// (Non-Negotiable Condition #1 &amp; Owner Default #7). Persists high-watermarks, sanitized DLQ rows,
/// run history, and zero-PII <c>sf__Id</c> manifests with zero writes to any source database.
/// </summary>
public sealed class FileEtlStateStore : IMigrationStateStore
{
    public static readonly DateTime DefaultInitialWatermarkUtc = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions SingleLineJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _migrationDirectory;
    private readonly object _fileLock = new();

    public FileEtlStateStore(string stateRootDirectory, string migrationId)
    {
        if (string.IsNullOrWhiteSpace(stateRootDirectory))
        {
            throw new ArgumentException("State root directory is required.", nameof(stateRootDirectory));
        }

        if (string.IsNullOrWhiteSpace(migrationId))
        {
            throw new ArgumentException("Migration ID is required.", nameof(migrationId));
        }

        string cleanId = SanitizeDirectorySegment(migrationId);
        _migrationDirectory = Path.GetFullPath(Path.Combine(stateRootDirectory, cleanId));
        Directory.CreateDirectory(_migrationDirectory);
    }

    public static FileEtlStateStore OpenExistingRunDirectory(string runDirectory)
    {
        if (string.IsNullOrWhiteSpace(runDirectory))
        {
            throw new ArgumentException("Run directory is required.", nameof(runDirectory));
        }

        string full = Path.GetFullPath(runDirectory);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Migration state directory not found: '{full}'.");
        }

        string parent = Path.GetDirectoryName(full) ?? Path.GetTempPath();
        string leaf = Path.GetFileName(full);
        return new FileEtlStateStore(parent, leaf);
    }

    public string MigrationDirectory => _migrationDirectory;

    private string WatermarksFilePath => Path.Combine(_migrationDirectory, "watermarks.json");

    private string DeadLettersFilePath => Path.Combine(_migrationDirectory, "dead-letter-queue.jsonl");

    private string HistoryFilePath => Path.Combine(_migrationDirectory, "job-run-history.jsonl");

    private string LatestSummaryFilePath => Path.Combine(_migrationDirectory, "latest-run-summary.json");

    public Task<DateTime> GetHighWatermarkAsync(
        string entityName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_fileLock)
        {
            Dictionary<string, WatermarkEntry> map = LoadWatermarksUnsafe();
            if (map.TryGetValue(entityName.Trim(), out WatermarkEntry? entry))
            {
                return Task.FromResult(DateTime.SpecifyKind(entry.HighWatermarkUtc, DateTimeKind.Utc));
            }

            return Task.FromResult(DefaultInitialWatermarkUtc);
        }
    }

    public Task AdvanceWatermarkAsync(
        string entityName,
        DateTime highWatermarkUtc,
        Guid jobRunId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        cancellationToken.ThrowIfCancellationRequested();

        DateTime normalizedUtc = DateTime.SpecifyKind(highWatermarkUtc, DateTimeKind.Utc);

        lock (_fileLock)
        {
            Dictionary<string, WatermarkEntry> map = LoadWatermarksUnsafe();
            map[entityName.Trim()] = new WatermarkEntry(normalizedUtc, DateTime.UtcNow, jobRunId);
            WriteAtomicJsonUnsafe(WatermarksFilePath, map, IndentedJson);
        }

        return Task.CompletedTask;
    }

    public Task BulkInsertDeadLettersAsync(
        IReadOnlyList<DeadLetterRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        if (records.Count == 0)
        {
            return Task.CompletedTask;
        }

        var sb = new StringBuilder(records.Count * 200);
        foreach (DeadLetterRecord rec in records)
        {
            DeadLetterRecord sanitized = rec with
            {
                LegacyId = PiiRedactor.SanitizeErrorMessage(rec.LegacyId, 64),
                ErrorMessage = PiiRedactor.SanitizeErrorMessage(rec.ErrorMessage, 1000)
            };

            string line = JsonSerializer.Serialize(sanitized, SingleLineJson);
            if (StrictIdentifierValidator.ContainsSecretValuePattern(line))
            {
                throw new InvalidOperationException("Security guard blocked DLQ persistence: potential secret pattern detected.");
            }

            sb.Append(line);
            sb.Append('\n');
        }

        lock (_fileLock)
        {
            File.AppendAllText(DeadLettersFilePath, sb.ToString(), Utf8NoBom);
        }

        return Task.CompletedTask;
    }

    public Task BulkInsertJobRunHistoryAsync(
        IReadOnlyList<EntitySyncMetrics> metrics,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        cancellationToken.ThrowIfCancellationRequested();

        if (metrics.Count == 0)
        {
            return Task.CompletedTask;
        }

        var sb = new StringBuilder(metrics.Count * 200);
        foreach (EntitySyncMetrics m in metrics)
        {
            EntitySyncMetrics sanitized = m with
            {
                ErrorSummary = m.ErrorSummary is null ? null : PiiRedactor.SanitizeErrorMessage(m.ErrorSummary, 512)
            };
            sb.Append(JsonSerializer.Serialize(sanitized, SingleLineJson));
            sb.Append('\n');
        }

        lock (_fileLock)
        {
            File.AppendAllText(HistoryFilePath, sb.ToString(), Utf8NoBom);
        }

        return Task.CompletedTask;
    }

    public Task RecordSuccessfulManifestAsync(
        Guid jobRunId,
        string entityName,
        string salesforceJobId,
        IReadOnlyList<BulkSuccessfulRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        ArgumentNullException.ThrowIfNull(records);
        cancellationToken.ThrowIfCancellationRequested();

        if (records.Count == 0)
        {
            return Task.CompletedTask;
        }

        DateTime nowUtc = DateTime.UtcNow;
        string manifestPath = Path.Combine(_migrationDirectory, $"run-{jobRunId:D}-manifest.jsonl");

        var sb = new StringBuilder(records.Count * 140);
        foreach (BulkSuccessfulRecord rec in records)
        {
            var entry = new ManifestEntry(
                JobRunId: jobRunId,
                EntityName: entityName,
                SalesforceJobId: salesforceJobId,
                LegacyId: PiiRedactor.SanitizeErrorMessage(rec.LegacyId, 64),
                SalesforceId: StrictIdentifierValidator.SanitizeSingleLine(rec.SalesforceId, 24),
                Created: rec.Created,
                RecordedAtUtc: nowUtc);

            sb.Append(JsonSerializer.Serialize(entry, SingleLineJson));
            sb.Append('\n');
        }

        lock (_fileLock)
        {
            File.AppendAllText(manifestPath, sb.ToString(), Utf8NoBom);
        }

        return Task.CompletedTask;
    }

    public Task SaveRunSummaryAsync(
        EtlRunSummary summary,
        string migrationId,
        bool mockMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        cancellationToken.ThrowIfCancellationRequested();

        var stored = new StoredRunSummary(migrationId, mockMode, summary);
        lock (_fileLock)
        {
            WriteAtomicJsonUnsafe(LatestSummaryFilePath, stored, IndentedJson);
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<DeadLetterRecord> ReadDeadLetters(Guid? jobRunId = null)
    {
        lock (_fileLock)
        {
            if (!File.Exists(DeadLettersFilePath))
            {
                return [];
            }

            var list = new List<DeadLetterRecord>();
            foreach (string line in File.ReadLines(DeadLettersFilePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                DeadLetterRecord? rec = JsonSerializer.Deserialize<DeadLetterRecord>(line, SingleLineJson);
                if (rec is not null && (!jobRunId.HasValue || rec.JobRunId == jobRunId.Value))
                {
                    list.Add(rec);
                }
            }

            return list;
        }
    }

    public IReadOnlyList<ManifestEntry> ReadManifest(Guid? jobRunId = null)
    {
        lock (_fileLock)
        {
            string pattern = jobRunId.HasValue
                ? $"run-{jobRunId.Value:D}-manifest.jsonl"
                : "run-*-manifest.jsonl";

            var results = new List<ManifestEntry>();
            foreach (string file in Directory.EnumerateFiles(_migrationDirectory, pattern))
            {
                foreach (string line in File.ReadLines(file, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    ManifestEntry? item = JsonSerializer.Deserialize<ManifestEntry>(line, SingleLineJson);
                    if (item is not null)
                    {
                        results.Add(item);
                    }
                }
            }

            return results;
        }
    }

    public StoredRunSummary? ReadLatestRunSummary()
    {
        lock (_fileLock)
        {
            if (!File.Exists(LatestSummaryFilePath))
            {
                return null;
            }

            string json = File.ReadAllText(LatestSummaryFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<StoredRunSummary>(json, IndentedJson);
        }
    }

    private Dictionary<string, WatermarkEntry> LoadWatermarksUnsafe()
    {
        if (!File.Exists(WatermarksFilePath))
        {
            return new Dictionary<string, WatermarkEntry>(StringComparer.OrdinalIgnoreCase);
        }

        string raw = File.ReadAllText(WatermarksFilePath, Encoding.UTF8);
        Dictionary<string, WatermarkEntry>? parsed = JsonSerializer.Deserialize<Dictionary<string, WatermarkEntry>>(raw, IndentedJson);
        return parsed is null
            ? new Dictionary<string, WatermarkEntry>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, WatermarkEntry>(parsed, StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteAtomicJsonUnsafe<T>(string targetPath, T payload, JsonSerializerOptions options)
    {
        string json = JsonSerializer.Serialize(payload, options).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        if (StrictIdentifierValidator.ContainsSecretValuePattern(json))
        {
            throw new InvalidOperationException("Security guard blocked state file write: potential secret pattern detected.");
        }

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, json, Utf8NoBom);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static string SanitizeDirectorySegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                sb.Append(c);
            }
        }

        if (sb.Length == 0)
        {
            throw new ArgumentException("Migration ID did not contain valid alphanumeric characters.", nameof(raw));
        }

        return sb.ToString();
    }

    private sealed record WatermarkEntry(
        DateTime HighWatermarkUtc,
        DateTime UpdatedAtUtc,
        Guid LastJobRunId);
}
