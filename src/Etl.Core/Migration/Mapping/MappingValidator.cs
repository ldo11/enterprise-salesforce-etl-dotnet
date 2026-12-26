using System.Text.RegularExpressions;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;

namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

/// <summary>
/// Pre-flight validator checking <c>mapping.yaml</c> against <c>inventory.json</c> for
/// SQL identifier allowlists, column existence, upsert-only safety, Salesforce field constraints,
/// picklist unmapped policies, PII flags, confidence/rationale hygiene, and DAG execution order.
/// </summary>
public static class MappingValidator
{
    private static readonly Regex MigrationIdRegex = new(
        "^[A-Za-z0-9][A-Za-z0-9_-]{1,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ApiVersionRegex = new(
        "^v[0-9]{2}\\.[0-9]$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex SalesforceHeaderRegex = new(
        "^[A-Za-z][A-Za-z0-9_]*(?:\\.[A-Za-z][A-Za-z0-9_]*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly HashSet<string> SupportedProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "sqlserver",
        "postgres",
        "inmemory"
    };

    private static readonly HashSet<string> SupportedDuplicatePolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        "fail",
        "quarantine_duplicates"
    };

    private static readonly HashSet<string> SupportedLoadModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "full",
        "incremental"
    };

    private static readonly HashSet<string> SupportedFilterOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq",
        "neq",
        "is_null",
        "is_not_null"
    };

    private static readonly HashSet<string> AllowedTransforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "direct",
        "trim",
        "upper",
        "lower",
        "constant",
        "map_values",
        "coalesce",
        "template",
        "date_format",
        "decimal_format",
        "null_if_empty",
        "truncate"
    };

    private static readonly HashSet<string> SupportedOnUnmapped = new(StringComparer.OrdinalIgnoreCase)
    {
        "fail",
        "default",
        "quarantine"
    };

    private static readonly string[] LikelyPiiTokens =
    [
        "email",
        "phone",
        "mobile",
        "ssn",
        "taxid",
        "firstname",
        "first_name",
        "lastname",
        "last_name",
        "birthdate",
        "dob"
    ];

    public static MappingValidationResult Validate(
        MigrationMappingSpec spec,
        SchemaInventory inventory,
        bool requireApproval = false)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(inventory);
        MappingYamlSerializer.NormalizeNullCollections(spec);

        var errors = new List<string>();
        var warnings = new List<string>();

        if (!string.Equals(spec.SchemaVersion, MigrationMappingSpec.CurrentSchemaVersion, StringComparison.Ordinal))
        {
            errors.Add($"Unsupported mapping schemaVersion '{spec.SchemaVersion}'. Expected '{MigrationMappingSpec.CurrentSchemaVersion}'.");
        }

        if (string.IsNullOrWhiteSpace(spec.MigrationId) || !MigrationIdRegex.IsMatch(spec.MigrationId.Trim()))
        {
            errors.Add("migrationId must match ^[A-Za-z0-9][A-Za-z0-9_-]{1,63}$.");
        }

        if (string.IsNullOrWhiteSpace(spec.Source.Provider) || !SupportedProviders.Contains(spec.Source.Provider.Trim()))
        {
            errors.Add($"Unsupported source.provider '{spec.Source.Provider}'. Allowed: sqlserver, postgres, inmemory.");
        }

        if (!TryValidateTimezone(spec.Source.Timezone))
        {
            errors.Add($"Unrecognized source.timezone '{spec.Source.Timezone}'. Use 'UTC' or a valid IANA/system time zone ID.");
        }

        if (string.IsNullOrWhiteSpace(spec.Target.ApiVersion) || !ApiVersionRegex.IsMatch(spec.Target.ApiVersion.Trim()))
        {
            errors.Add($"Invalid target.apiVersion '{spec.Target.ApiVersion}'. Expected format like 'v60.0'.");
        }

        string operation = (spec.Target.Operation ?? "upsert").Trim();
        if (!operation.Equals("upsert", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Unsupported or destructive target.operation '{operation}'. v1 strictly permits 'upsert' only (R-12).");
        }

        if (string.IsNullOrWhiteSpace(spec.Target.ExternalIdField) ||
            !StrictIdentifierValidator.IsValid(spec.Target.ExternalIdField.Trim()))
        {
            errors.Add($"Invalid target.externalIdField '{spec.Target.ExternalIdField}'.");
        }

        if (string.IsNullOrWhiteSpace(spec.Target.DuplicateExternalIdPolicy) ||
            !SupportedDuplicatePolicies.Contains(spec.Target.DuplicateExternalIdPolicy.Trim()))
        {
            errors.Add($"Invalid target.duplicateExternalIdPolicy '{spec.Target.DuplicateExternalIdPolicy}'. Allowed: fail, quarantine_duplicates.");
        }

        if (spec.Entities.Count == 0)
        {
            errors.Add("mapping.yaml must define at least one entity mapping under 'entities'.");
        }

        var inventoryTables = inventory.Tables.ToDictionary(
            t => $"{t.Schema}.{t.Name}",
            t => t,
            StringComparer.OrdinalIgnoreCase);

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            ValidateEntity(entity, spec.Target, inventoryTables, errors, warnings);
        }

        IReadOnlyList<LoadExecutionStep> executionPlan = [];
        if (errors.Count == 0)
        {
            try
            {
                executionPlan = DependencyGraphSorter.BuildExecutionPlan(spec);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (requireApproval)
        {
            if (!MappingApprovalGate.TryVerifyApproval(spec, out string approvalError))
            {
                errors.Add(approvalError);
            }
        }
        else if (!MappingApprovalGate.TryVerifyApproval(spec, out string draftNotice))
        {
            warnings.Add($"Approval gate status: {draftNotice}");
        }

        return new MappingValidationResult(
            IsValid: errors.Count == 0,
            Errors: errors,
            Warnings: warnings,
            ExecutionPlan: executionPlan);
    }

    private static void ValidateEntity(
        EntityMappingSpec entity,
        TargetMappingConfig target,
        IReadOnlyDictionary<string, TableSchema> inventoryTables,
        List<string> errors,
        List<string> warnings)
    {
        string entityId = (entity.Id ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(entityId) || !MigrationIdRegex.IsMatch(entityId))
        {
            errors.Add($"Entity id '{entity.Id}' is invalid. Expected ^[A-Za-z0-9][A-Za-z0-9_-]{{1,63}}$.");
            return;
        }

        if (!StrictIdentifierValidator.IsValid(entity.SourceSchema))
        {
            errors.Add($"Entity '{entityId}': sourceSchema '{StrictIdentifierValidator.SanitizeSingleLine(entity.SourceSchema)}' fails strict SQL identifier allowlist.");
        }

        if (!StrictIdentifierValidator.IsValid(entity.SourceTable))
        {
            errors.Add($"Entity '{entityId}': sourceTable '{StrictIdentifierValidator.SanitizeSingleLine(entity.SourceTable)}' fails strict SQL identifier allowlist.");
        }

        string targetObj = (entity.TargetObject ?? string.Empty).Trim();
        if (!StrictIdentifierValidator.IsValid(targetObj))
        {
            errors.Add($"Entity '{entityId}': invalid targetObject '{StrictIdentifierValidator.SanitizeSingleLine(targetObj)}'.");
        }
        else if (SalesforceFieldCatalog.IsCustomObject(targetObj) && !target.AllowCustomObjects)
        {
            errors.Add($"Entity '{entityId}': targetObject '{targetObj}' is a custom object, which requires target.allowCustomObjects = true.");
        }
        else if (!SalesforceFieldCatalog.IsCustomObject(targetObj) && !SalesforceFieldCatalog.IsKnownStandardObject(targetObj))
        {
            warnings.Add($"Entity '{entityId}': targetObject '{targetObj}' is outside the built-in standard CRM object catalog; verify org metadata manually.");
        }

        string loadMode = (entity.LoadMode ?? "incremental").Trim();
        if (!SupportedLoadModes.Contains(loadMode))
        {
            errors.Add($"Entity '{entityId}': unsupported loadMode '{loadMode}'. Allowed: full, incremental.");
        }

        if (entity.WatermarkOverlapSeconds < 0 || entity.WatermarkOverlapSeconds > 86_400)
        {
            errors.Add($"Entity '{entityId}': watermarkOverlapSeconds must be between 0 and 86400.");
        }

        string tableKey = $"{entity.SourceSchema}.{entity.SourceTable}";
        if (!inventoryTables.TryGetValue(tableKey, out TableSchema? tableSchema))
        {
            errors.Add($"Entity '{entityId}': source table '{tableKey}' was not found in inventory.json.");
            return;
        }

        var columnsByName = tableSchema.Columns.ToDictionary(
            c => c.Name,
            c => c,
            StringComparer.OrdinalIgnoreCase);

        ValidateSourceColumnReference(entityId, "sourceKeyColumn", entity.SourceKeyColumn, columnsByName, required: true, errors);

        if (loadMode.Equals("incremental", StringComparison.OrdinalIgnoreCase))
        {
            ValidateSourceColumnReference(entityId, "watermarkColumn", entity.WatermarkColumn, columnsByName, required: true, errors);
        }
        else if (!string.IsNullOrWhiteSpace(entity.WatermarkColumn))
        {
            ValidateSourceColumnReference(entityId, "watermarkColumn", entity.WatermarkColumn, columnsByName, required: false, errors);
        }

        if (!string.IsNullOrWhiteSpace(entity.ParentSortKey))
        {
            ValidateSourceColumnReference(entityId, "parentSortKey", entity.ParentSortKey, columnsByName, required: false, errors);
        }

        if (entity.Filter is not null)
        {
            ValidateSourceColumnReference(entityId, "filter.column", entity.Filter.Column, columnsByName, required: true, errors);
            string filterOp = (entity.Filter.Op ?? string.Empty).Trim();
            if (!SupportedFilterOps.Contains(filterOp))
            {
                errors.Add($"Entity '{entityId}': unsupported filter.op '{filterOp}'. Allowed: eq, neq, is_null, is_not_null.");
            }
            else if ((filterOp.Equals("eq", StringComparison.OrdinalIgnoreCase) ||
                      filterOp.Equals("neq", StringComparison.OrdinalIgnoreCase)) &&
                     entity.Filter.Value is null)
            {
                errors.Add($"Entity '{entityId}': filter.op '{filterOp}' requires a non-null filter.value.");
            }
        }

        string extIdHeader = entity.EffectiveExternalIdField(target);
        if (!StrictIdentifierValidator.IsValid(extIdHeader))
        {
            errors.Add($"Entity '{entityId}': invalid externalIdField '{extIdHeader}'.");
        }

        if (entity.Fields.Count == 0)
        {
            errors.Add($"Entity '{entityId}': must declare at least one field mapping.");
            return;
        }

        var mappedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasChildParentLookup = false;

        foreach (FieldMappingSpec field in entity.Fields)
        {
            string targetHeader = (field.Target ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(targetHeader) || !SalesforceHeaderRegex.IsMatch(targetHeader))
            {
                errors.Add($"Entity '{entityId}': invalid target field header '{field.Target}'.");
                continue;
            }

            if (!mappedTargets.Add(targetHeader))
            {
                errors.Add($"Entity '{entityId}': duplicate target field header '{targetHeader}'.");
            }

            if (SalesforceFieldCatalog.TryParseRelationshipHeader(
                    targetObj,
                    targetHeader,
                    out _,
                    out string refParentObj,
                    out _) &&
                !refParentObj.Equals(targetObj, StringComparison.OrdinalIgnoreCase))
            {
                hasChildParentLookup = true;
            }

            ValidateFieldMapping(entityId, targetObj, field, columnsByName, errors, warnings);
        }

        if (!mappedTargets.Contains(extIdHeader))
        {
            errors.Add($"Entity '{entityId}': externalIdField '{extIdHeader}' must be included in fields.");
        }

        foreach (string pass2Header in entity.SelfReferencePass2Fields)
        {
            if (!mappedTargets.Contains(pass2Header.Trim()))
            {
                errors.Add($"Entity '{entityId}': selfReferencePass2Fields entry '{pass2Header}' is not present in fields.");
            }
        }

        if (hasChildParentLookup && string.IsNullOrWhiteSpace(entity.ParentSortKey))
        {
            warnings.Add(
                $"Entity '{entityId}': maps parent lookup relationship(s) without 'parentSortKey'; sorting by parent key is recommended to mitigate Salesforce UNABLE_TO_LOCK_ROW (R-06).");
        }

        var pass2Set = new HashSet<string>(entity.SelfReferencePass2Fields, StringComparer.OrdinalIgnoreCase);
        foreach (SalesforceStandardFieldConstraint constraint in SalesforceFieldCatalog.GetConstraintsForObject(targetObj))
        {
            if (constraint.RequiredOnCreate && (!mappedTargets.Contains(constraint.FieldName) || pass2Set.Contains(constraint.FieldName)))
            {
                errors.Add(
                    $"Entity '{entityId}': required Salesforce {targetObj} field '{constraint.FieldName}' must be mapped in Pass 1.");
            }
        }
    }

    private static void ValidateFieldMapping(
        string entityId,
        string targetObject,
        FieldMappingSpec field,
        IReadOnlyDictionary<string, ColumnSchema> columnsByName,
        List<string> errors,
        List<string> warnings)
    {
        string targetHeader = field.Target.Trim();
        string transform = (field.Transform ?? "direct").Trim();

        if (!AllowedTransforms.Contains(transform))
        {
            errors.Add($"Entity '{entityId}' field '{targetHeader}': unsupported transform '{transform}'.");
            return;
        }

        if (field.Confidence is < 0.0 or > 1.0 || double.IsNaN(field.Confidence))
        {
            errors.Add($"Entity '{entityId}' field '{targetHeader}': confidence must be between 0.0 and 1.0.");
        }
        else if (field.Confidence < 0.80)
        {
            warnings.Add(
                $"Entity '{entityId}' field '{targetHeader}': low AI mapping confidence ({field.Confidence:F2}); verify domain semantics carefully during human review.");
        }

        if (string.IsNullOrWhiteSpace(field.Rationale))
        {
            errors.Add($"Entity '{entityId}' field '{targetHeader}': non-empty 'rationale' is required for human auditability (R-01).");
        }

        var referencedColumns = new List<ColumnSchema>();

        if (transform.Equals("constant", StringComparison.OrdinalIgnoreCase))
        {
            if (!field.Args.TryGetValue("value", out string? constVal) || constVal is null)
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': transform 'constant' requires args.value.");
            }
        }
        else if (transform.Equals("coalesce", StringComparison.OrdinalIgnoreCase) ||
                 transform.Equals("template", StringComparison.OrdinalIgnoreCase))
        {
            List<string> srcNames = field.Sources.Count > 0
                ? field.Sources
                : (!string.IsNullOrWhiteSpace(field.Source) ? [field.Source] : []);

            if (srcNames.Count == 0)
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': transform '{transform}' requires 'sources' (or 'source').");
            }

            foreach (string rawSrc in srcNames)
            {
                ColumnSchema? col = ValidateSourceColumnReference(entityId, $"field '{targetHeader}'", rawSrc, columnsByName, required: true, errors);
                if (col is not null)
                {
                    referencedColumns.Add(col);
                }
            }

            if (transform.Equals("template", StringComparison.OrdinalIgnoreCase) &&
                (!field.Args.TryGetValue("pattern", out string? pattern) || string.IsNullOrWhiteSpace(pattern)))
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': transform 'template' requires args.pattern.");
            }
        }
        else
        {
            ColumnSchema? col = ValidateSourceColumnReference(entityId, $"field '{targetHeader}'", field.Source, columnsByName, required: true, errors);
            if (col is not null)
            {
                referencedColumns.Add(col);
            }
        }

        if (transform.Equals("map_values", StringComparison.OrdinalIgnoreCase))
        {
            if (field.ValueMap.Count == 0)
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': transform 'map_values' requires a non-empty 'valueMap'.");
            }

            string onUnmapped = (field.OnUnmapped ?? string.Empty).Trim();
            if (!SupportedOnUnmapped.Contains(onUnmapped))
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': invalid onUnmapped '{onUnmapped}'. Allowed: fail, default, quarantine.");
            }
            else if (onUnmapped.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                     !field.Args.ContainsKey("defaultValue"))
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': onUnmapped='default' requires args.defaultValue.");
            }
        }

        if (transform.Equals("truncate", StringComparison.OrdinalIgnoreCase))
        {
            if (!field.Args.TryGetValue("maxLength", out string? rawMax) ||
                !int.TryParse(rawMax, out int parsedMax) ||
                parsedMax <= 0)
            {
                errors.Add($"Entity '{entityId}' field '{targetHeader}': transform 'truncate' requires positive integer args.maxLength.");
            }
        }

        SalesforceStandardFieldConstraint? sfConstraint = SalesforceFieldCatalog.TryGetFieldConstraint(targetObject, targetHeader);
        if (sfConstraint?.MaxLength is int sfMaxLen &&
            !transform.Equals("truncate", StringComparison.OrdinalIgnoreCase))
        {
            foreach (ColumnSchema srcCol in referencedColumns)
            {
                int? effectiveSrcMax = srcCol.Profile?.MaxLength ?? (srcCol.MaxLength == -1 ? int.MaxValue : srcCol.MaxLength);
                if (effectiveSrcMax.HasValue && effectiveSrcMax.Value > sfMaxLen)
                {
                    string displaySrcLen = srcCol.MaxLength == -1 ? "MAX" : effectiveSrcMax.Value.ToString();
                    warnings.Add(
                        $"Entity '{entityId}' field '{targetHeader}': source column '{srcCol.Name}' max length ({displaySrcLen}) exceeds Salesforce {targetObject}.{targetHeader} limit ({sfMaxLen}) without 'truncate' transform (DQ-05).");
                }
            }
        }

        if (!field.Pii && IsLikelyPiiField(targetHeader, referencedColumns))
        {
            warnings.Add(
                $"Entity '{entityId}' field '{targetHeader}': appears to carry personal data; consider setting 'pii: true' so DLQ diagnostics redact values (R-02).");
        }
    }

    private static ColumnSchema? ValidateSourceColumnReference(
        string entityId,
        string propertyLabel,
        string? columnName,
        IReadOnlyDictionary<string, ColumnSchema> columnsByName,
        bool required,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            if (required)
            {
                errors.Add($"Entity '{entityId}': {propertyLabel} is required.");
            }

            return null;
        }

        string trimmed = columnName.Trim();
        if (!StrictIdentifierValidator.IsValid(trimmed))
        {
            errors.Add(
                $"Entity '{entityId}': {propertyLabel} '{StrictIdentifierValidator.SanitizeSingleLine(trimmed)}' fails strict SQL identifier allowlist.");
            return null;
        }

        if (!columnsByName.TryGetValue(trimmed, out ColumnSchema? col))
        {
            errors.Add(
                $"Entity '{entityId}': {propertyLabel} references column '{trimmed}' which does not exist on source table.");
            return null;
        }

        return col;
    }

    private static bool IsLikelyPiiField(string targetHeader, IReadOnlyList<ColumnSchema> sourceCols)
    {
        string lowerTarget = targetHeader.ToLowerInvariant();
        if (LikelyPiiTokens.Any(tok => lowerTarget.Contains(tok, StringComparison.Ordinal)))
        {
            return true;
        }

        foreach (ColumnSchema col in sourceCols)
        {
            string lowerCol = col.Name.ToLowerInvariant();
            if (LikelyPiiTokens.Any(tok => lowerCol.Contains(tok, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryValidateTimezone(string? timezone)
    {
        if (string.IsNullOrWhiteSpace(timezone))
        {
            return false;
        }

        string trimmed = timezone.Trim();
        if (trimmed.Equals("UTC", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(trimmed);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }
}
