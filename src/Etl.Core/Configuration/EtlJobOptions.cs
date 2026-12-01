namespace GuidewireSalesforceEtl.Core.Configuration;

public sealed class EtlJobOptions
{
    public const string SectionName = "EtlJob";

    public bool UseInMemoryOds { get; set; }

    public int SeedAgencyCount { get; set; } = 300;

    public int SeedContactCount { get; set; } = 1200;

    public int SeedSubmissionCount { get; set; } = 2500;

    public int SqlBatchSize { get; set; } = 2000;

    public int SqlCommandTimeoutSeconds { get; set; } = 120;
}
