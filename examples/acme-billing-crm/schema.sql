-- =============================================================================
-- Acme Legacy SaaS Billing CRM Schema (PostgreSQL 16)
-- Reference Legacy Application #2 — Migrated 100% via Declarative Config Only
-- =============================================================================

CREATE TABLE IF NOT EXISTS public.crm_organizations (
    org_id            VARCHAR(40)              NOT NULL PRIMARY KEY,
    parent_org_id     VARCHAR(40)              NULL REFERENCES public.crm_organizations (org_id),
    display_name      VARCHAR(255)             NULL,
    legal_name        VARCHAR(255)             NOT NULL,
    customer_segment  VARCHAR(40)              NOT NULL,
    billing_city      VARCHAR(40)              NULL,
    billing_country   VARCHAR(80)              NOT NULL,
    arr_usd           NUMERIC(14, 2)           NOT NULL DEFAULT 0.00,
    is_deleted        BOOLEAN                  NOT NULL DEFAULT FALSE,
    updated_at        TIMESTAMP WITH TIME ZONE NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_crm_organizations_updated_at
    ON public.crm_organizations (updated_at, org_id);

CREATE TABLE IF NOT EXISTS public.crm_billing_contacts (
    contact_id        VARCHAR(40)              NOT NULL,
    org_id            VARCHAR(40)              NOT NULL,
    first_name        VARCHAR(40)              NULL,
    last_name         VARCHAR(80)              NOT NULL,
    work_email        VARCHAR(80)              NULL,
    work_phone        VARCHAR(40)              NULL,
    job_title         VARCHAR(120)             NULL,
    updated_at        TIMESTAMP WITH TIME ZONE NOT NULL,
    CONSTRAINT pk_crm_billing_contacts PRIMARY KEY (contact_id),
    CONSTRAINT fk_billing_contacts_org FOREIGN KEY (org_id) REFERENCES public.crm_organizations (org_id)
);

CREATE INDEX IF NOT EXISTS ix_crm_billing_contacts_org_updated
    ON public.crm_billing_contacts (updated_at, org_id, contact_id);

CREATE TABLE IF NOT EXISTS public.crm_subscriptions (
    subscription_id   VARCHAR(40)              NOT NULL,
    org_id            VARCHAR(40)              NOT NULL,
    plan_code         VARCHAR(80)              NOT NULL,
    subscription_name VARCHAR(120)             NULL,
    billing_status    VARCHAR(40)              NOT NULL,
    mrr_usd           NUMERIC(14, 2)           NOT NULL,
    renewal_date      DATE                     NOT NULL,
    updated_at        TIMESTAMP WITH TIME ZONE NOT NULL,
    CONSTRAINT pk_crm_subscriptions PRIMARY KEY (subscription_id),
    CONSTRAINT fk_subscriptions_org FOREIGN KEY (org_id) REFERENCES public.crm_organizations (org_id)
);

CREATE INDEX IF NOT EXISTS ix_crm_subscriptions_org_updated
    ON public.crm_subscriptions (updated_at, org_id, subscription_id);

-- Note: billing_contact_id intentionally omits an explicit SQL FOREIGN KEY constraint
-- so upstream support tickets can arrive before contact sync and M1 heuristic FK inference
-- discovers billing_contact_id -> crm_billing_contacts.contact_id (< 0.80 confidence).
CREATE TABLE IF NOT EXISTS public.crm_support_cases (
    case_number        VARCHAR(40)              NOT NULL,
    org_id             VARCHAR(40)              NOT NULL,
    billing_contact_id VARCHAR(40)              NULL,
    subject            VARCHAR(255)             NOT NULL,
    ticket_status      VARCHAR(40)              NOT NULL,
    intake_channel     VARCHAR(40)              NOT NULL,
    severity_level     VARCHAR(40)              NOT NULL,
    updated_at         TIMESTAMP WITH TIME ZONE NOT NULL,
    CONSTRAINT pk_crm_support_cases PRIMARY KEY (case_number),
    CONSTRAINT fk_support_cases_org FOREIGN KEY (org_id) REFERENCES public.crm_organizations (org_id)
);

CREATE INDEX IF NOT EXISTS ix_crm_support_cases_org_contact
    ON public.crm_support_cases (updated_at, org_id, billing_contact_id);
