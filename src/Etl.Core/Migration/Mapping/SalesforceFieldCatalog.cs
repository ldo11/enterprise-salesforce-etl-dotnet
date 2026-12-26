namespace GuidewireSalesforceEtl.Core.Migration.Mapping;

public enum SalesforceFieldKind
{
    Text = 0,
    Email = 1,
    Phone = 2,
    Decimal = 3,
    Integer = 4,
    Date = 5,
    DateTime = 6,
    Boolean = 7,
    Picklist = 8
}

public sealed record SalesforceStandardFieldConstraint(
    string ObjectName,
    string FieldName,
    SalesforceFieldKind Kind,
    int? MaxLength,
    bool RequiredOnCreate,
    bool NonNegative = false);

/// <summary>
/// Built-in metadata catalog for standard Salesforce CRM objects (Account, Contact, Opportunity,
/// Case, Lead, Asset) used by MappingValidator, PreLoadDataQualityChecker, MetadataPlanGenerator,
/// and schema-driven MockSalesforceBulkClient.
/// </summary>
public static class SalesforceFieldCatalog
{
    private static readonly HashSet<string> StandardObjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "Account",
        "Contact",
        "Opportunity",
        "Case",
        "Lead",
        "Asset",
        "Campaign",
        "Contract",
        "Order",
        "Product2",
        "Task"
    };

    private static readonly IReadOnlyDictionary<string, string> KeyPrefixes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Account"] = "001",
            ["Contact"] = "003",
            ["Opportunity"] = "006",
            ["Case"] = "500",
            ["Lead"] = "00Q",
            ["Asset"] = "02i",
            ["Campaign"] = "701",
            ["Contract"] = "800",
            ["Order"] = "801",
            ["Product2"] = "01t",
            ["Task"] = "00T"
        };

    private static readonly IReadOnlyDictionary<string, string> RelationshipTargetObjects =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Account"] = "Account",
            ["Parent"] = "Account",
            ["Contact"] = "Contact",
            ["ReportsTo"] = "Contact",
            ["Opportunity"] = "Opportunity",
            ["Case"] = "Case",
            ["ParentCase"] = "Case",
            ["Asset"] = "Asset",
            ["Contract"] = "Contract"
        };

    private static readonly IReadOnlyList<SalesforceStandardFieldConstraint> AllConstraints =
    [
        // Account
        new("Account", "Name", SalesforceFieldKind.Text, 255, RequiredOnCreate: true),
        new("Account", "Type", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Account", "AccountNumber", SalesforceFieldKind.Text, 40, RequiredOnCreate: false),
        new("Account", "Industry", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Account", "BillingStreet", SalesforceFieldKind.Text, 255, RequiredOnCreate: false),
        new("Account", "BillingCity", SalesforceFieldKind.Text, 40, RequiredOnCreate: false),
        new("Account", "BillingState", SalesforceFieldKind.Text, 80, RequiredOnCreate: false),
        new("Account", "BillingPostalCode", SalesforceFieldKind.Text, 20, RequiredOnCreate: false),
        new("Account", "BillingCountry", SalesforceFieldKind.Text, 80, RequiredOnCreate: false),
        new("Account", "Phone", SalesforceFieldKind.Phone, 40, RequiredOnCreate: false),
        new("Account", "Website", SalesforceFieldKind.Text, 255, RequiredOnCreate: false),
        new("Account", "AnnualRevenue", SalesforceFieldKind.Decimal, null, RequiredOnCreate: false, NonNegative: true),
        new("Account", "NumberOfEmployees", SalesforceFieldKind.Integer, null, RequiredOnCreate: false, NonNegative: true),
        new("Account", "Description", SalesforceFieldKind.Text, 32_000, RequiredOnCreate: false),

        // Contact
        new("Contact", "FirstName", SalesforceFieldKind.Text, 40, RequiredOnCreate: false),
        new("Contact", "LastName", SalesforceFieldKind.Text, 80, RequiredOnCreate: true),
        new("Contact", "Email", SalesforceFieldKind.Email, 80, RequiredOnCreate: false),
        new("Contact", "Phone", SalesforceFieldKind.Phone, 40, RequiredOnCreate: false),
        new("Contact", "MobilePhone", SalesforceFieldKind.Phone, 40, RequiredOnCreate: false),
        new("Contact", "Title", SalesforceFieldKind.Text, 128, RequiredOnCreate: false),
        new("Contact", "Department", SalesforceFieldKind.Text, 80, RequiredOnCreate: false),

        // Opportunity
        new("Opportunity", "Name", SalesforceFieldKind.Text, 120, RequiredOnCreate: true),
        new("Opportunity", "StageName", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: true),
        new("Opportunity", "CloseDate", SalesforceFieldKind.Date, null, RequiredOnCreate: true),
        new("Opportunity", "Amount", SalesforceFieldKind.Decimal, null, RequiredOnCreate: false, NonNegative: true),
        new("Opportunity", "Type", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Opportunity", "LeadSource", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Opportunity", "Description", SalesforceFieldKind.Text, 32_000, RequiredOnCreate: false),

        // Case
        new("Case", "Subject", SalesforceFieldKind.Text, 255, RequiredOnCreate: false),
        new("Case", "Status", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: true),
        new("Case", "Origin", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: true),
        new("Case", "Priority", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Case", "Type", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Case", "Description", SalesforceFieldKind.Text, 32_000, RequiredOnCreate: false),
        new("Case", "SuppliedEmail", SalesforceFieldKind.Email, 80, RequiredOnCreate: false),

        // Lead
        new("Lead", "FirstName", SalesforceFieldKind.Text, 40, RequiredOnCreate: false),
        new("Lead", "LastName", SalesforceFieldKind.Text, 80, RequiredOnCreate: true),
        new("Lead", "Company", SalesforceFieldKind.Text, 255, RequiredOnCreate: true),
        new("Lead", "Status", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: true),
        new("Lead", "Email", SalesforceFieldKind.Email, 80, RequiredOnCreate: false),
        new("Lead", "Phone", SalesforceFieldKind.Phone, 40, RequiredOnCreate: false),

        // Asset
        new("Asset", "Name", SalesforceFieldKind.Text, 255, RequiredOnCreate: true),
        new("Asset", "SerialNumber", SalesforceFieldKind.Text, 80, RequiredOnCreate: false),
        new("Asset", "Status", SalesforceFieldKind.Picklist, 255, RequiredOnCreate: false),
        new("Asset", "Price", SalesforceFieldKind.Decimal, null, RequiredOnCreate: false, NonNegative: true),
        new("Asset", "InstallDate", SalesforceFieldKind.Date, null, RequiredOnCreate: false)
    ];

    public static bool IsCustomObject(string objectName) =>
        !string.IsNullOrWhiteSpace(objectName) &&
        objectName.Trim().EndsWith("__c", StringComparison.OrdinalIgnoreCase);

    public static bool IsKnownStandardObject(string objectName) =>
        !string.IsNullOrWhiteSpace(objectName) &&
        StandardObjects.Contains(objectName.Trim());

    public static string GetKeyPrefix(string objectName) =>
        KeyPrefixes.TryGetValue(objectName, out string? prefix) ? prefix : "a00";

    public static IReadOnlyList<SalesforceStandardFieldConstraint> GetConstraintsForObject(string objectName) =>
        AllConstraints
            .Where(c => c.ObjectName.Equals(objectName, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public static SalesforceStandardFieldConstraint? TryGetFieldConstraint(string objectName, string fieldHeader) =>
        AllConstraints.FirstOrDefault(c =>
            c.ObjectName.Equals(objectName, StringComparison.OrdinalIgnoreCase) &&
            c.FieldName.Equals(fieldHeader, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Parses a Bulk API 2.0 relationship header such as <c>Account.Legacy_ID__c</c>,
    /// <c>Parent.Legacy_ID__c</c>, or <c>Custom_Lookup__r.Legacy_ID__c</c>.
    /// RecordType.DeveloperName is recognized as a metadata lookup rather than an entity row dependency.
    /// </summary>
    public static bool TryParseRelationshipHeader(
        string sourceObjectName,
        string targetHeader,
        out string relationshipName,
        out string targetParentObject,
        out string referencedExternalIdField)
    {
        relationshipName = string.Empty;
        targetParentObject = string.Empty;
        referencedExternalIdField = string.Empty;

        if (string.IsNullOrWhiteSpace(targetHeader))
        {
            return false;
        }

        int dotIdx = targetHeader.IndexOf('.');
        if (dotIdx <= 0 || dotIdx >= targetHeader.Length - 1)
        {
            return false;
        }

        string rel = targetHeader[..dotIdx].Trim();
        string extField = targetHeader[(dotIdx + 1)..].Trim();

        if (rel.Equals("RecordType", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        relationshipName = rel;
        referencedExternalIdField = extField;

        if (rel.Equals("Parent", StringComparison.OrdinalIgnoreCase))
        {
            targetParentObject = sourceObjectName.Equals("Case", StringComparison.OrdinalIgnoreCase)
                ? "Case"
                : "Account";
            return true;
        }

        if (RelationshipTargetObjects.TryGetValue(rel, out string? mappedObj))
        {
            targetParentObject = mappedObj;
            return true;
        }

        if (rel.EndsWith("__r", StringComparison.OrdinalIgnoreCase) && rel.Length > 3)
        {
            string baseName = rel[..^3];
            targetParentObject = StandardObjects.Contains(baseName)
                ? baseName
                : $"{baseName}__c";
            return true;
        }

        targetParentObject = rel;
        return true;
    }
}
