# Salesforce Target Org Metadata & Pre-Flight Plan

- **Migration ID**: `acme-billing-crm`
- **Target API Version**: `v60.0`
- **Operation**: `upsert` (Upsert-only; destructive deletes prohibited)
- **Approval Status**: `approved` (by `ldo11 (Acme Billing CRM Reference)`)
- **Target Environment Policy**: Sandbox / Developer / Scratch org ONLY (`*.sandbox.my.salesforce.com`, `*.develop.my.salesforce.com`, `*.scratch.my.salesforce.com`). Production orgs are hard-blocked.

## 1. Required External ID Custom Fields

Provision and deploy the following External ID fields in the target Sandbox/Developer org before running live Bulk API 2.0 upserts:

| Salesforce Object | API Field Name | Recommended Type | Attributes |
|---|---|---|---|
| `Account` | `Legacy_ID__c` | `Text(80)` | `External ID`, `Unique (Case-Insensitive)`, `Indexed` |
| `Case` | `Legacy_ID__c` | `Text(80)` | `External ID`, `Unique (Case-Insensitive)`, `Indexed` |
| `Contact` | `Legacy_ID__c` | `Text(80)` | `External ID`, `Unique (Case-Insensitive)`, `Indexed` |
| `Opportunity` | `Legacy_ID__c` | `Text(80)` | `External ID`, `Unique (Case-Insensitive)`, `Indexed` |

## 2. Additional Custom Objects & Custom Fields

No additional custom objects or non-External-ID custom fields are required (100% standard Salesforce objects and fields).

## 3. Required Picklist Values

Verify that the following active picklist values exist on the target RecordTypes in Sandbox before running:

| Salesforce Object | Picklist Field | Required Target Values | Unmapped Policy |
|---|---|---|---|
| `Account` | `Type` | `Customer - Channel`, `Customer - Direct`, `Prospect` | `fail` |
| `Opportunity` | `StageName` | `Closed Lost`, `Closed Won`, `Negotiation/Review`, `Qualification` | `fail` |
| `Case` | `Status` | `Closed`, `Escalated`, `New`, `Working` | `quarantine` |
| `Case` | `Origin` | `Email`, `Phone`, `Web` | `default` |
| `Case` | `Priority` | `High`, `Low`, `Medium` | `default` |

## 4. Topological Bulk API 2.0 Execution Plan

| Step | Entity ID | Target Object | Pass | Mode | Headers Uploaded |
|---:|---|---|---:|---|---|
| 1 | `account` | `Account` | 1 | Primary Upsert | `Legacy_ID__c`, `Name`, `Type`, `BillingCity`, `BillingCountry`, `AnnualRevenue` |
| 2 | `account` | `Account` | 2 | Self-FK Pass 2 Update | `Legacy_ID__c`, `Parent.Legacy_ID__c` |
| 3 | `contact` | `Contact` | 1 | Primary Upsert | `Legacy_ID__c`, `Account.Legacy_ID__c`, `FirstName`, `LastName`, `Email`, `Phone`, `Title` |
| 4 | `opportunity` | `Opportunity` | 1 | Primary Upsert | `Legacy_ID__c`, `Account.Legacy_ID__c`, `Name`, `StageName`, `Amount`, `CloseDate`, `Description` |
| 5 | `case` | `Case` | 1 | Primary Upsert | `Legacy_ID__c`, `Account.Legacy_ID__c`, `Contact.Legacy_ID__c`, `Subject`, `Status`, `Origin`, `Priority` |

## 5. Pre-Flight Warnings & Field-Length Review

- Entity 'case' field 'Contact.Legacy_ID__c': low AI mapping confidence (0.78); verify domain semantics carefully during human review.
