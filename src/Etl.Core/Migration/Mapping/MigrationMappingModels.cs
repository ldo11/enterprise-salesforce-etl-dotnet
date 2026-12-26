namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

/// <summary>
/// Declarative config-first Salesforce migration specification (`mapping.yaml` v1.0).
/// Mutable POCO properties support YamlDotNet deserialization; validation and SHA-256
/// approval locking operate on a canonical normalized snapshot.
/// </summary>
public sealed class MigrationMappingSpec
{
    public const string CurrentSchemaVersion = "1.0";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string MigrationId { get; set; } = string.Empty;

    public string? Description { get; set; }

    public SourceMappingConfig Source { get; set; } = new();

    public TargetMappingConfig Target { get; set; } = new();

    public List<EntityMappingSpec> Entities { get; set; } = [];

    public MappingApprovalMetadata Approval { get; set; } = new();
}

public sealed class SourceMappingConfig
{
    public string Provider { get; set; } = "sqlserver";

    public string Timezone { get; set; } = "UTC";
}

public sealed class TargetMappingConfig
{
    public string ApiVersion { get; set; } = "v60.0";

    public string Operation { get; set; } = "upsert";

    public string ExternalIdField { get; set; } = "Legacy_ID__c";

    public bool AllowCustomObjects { get; set; }

    public string DuplicateExternalIdPolicy { get; set; } = "fail";
}

public sealed class EntityMappingSpec
{
    public string Id { get; set; } = string.Empty;

    public string SourceSchema { get; set; } = "dbo";

    public string SourceTable { get; set; } = string.Empty;

    public string TargetObject { get; set; } = string.Empty;

    public string? ExternalIdField { get; set; }

    public string SourceKeyColumn { get; set; } = string.Empty;

    public string? WatermarkColumn { get; set; }

    public string LoadMode { get; set; } = "incremental";

    public int WatermarkOverlapSeconds { get; set; }

    public string? ParentSortKey { get; set; }

    public RowFilterSpec? Filter { get; set; }

    public List<string> DependsOn { get; set; } = [];

    public List<string> SelfReferencePass2Fields { get; set; } = [];

    public List<FieldMappingSpec> Fields { get; set; } = [];

    public string EffectiveExternalIdField(TargetMappingConfig target) =>
        !string.IsNullOrWhiteSpace(ExternalIdField)
            ? ExternalIdField.Trim()
            : target.ExternalIdField.Trim();
}

public sealed class RowFilterSpec
{
    public string Column { get; set; } = string.Empty;

    public string Op { get; set; } = "eq";

    public string? Value { get; set; }
}

public sealed class FieldMappingSpec
{
    public string Target { get; set; } = string.Empty;

    public string? Source { get; set; }

    public List<string> Sources { get; set; } = [];

    public string Transform { get; set; } = "direct";

    public Dictionary<string, string> Args { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> ValueMap { get; set; } = new(StringComparer.Ordinal);

    public bool CaseInsensitive { get; set; } = true;

    public string OnUnmapped { get; set; } = "fail";

    public bool NullableClear { get; set; }

    public bool Pii { get; set; }

    public double Confidence { get; set; } = 1.0;

    public string Rationale { get; set; } = string.Empty;
}

public sealed class MappingApprovalMetadata
{
    public const string StatusDraft = "draft";
    public const string StatusApproved = "approved";

    public string Status { get; set; } = StatusDraft;

    public string? ApprovedBy { get; set; }

    public string? ApprovedAtUtc { get; set; }

    public string? SpecSha256 { get; set; }
}

public sealed record LoadExecutionStep(
    string EntityId,
    string TargetObject,
    int PassNumber,
    IReadOnlyList<string> ActiveTargetHeaders,
    bool IsSelfReferenceFollowUpPass);

public sealed record MappingValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<LoadExecutionStep> ExecutionPlan);
