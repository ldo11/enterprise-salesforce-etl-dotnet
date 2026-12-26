using System.Globalization;
using System.Text;

namespace GuidewireSalesforceEtl.Core.Migration.Inventory;

/// <summary>
/// Renders a deterministic, zero-PII Markdown database specification (`db-schema-doc.md`)
/// with a Mermaid ER diagram, column catalog, FK provenance/confidence, indexes, and warnings.
/// </summary>
public static class DbDocumentRenderer
{
    public static string RenderMarkdown(SchemaInventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);

        List<TableSchema> orderedTables = inventory.Tables
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int totalColumns = orderedTables.Sum(t => t.Columns.Count);
        int explicitFks = orderedTables.Sum(t =>
            t.ForeignKeys.Count(f => !string.Equals(f.Source, ForeignKeySchema.SourceHeuristic, StringComparison.OrdinalIgnoreCase)));
        int heuristicFks = orderedTables.Sum(t =>
            t.ForeignKeys.Count(f => string.Equals(f.Source, ForeignKeySchema.SourceHeuristic, StringComparison.OrdinalIgnoreCase)));

        var sb = new StringBuilder(4096);
        AppendLf(sb, "# Database Schema Documentation");
        AppendLf(sb);
        AppendLf(sb, $"- **Schema Version**: `{inventory.SchemaVersion}`");
        AppendLf(sb, $"- **Source Kind**: `{inventory.SourceKind}`");
        AppendLf(sb, string.Create(CultureInfo.InvariantCulture, $"- **Scanned At (UTC)**: `{inventory.ScannedAtUtc:yyyy-MM-ddTHH:mm:ssZ}`"));
        AppendLf(sb, string.Create(CultureInfo.InvariantCulture, $"- **Tables Discovered**: `{orderedTables.Count}` (`{totalColumns}` columns)"));
        AppendLf(sb, string.Create(CultureInfo.InvariantCulture, $"- **Foreign Keys**: `{explicitFks}` explicit (`db_constraint`/`orm`), `{heuristicFks}` inferred (`heuristic`, confidence `< 0.80`)"));
        AppendLf(sb, "- **Privacy Guarantee**: Zero raw row samples and zero secret values included.");
        AppendLf(sb);

        List<string> allWarnings = inventory.Warnings
            .Concat(orderedTables.SelectMany(t => t.Warnings))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (allWarnings.Count > 0)
        {
            AppendLf(sb, "## Warnings & Pre-Migration Risk Notes");
            AppendLf(sb);
            foreach (string warning in allWarnings)
            {
                AppendLf(sb, $"- {EscapeMarkdownInline(warning)}");
            }

            AppendLf(sb);
        }

        AppendLf(sb, "## Entity-Relationship Diagram");
        AppendLf(sb);
        AppendLf(sb, "```mermaid");
        AppendLf(sb, "erDiagram");
        foreach (TableSchema table in orderedTables)
        {
            string nodeId = ToMermaidEntityId(table.Schema, table.Name);
            var fkCols = new HashSet<string>(table.ForeignKeys.Select(f => f.Column), StringComparer.OrdinalIgnoreCase);
            AppendLf(sb, $"    {nodeId} {{");
            foreach (ColumnSchema col in table.Columns)
            {
                string mermaidType = ToMermaidType(col.DataType);
                string keyMarker = col.IsPrimaryKey
                    ? " PK"
                    : fkCols.Contains(col.Name)
                        ? " FK"
                        : string.Empty;
                AppendLf(sb, $"        {mermaidType} {SanitizeMermaidToken(col.Name)}{keyMarker}");
            }

            AppendLf(sb, "    }");
        }

        foreach (TableSchema table in orderedTables)
        {
            string childNode = ToMermaidEntityId(table.Schema, table.Name);
            foreach (ForeignKeySchema fk in table.ForeignKeys
                         .OrderBy(f => f.Column, StringComparer.OrdinalIgnoreCase))
            {
                string parentNode = ToMermaidEntityId(fk.RefSchema, fk.RefTable);
                string label = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{fk.Column} ({fk.Source} {fk.Confidence:F2})");
                AppendLf(sb, $"    {parentNode} ||--o{{ {childNode} : \"{label}\"");
            }
        }

        AppendLf(sb, "```");
        AppendLf(sb);

        AppendLf(sb, "## Table Catalog");
        AppendLf(sb);

        foreach (TableSchema table in orderedTables)
        {
            AppendLf(sb, $"### `{table.Schema}.{table.Name}`");
            AppendLf(sb);
            AppendLf(sb, $"- **Origin**: `{table.Origin}`");
            AppendLf(sb);
            AppendLf(sb, "| Column | Data Type | Max Length | Nullable | PK | Collation | Sample-Free Profile |");
            AppendLf(sb, "|---|---|---:|:---:|:---:|---|---|");
            foreach (ColumnSchema col in table.Columns)
            {
                string maxLen = col.MaxLength.HasValue
                    ? col.MaxLength.Value == -1
                        ? "MAX"
                        : col.MaxLength.Value.ToString(CultureInfo.InvariantCulture)
                    : "-";
                string typeDisplay = FormatDataType(col);
                string nullable = col.Nullable ? "YES" : "NO";
                string pk = col.IsPrimaryKey ? "PK" : "-";
                string collation = string.IsNullOrWhiteSpace(col.Collation) ? "-" : $"`{col.Collation}`";
                string profile = FormatProfile(col.Profile);
                AppendLf(sb, $"| `{col.Name}` | `{typeDisplay}` | {maxLen} | {nullable} | {pk} | {collation} | {profile} |");
            }

            AppendLf(sb);

            if (table.ForeignKeys.Count > 0)
            {
                AppendLf(sb, "#### Foreign Keys");
                AppendLf(sb);
                AppendLf(sb, "| Column | References | Source | Confidence |");
                AppendLf(sb, "|---|---|---|---:|");
                foreach (ForeignKeySchema fk in table.ForeignKeys
                             .OrderBy(f => f.Column, StringComparer.OrdinalIgnoreCase))
                {
                    string conf = fk.Confidence.ToString("F2", CultureInfo.InvariantCulture);
                    AppendLf(sb, $"| `{fk.Column}` | `{fk.RefSchema}.{fk.RefTable}.{fk.RefColumn}` | `{fk.Source}` | {conf} |");
                }

                AppendLf(sb);
            }

            if (table.Indexes.Count > 0)
            {
                AppendLf(sb, "#### Indexes");
                AppendLf(sb);
                AppendLf(sb, "| Index | Unique | Key Columns | Included Columns |");
                AppendLf(sb, "|---|:---:|---|---|");
                foreach (IndexSchema ix in table.Indexes
                             .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
                {
                    string unique = ix.IsUnique ? "YES" : "NO";
                    string keys = ix.KeyColumns.Count > 0 ? string.Join(", ", ix.KeyColumns.Select(k => $"`{k}`")) : "-";
                    string included = ix.IncludedColumns.Count > 0 ? string.Join(", ", ix.IncludedColumns.Select(c => $"`{c}`")) : "-";
                    AppendLf(sb, $"| `{ix.Name}` | {unique} | {keys} | {included} |");
                }

                AppendLf(sb);
            }
        }

        if (inventory.DiscoveredConfigKeys.Count > 0)
        {
            AppendLf(sb, "## Discovered Configuration Keys (Values Omitted)");
            AppendLf(sb);
            foreach (string key in inventory.DiscoveredConfigKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                AppendLf(sb, $"- `{EscapeMarkdownInline(key)}`");
            }

            AppendLf(sb);
        }

        return sb.ToString();
    }

    private static string FormatDataType(ColumnSchema col)
    {
        if (col.NumericPrecision.HasValue && col.NumericScale.HasValue)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{col.DataType}({col.NumericPrecision.Value},{col.NumericScale.Value})");
        }

        return col.DataType;
    }

    private static string FormatProfile(ColumnProfile? profile)
    {
        if (profile is null)
        {
            return "-";
        }

        string lenPart = profile.MinLength.HasValue && profile.MaxLength.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $", len={profile.MinLength.Value}..{profile.MaxLength.Value}")
            : string.Empty;

        string maxGroupPart = profile.MaxFrequency.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $", maxGroup={profile.MaxFrequency.Value}")
            : string.Empty;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"rows={profile.RowCount}, nullRate={profile.NullRate:P1}, distinct={profile.DistinctCount}{lenPart}{maxGroupPart}");
    }

    private static string ToMermaidEntityId(string schema, string table)
    {
        string combined = string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(schema, "public", StringComparison.OrdinalIgnoreCase)
            ? table
            : $"{schema}_{table}";

        return SanitizeMermaidToken(combined);
    }

    private static string ToMermaidType(string dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType))
        {
            return "string";
        }

        string token = SanitizeMermaidToken(dataType.Split([' ', '('], StringSplitOptions.RemoveEmptyEntries)[0]);
        return string.IsNullOrEmpty(token) ? "string" : token.ToLowerInvariant();
    }

    private static string SanitizeMermaidToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.Length == 0 ? "item" : sb.ToString();
    }

    private static string EscapeMarkdownInline(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static void AppendLf(StringBuilder sb, string line = "")
    {
        sb.Append(line);
        sb.Append('\n');
    }
}
