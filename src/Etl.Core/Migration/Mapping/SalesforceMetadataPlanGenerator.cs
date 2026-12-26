using System.Globalization;
using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Inventory;

namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

/// <summary>
/// Generates a declarative <c>salesforce-metadata-plan.md</c> checklist documenting every
/// required External ID field, custom object/field, picklist value set, length mismatch warning,
/// and 1-pass / 2-pass Bulk API 2.0 execution order (R-15).
/// </summary>
public static class SalesforceMetadataPlanGenerator
{
    public static string GenerateMarkdown(
        MigrationMappingSpec spec,
        SchemaInventory inventory,
        MappingValidationResult validationResult)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(validationResult);

        var sb = new StringBuilder(4096);
        AppendLf(sb, "# Salesforce Target Org Metadata & Pre-Flight Plan");
        AppendLf(sb);
        AppendLf(sb, $"- **Migration ID**: `{spec.MigrationId}`");
        AppendLf(sb, $"- **Target API Version**: `{spec.Target.ApiVersion}`");
        AppendLf(sb, $"- **Operation**: `{spec.Target.Operation}` (Upsert-only; destructive deletes prohibited)");
        AppendLf(sb, $"- **Approval Status**: `{spec.Approval.Status}`" +
            (string.IsNullOrWhiteSpace(spec.Approval.ApprovedBy) ? string.Empty : $" (by `{spec.Approval.ApprovedBy}`)"));
        AppendLf(sb, "- **Target Environment Policy**: Sandbox / Developer / Scratch org ONLY (`*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com`, `*.scratch.my.salesforce.com`). Production orgs are hard-blocked.");
        AppendLf(sb);

        AppendLf(sb, "## 1. Required External ID Custom Fields");
        AppendLf(sb);
        AppendLf(sb, "Provision and deploy the following External ID fields in the target Sandbox/Developer org before running live Bulk API 2.0 upserts:");
        AppendLf(sb);
        AppendLf(sb, "| Salesforce Object | API Field Name | Recommended Type | Attributes |");
        AppendLf(sb, "|---|---|---|---|");

        var externalIds = new SortedSet<(string ObjectName, string FieldName)>(
            Comparer<(string ObjectName, string FieldName)>.Create((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ObjectName, b.ObjectName);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.FieldName, b.FieldName);
            }));

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            externalIds.Add((entity.TargetObject.Trim(), entity.EffectiveExternalIdField(spec.Target)));

            foreach (FieldMappingSpec field in entity.Fields)
            {
                if (SalesforceFieldCatalog.TryParseRelationshipHeader(
                        entity.TargetObject,
                        field.Target,
                        out _,
                        out string parentObj,
                        out string refExtId))
                {
                    externalIds.Add((parentObj, refExtId));
                }
            }
        }

        foreach ((string objName, string extField) in externalIds)
        {
            AppendLf(sb, $"| `{objName}` | `{extField}` | `Text(80)` | `External ID`, `Unique (Case-Insensitive)`, `Indexed` |");
        }

        AppendLf(sb);

        var customFields = new List<(string ObjectName, string FieldName, string SourceSummary)>();
        foreach (EntityMappingSpec entity in spec.Entities)
        {
            string extField = entity.EffectiveExternalIdField(spec.Target);
            foreach (FieldMappingSpec field in entity.Fields)
            {
                string header = field.Target.Trim();
                if (header.Contains('.', StringComparison.Ordinal) ||
                    header.Equals(extField, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (header.EndsWith("__c", StringComparison.OrdinalIgnoreCase))
                {
                    string src = !string.IsNullOrWhiteSpace(field.Source)
                        ? $"{entity.SourceSchema}.{entity.SourceTable}.{field.Source}"
                        : field.Transform;
                    customFields.Add((entity.TargetObject.Trim(), header, src));
                }
            }
        }

        AppendLf(sb, "## 2. Additional Custom Objects & Custom Fields");
        AppendLf(sb);
        if (customFields.Count == 0 && !spec.Entities.Any(e => SalesforceFieldCatalog.IsCustomObject(e.TargetObject)))
        {
            AppendLf(sb, "No additional custom objects or non-External-ID custom fields are required (100% standard Salesforce objects and fields).");
        }
        else
        {
            AppendLf(sb, "| Salesforce Object | Custom Field | Source / Transform |");
            AppendLf(sb, "|---|---|---|");
            foreach ((string obj, string fld, string src) in customFields)
            {
                AppendLf(sb, $"| `{obj}` | `{fld}` | `{src}` |");
            }
        }

        AppendLf(sb);
        AppendLf(sb, "## 3. Required Picklist Values");
        AppendLf(sb);
        AppendLf(sb, "Verify that the following active picklist values exist on the target RecordTypes in Sandbox before running:");
        AppendLf(sb);
        AppendLf(sb, "| Salesforce Object | Picklist Field | Required Target Values | Unmapped Policy |");
        AppendLf(sb, "|---|---|---|---|");

        bool anyPicklists = false;
        foreach (EntityMappingSpec entity in spec.Entities)
        {
            foreach (FieldMappingSpec field in entity.Fields)
            {
                SalesforceStandardFieldConstraint? std = SalesforceFieldCatalog.TryGetFieldConstraint(
                    entity.TargetObject,
                    field.Target);

                bool isMapValues = field.Transform.Equals("map_values", StringComparison.OrdinalIgnoreCase);
                bool isPicklistConstant = std?.Kind == SalesforceFieldKind.Picklist &&
                                          field.Transform.Equals("constant", StringComparison.OrdinalIgnoreCase);

                if (!isMapValues && !isPicklistConstant)
                {
                    continue;
                }

                anyPicklists = true;
                List<string> distinctTargets = isMapValues
                    ? field.ValueMap.Values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList()
                    : [field.Args.GetValueOrDefault("value", string.Empty)];

                if (isMapValues &&
                    field.OnUnmapped.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                    field.Args.TryGetValue("defaultValue", out string? defVal) &&
                    !string.IsNullOrEmpty(defVal) &&
                    !distinctTargets.Contains(defVal, StringComparer.Ordinal))
                {
                    distinctTargets.Add(defVal);
                }

                string formattedValues = string.Join(", ", distinctTargets.Select(v => $"`{v}`"));
                string policy = isMapValues ? $"`{field.OnUnmapped}`" : "`constant`";
                AppendLf(sb, $"| `{entity.TargetObject}` | `{field.Target}` | {formattedValues} | {policy} |");
            }
        }

        if (!anyPicklists)
        {
            AppendLf(sb, "| `-` | `-` | No static/mapped picklists declared | `-` |");
        }

        AppendLf(sb);
        AppendLf(sb, "## 4. Topological Bulk API 2.0 Execution Plan");
        AppendLf(sb);
        AppendLf(sb, "| Step | Entity ID | Target Object | Pass | Mode | Headers Uploaded |");
        AppendLf(sb, "|---:|---|---|---:|---|---|");

        for (int i = 0; i < validationResult.ExecutionPlan.Count; i++)
        {
            LoadExecutionStep step = validationResult.ExecutionPlan[i];
            string modeNote = step.IsSelfReferenceFollowUpPass ? "Self-FK Pass 2 Update" : "Primary Upsert";
            string headers = string.Join(", ", step.ActiveTargetHeaders.Select(h => $"`{h}`"));
            AppendLf(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {i + 1} | `{step.EntityId}` | `{step.TargetObject}` | {step.PassNumber} | {modeNote} | {headers} |"));
        }

        AppendLf(sb);

        if (validationResult.Warnings.Count > 0)
        {
            AppendLf(sb, "## 5. Pre-Flight Warnings & Field-Length Review");
            AppendLf(sb);
            foreach (string warning in validationResult.Warnings)
            {
                AppendLf(sb, $"- {warning}");
            }

            AppendLf(sb);
        }

        return sb.ToString();
    }

    private static void AppendLf(StringBuilder sb, string line = "")
    {
        sb.Append(line);
        sb.Append('\n');
    }
}
