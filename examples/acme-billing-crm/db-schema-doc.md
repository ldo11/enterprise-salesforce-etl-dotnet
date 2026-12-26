# Database Schema Documentation

- **Schema Version**: `1.0`
- **Source Kind**: `ddl`
- **Scanned At (UTC)**: `2026-12-25T18:30:00Z`
- **Tables Discovered**: `4` (`34` columns)
- **Foreign Keys**: `4` explicit (`db_constraint`/`orm`), `1` inferred (`heuristic`, confidence `< 0.80`)
- **Privacy Guarantee**: Zero raw row samples and zero secret values included.

## Entity-Relationship Diagram

```mermaid
erDiagram
    crm_billing_contacts {
        varchar contact_id PK
        varchar org_id FK
        varchar first_name
        varchar last_name
        varchar work_email
        varchar work_phone
        varchar job_title
        timestamptz updated_at
    }
    crm_organizations {
        varchar org_id PK
        varchar parent_org_id FK
        varchar display_name
        varchar legal_name
        varchar customer_segment
        varchar billing_city
        varchar billing_country
        numeric arr_usd
        boolean is_deleted
        timestamptz updated_at
    }
    crm_subscriptions {
        varchar subscription_id PK
        varchar org_id FK
        varchar plan_code
        varchar subscription_name
        varchar billing_status
        numeric mrr_usd
        date renewal_date
        timestamptz updated_at
    }
    crm_support_cases {
        varchar case_number PK
        varchar org_id FK
        varchar billing_contact_id FK
        varchar subject
        varchar ticket_status
        varchar intake_channel
        varchar severity_level
        timestamptz updated_at
    }
    crm_organizations ||--o{ crm_billing_contacts : "org_id (db_constraint 1.00)"
    crm_organizations ||--o{ crm_organizations : "parent_org_id (db_constraint 1.00)"
    crm_organizations ||--o{ crm_subscriptions : "org_id (db_constraint 1.00)"
    crm_billing_contacts ||--o{ crm_support_cases : "billing_contact_id (heuristic 0.74)"
    crm_organizations ||--o{ crm_support_cases : "org_id (db_constraint 1.00)"
```

## Table Catalog

### `public.crm_billing_contacts`

- **Origin**: `ddl`

| Column | Data Type | Max Length | Nullable | PK | Collation | Sample-Free Profile |
|---|---|---:|:---:|:---:|---|---|
| `contact_id` | `VARCHAR` | 40 | NO | PK | - | - |
| `org_id` | `VARCHAR` | 40 | NO | - | - | - |
| `first_name` | `VARCHAR` | 40 | YES | - | - | - |
| `last_name` | `VARCHAR` | 80 | NO | - | - | - |
| `work_email` | `VARCHAR` | 80 | YES | - | - | - |
| `work_phone` | `VARCHAR` | 40 | YES | - | - | - |
| `job_title` | `VARCHAR` | 120 | YES | - | - | - |
| `updated_at` | `TIMESTAMPTZ` | - | NO | - | - | - |

#### Foreign Keys

| Column | References | Source | Confidence |
|---|---|---|---|---:|
| `org_id` | `public.crm_organizations.org_id` | `db_constraint` | 1.00 |

#### Indexes

| Index | Unique | Key Columns | Included Columns |
|---|:---:|---|---|
| `ix_crm_billing_contacts_org_updated` | NO | `updated_at`, `org_id`, `contact_id` | - |

### `public.crm_organizations`

- **Origin**: `ddl`

| Column | Data Type | Max Length | Nullable | PK | Collation | Sample-Free Profile |
|---|---|---:|:---:|:---:|---|---|
| `org_id` | `VARCHAR` | 40 | NO | PK | - | - |
| `parent_org_id` | `VARCHAR` | 40 | YES | - | - | - |
| `display_name` | `VARCHAR` | 255 | YES | - | - | - |
| `legal_name` | `VARCHAR` | 255 | NO | - | - | - |
| `customer_segment` | `VARCHAR` | 40 | NO | - | - | - |
| `billing_city` | `VARCHAR` | 40 | YES | - | - | - |
| `billing_country` | `VARCHAR` | 80 | NO | - | - | - |
| `arr_usd` | `NUMERIC(14,2)` | - | NO | - | - | - |
| `is_deleted` | `BOOLEAN` | - | NO | - | - | - |
| `updated_at` | `TIMESTAMPTZ` | - | NO | - | - | - |

#### Foreign Keys

| Column | References | Source | Confidence |
|---|---|---|---|---:|
| `parent_org_id` | `public.crm_organizations.org_id` | `db_constraint` | 1.00 |

#### Indexes

| Index | Unique | Key Columns | Included Columns |
|---|:---:|---|---|
| `ix_crm_organizations_updated_at` | NO | `updated_at`, `org_id` | - |

### `public.crm_subscriptions`

- **Origin**: `ddl`

| Column | Data Type | Max Length | Nullable | PK | Collation | Sample-Free Profile |
|---|---|---:|:---:|:---:|---|---|
| `subscription_id` | `VARCHAR` | 40 | NO | PK | - | - |
| `org_id` | `VARCHAR` | 40 | NO | - | - | - |
| `plan_code` | `VARCHAR` | 80 | NO | - | - | - |
| `subscription_name` | `VARCHAR` | 120 | YES | - | - | - |
| `billing_status` | `VARCHAR` | 40 | NO | - | - | - |
| `mrr_usd` | `NUMERIC(14,2)` | - | NO | - | - | - |
| `renewal_date` | `DATE` | - | NO | - | - | - |
| `updated_at` | `TIMESTAMPTZ` | - | NO | - | - | - |

#### Foreign Keys

| Column | References | Source | Confidence |
|---|---|---|---|---:|
| `org_id` | `public.crm_organizations.org_id` | `db_constraint` | 1.00 |

#### Indexes

| Index | Unique | Key Columns | Included Columns |
|---|:---:|---|---|
| `ix_crm_subscriptions_org_updated` | NO | `updated_at`, `org_id`, `subscription_id` | - |

### `public.crm_support_cases`

- **Origin**: `ddl`

| Column | Data Type | Max Length | Nullable | PK | Collation | Sample-Free Profile |
|---|---|---:|:---:|:---:|---|---|
| `case_number` | `VARCHAR` | 40 | NO | PK | - | - |
| `org_id` | `VARCHAR` | 40 | NO | - | - | - |
| `billing_contact_id` | `VARCHAR` | 40 | YES | - | - | - |
| `subject` | `VARCHAR` | 255 | NO | - | - | - |
| `ticket_status` | `VARCHAR` | 40 | NO | - | - | - |
| `intake_channel` | `VARCHAR` | 40 | NO | - | - | - |
| `severity_level` | `VARCHAR` | 40 | NO | - | - | - |
| `updated_at` | `TIMESTAMPTZ` | - | NO | - | - | - |

#### Foreign Keys

| Column | References | Source | Confidence |
|---|---|---|---|---:|
| `billing_contact_id` | `public.crm_billing_contacts.contact_id` | `heuristic` | 0.74 |
| `org_id` | `public.crm_organizations.org_id` | `db_constraint` | 1.00 |

#### Indexes

| Index | Unique | Key Columns | Included Columns |
|---|:---:|---|---|
| `ix_crm_support_cases_org_contact` | NO | `updated_at`, `org_id`, `billing_contact_id` | - |

