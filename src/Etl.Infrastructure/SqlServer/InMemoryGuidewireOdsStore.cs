using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.SqlServer;

/// <summary>
/// Thread-safe in-memory Guidewire ODS &amp; ETL state provider enforcing the exact same
/// high-watermark filtering and parent-key ordering invariants as SQL Server 2022.
/// Used by automated xUnit tests and optional <c>--in-memory-ods</c> CLI runs.
/// </summary>
public sealed class InMemoryGuidewireOdsStore : IGuidewireOdsReader, IEtlStateStore, IGuidewireOdsSeeder
{
    private readonly EtlJobOptions _options;
    private readonly List<GwProducerCode> _agencies = [];
    private readonly List<GwProducerContact> _contacts = [];
    private readonly List<GwJobSubmission> _submissions = [];
    private readonly ConcurrentDictionary<string, DateTime> _watermarks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DeadLetterRecord> _deadLetters = [];
    private readonly List<EntitySyncMetrics> _jobHistory = [];
    private readonly object _syncRoot = new();

    public InMemoryGuidewireOdsStore(IOptions<EtlJobOptions> options)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public IReadOnlyList<DeadLetterRecord> DeadLetters
    {
        get
        {
            lock (_syncRoot)
            {
                return _deadLetters.ToList();
            }
        }
    }

    public IReadOnlyList<EntitySyncMetrics> JobHistory
    {
        get
        {
            lock (_syncRoot)
            {
                return _jobHistory.ToList();
            }
        }
    }

    public Task<SeedSummary> SeedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        GeneratedGuidewireDataset dataset = GuidewireSampleDataGenerator.Generate(
            _options.SeedAgencyCount,
            _options.SeedContactCount,
            _options.SeedSubmissionCount);

        lock (_syncRoot)
        {
            _agencies.Clear();
            _agencies.AddRange(dataset.Agencies);

            _contacts.Clear();
            _contacts.AddRange(dataset.Contacts);

            _submissions.Clear();
            _submissions.AddRange(dataset.Submissions);

            _watermarks.Clear();
            _deadLetters.Clear();
            _jobHistory.Clear();
        }

        sw.Stop();
        return Task.FromResult(new SeedSummary(
            dataset.Agencies.Count,
            dataset.Contacts.Count,
            dataset.Submissions.Count,
            dataset.IntentionalInvalidRows,
            sw.Elapsed));
    }

    public void UpsertContact(GwProducerContact contact)
    {
        lock (_syncRoot)
        {
            int idx = _contacts.FindIndex(c => c.ContactPublicId.Equals(contact.ContactPublicId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _contacts[idx] = contact;
            }
            else
            {
                _contacts.Add(contact);
            }
        }
    }

    public async IAsyncEnumerable<GwProducerCode> ReadProducerCodesDeltaAsync(
        DateTime lastWatermarkUtc,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<GwProducerCode> snapshot;
        lock (_syncRoot)
        {
            snapshot = _agencies
                .Where(a => a.LastModifiedUtc > lastWatermarkUtc)
                .OrderBy(a => a.ProducerCode, StringComparer.Ordinal)
                .ToList();
        }

        foreach (GwProducerCode row in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return row;
        }
    }

    public async IAsyncEnumerable<GwProducerContact> ReadProducerContactsDeltaAsync(
        DateTime lastWatermarkUtc,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<GwProducerContact> snapshot;
        lock (_syncRoot)
        {
            snapshot = _contacts
                .Where(c => c.LastModifiedUtc > lastWatermarkUtc)
                .OrderBy(c => c.ParentProducerCode, StringComparer.Ordinal)
                .ThenBy(c => c.ContactPublicId, StringComparer.Ordinal)
                .ToList();
        }

        foreach (GwProducerContact row in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return row;
        }
    }

    public async IAsyncEnumerable<GwJobSubmission> ReadJobSubmissionsDeltaAsync(
        DateTime lastWatermarkUtc,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<GwJobSubmission> snapshot;
        lock (_syncRoot)
        {
            snapshot = _submissions
                .Where(s => s.LastModifiedUtc > lastWatermarkUtc)
                .OrderBy(s => s.ProducerCode, StringComparer.Ordinal)
                .ThenBy(s => s.JobNumber, StringComparer.Ordinal)
                .ToList();
        }

        foreach (GwJobSubmission row in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return row;
        }
    }

    public Task<DateTime> GetHighWatermarkAsync(string entityName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTime watermark = _watermarks.TryGetValue(entityName, out DateTime found)
            ? found
            : SqlEtlStateStore.DefaultInitialWatermarkUtc;
        return Task.FromResult(watermark);
    }

    public Task AdvanceWatermarkAsync(
        string entityName,
        DateTime highWatermarkUtc,
        Guid jobRunId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = jobRunId;
        _watermarks[entityName] = highWatermarkUtc;
        return Task.CompletedTask;
    }

    public Task BulkInsertDeadLettersAsync(
        IReadOnlyList<DeadLetterRecord> records,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_syncRoot)
        {
            _deadLetters.AddRange(records);
        }

        return Task.CompletedTask;
    }

    public Task BulkInsertJobRunHistoryAsync(
        IReadOnlyList<EntitySyncMetrics> metrics,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_syncRoot)
        {
            _jobHistory.AddRange(metrics);
        }

        return Task.CompletedTask;
    }
}
