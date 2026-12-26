using GuidewireSalesforceEtl.Core.Migration.Security;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

public static class MappingYamlSerializer
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public static MigrationMappingSpec Deserialize(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            throw new ArgumentException("Mapping YAML content cannot be empty.", nameof(yaml));
        }

        if (StrictIdentifierValidator.ContainsSecretValuePattern(yaml))
        {
            throw new InvalidOperationException(
                "Security guard rejected mapping.yaml: potential secret or credential value detected.");
        }

        MigrationMappingSpec? spec = Deserializer.Deserialize<MigrationMappingSpec>(yaml);
        if (spec is null)
        {
            throw new InvalidOperationException("Failed to deserialize MigrationMappingSpec from YAML.");
        }

        NormalizeNullCollections(spec);
        return spec;
    }

    public static string Serialize(MigrationMappingSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        NormalizeNullCollections(spec);

        string yaml = Serializer.Serialize(spec)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .TrimEnd('\n') + "\n";

        if (StrictIdentifierValidator.ContainsSecretValuePattern(yaml))
        {
            throw new InvalidOperationException(
                "Security guard blocked mapping.yaml serialization: potential secret or credential value detected.");
        }

        return yaml;
    }

    public static void NormalizeNullCollections(MigrationMappingSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        spec.Source ??= new SourceMappingConfig();
        spec.Target ??= new TargetMappingConfig();
        spec.Approval ??= new MappingApprovalMetadata();
        spec.Entities ??= [];

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            entity.DependsOn ??= [];
            entity.SelfReferencePass2Fields ??= [];
            entity.Fields ??= [];

            foreach (FieldMappingSpec field in entity.Fields)
            {
                field.Sources ??= [];
                field.Args ??= new Dictionary<string, string>(StringComparer.Ordinal);
                field.ValueMap ??= new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }
    }
}
