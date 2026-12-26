using System.Text.Json;
using System.Text.Json.Serialization;
using GuidewireSalesforceEtl.Core.Migration.Security;

namespace GuidewireSalesforceEtl.Core.Migration.Inventory;

public static class SchemaInventorySerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(SchemaInventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);

        string json = JsonSerializer.Serialize(inventory, SerializerOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        if (StrictIdentifierValidator.ContainsSecretValuePattern(json))
        {
            throw new InvalidOperationException(
                "Security guard blocked inventory serialization: potential secret or credential pattern detected.");
        }

        return json + "\n";
    }

    public static SchemaInventory Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Inventory JSON cannot be empty.", nameof(json));
        }

        SchemaInventory? inventory = JsonSerializer.Deserialize<SchemaInventory>(json, SerializerOptions);
        if (inventory is null)
        {
            throw new InvalidOperationException("Failed to deserialize SchemaInventory JSON.");
        }

        if (!string.Equals(inventory.SchemaVersion, SchemaInventory.CurrentSchemaVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported inventory schemaVersion '{inventory.SchemaVersion}'. Expected '{SchemaInventory.CurrentSchemaVersion}'.");
        }

        if (inventory.Tables is null)
        {
            throw new InvalidOperationException("Inventory JSON is missing required 'tables' collection.");
        }

        return inventory;
    }
}
