/*
 * Guidewire PolicyCenter Simulated ODS & ETL Operational Schema (SQL Server 2022)
 * Commercial Lines: Workers' Compensation, General Liability, Commercial Auto, Cyber
 *
 * Design Principles:
 *   1. Landing/ODS tables omit rigid cross-table FKs so upstream bad records land intact
 *      and are isolated downstream into dbo.etl_dead_letter_queue during Salesforce Bulk Upsert.
 *   2. Covering nonclustered indexes on (LastModifiedUtc, ParentKey) enable single-pass
 *      index seeks for high-watermark delta extraction pre-sorted by parent Account External ID,
 *      preventing Salesforce UNABLE_TO_LOCK_ROW contention across parallel Bulk API 2.0 batches.
 */

IF DB_ID(N'GuidewireOds') IS NULL
BEGIN
    CREATE DATABASE [GuidewireOds];
END;
GO

USE [GuidewireOds];
GO

-- 1. Broker Agencies -> Salesforce Account (External ID: Legacy_ID__c)
IF OBJECT_ID(N'dbo.gw_pc_producercode', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.gw_pc_producercode
    (
        ProducerCode       NVARCHAR(40)   NOT NULL,
        AgencyName         NVARCHAR(255)  NOT NULL,
        AgencyStatus       NVARCHAR(40)   NOT NULL,
        Tier               NVARCHAR(40)   NOT NULL,
        StateCode          NVARCHAR(10)   NOT NULL,
        WrittenPremiumYtd  DECIMAL(18, 2) NOT NULL,
        LastModifiedUtc    DATETIME2(3)   NOT NULL,
        CONSTRAINT PK_gw_pc_producercode PRIMARY KEY CLUSTERED (ProducerCode ASC)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'IX_gw_pc_producercode_Watermark'
      AND object_id = OBJECT_ID(N'dbo.gw_pc_producercode')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_gw_pc_producercode_Watermark
        ON dbo.gw_pc_producercode (LastModifiedUtc ASC, ProducerCode ASC)
        INCLUDE (AgencyName, AgencyStatus, Tier, StateCode, WrittenPremiumYtd);
END;
GO

-- 2. Agency Producers / Underwriters -> Salesforce Contact (External ID: Legacy_ID__c, Parent: Account.Legacy_ID__c)
IF OBJECT_ID(N'dbo.gw_pc_producer_contact', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.gw_pc_producer_contact
    (
        ContactPublicId     NVARCHAR(40)  NOT NULL,
        ParentProducerCode  NVARCHAR(40)  NOT NULL,
        FirstName           NVARCHAR(80)  NULL,
        LastName            NVARCHAR(80)  NOT NULL,
        Email               NVARCHAR(254) NULL,
        Phone               NVARCHAR(40)  NULL,
        LastModifiedUtc     DATETIME2(3)  NOT NULL,
        CONSTRAINT PK_gw_pc_producer_contact PRIMARY KEY CLUSTERED (ContactPublicId ASC)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'IX_gw_pc_producer_contact_Watermark_Parent'
      AND object_id = OBJECT_ID(N'dbo.gw_pc_producer_contact')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_gw_pc_producer_contact_Watermark_Parent
        ON dbo.gw_pc_producer_contact (LastModifiedUtc ASC, ParentProducerCode ASC, ContactPublicId ASC)
        INCLUDE (FirstName, LastName, Email, Phone);
END;
GO

-- 3. Commercial Policy Submissions & Renewals -> Salesforce Opportunity (External ID: Legacy_ID__c)
IF OBJECT_ID(N'dbo.gw_pc_job_submission', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.gw_pc_job_submission
    (
        JobNumber          NVARCHAR(40)   NOT NULL,
        ProducerCode       NVARCHAR(40)   NOT NULL,
        InsuredName        NVARCHAR(200)  NOT NULL,
        SubmissionTitle    NVARCHAR(255)  NOT NULL,
        LineOfBusiness     NVARCHAR(80)   NOT NULL,
        JobStatus          NVARCHAR(40)   NOT NULL,
        QuotedPremiumAmt   DECIMAL(18, 2) NOT NULL,
        EffectiveDate      DATE           NOT NULL,
        LastModifiedUtc    DATETIME2(3)   NOT NULL,
        CONSTRAINT PK_gw_pc_job_submission PRIMARY KEY CLUSTERED (JobNumber ASC)
    );
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'IX_gw_pc_job_submission_Watermark_Producer'
      AND object_id = OBJECT_ID(N'dbo.gw_pc_job_submission')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_gw_pc_job_submission_Watermark_Producer
        ON dbo.gw_pc_job_submission (LastModifiedUtc ASC, ProducerCode ASC, JobNumber ASC)
        INCLUDE (InsuredName, SubmissionTitle, LineOfBusiness, JobStatus, QuotedPremiumAmt, EffectiveDate);
END;
GO

-- 4. High-Watermark State Table
IF OBJECT_ID(N'dbo.etl_watermarks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.etl_watermarks
    (
        EntityName        NVARCHAR(64) NOT NULL,
        HighWatermarkUtc  DATETIME2(3) NOT NULL,
        UpdatedAtUtc      DATETIME2(3) NOT NULL,
        LastJobRunId      UNIQUEIDENTIFIER NOT NULL,
        CONSTRAINT PK_etl_watermarks PRIMARY KEY CLUSTERED (EntityName ASC)
    );
END;
GO

-- 5. Job Run Audit History (Populated via SqlBulkCopy)
IF OBJECT_ID(N'dbo.etl_job_run_history', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.etl_job_run_history
    (
        Id                BIGINT IDENTITY(1, 1) NOT NULL,
        JobRunId          UNIQUEIDENTIFIER      NOT NULL,
        EntityName        NVARCHAR(64)          NOT NULL,
        StartedAtUtc      DATETIME2(3)          NOT NULL,
        CompletedAtUtc    DATETIME2(3)          NOT NULL,
        ExtractedCount    INT                   NOT NULL,
        InsertedCount     INT                   NOT NULL,
        UpdatedCount      INT                   NOT NULL,
        FailedCount       INT                   NOT NULL,
        UnprocessedCount  INT                   NOT NULL,
        ChunkCount        INT                   NOT NULL,
        Status            NVARCHAR(32)          NOT NULL,
        ErrorSummary      NVARCHAR(1024)        NULL,
        CONSTRAINT PK_etl_job_run_history PRIMARY KEY CLUSTERED (Id ASC)
    );

    CREATE NONCLUSTERED INDEX IX_etl_job_run_history_JobRunId
        ON dbo.etl_job_run_history (JobRunId ASC, EntityName ASC);
END;
GO

-- 6. Dead-Letter Queue for Partial-Failure Isolation (Populated via SqlBulkCopy)
IF OBJECT_ID(N'dbo.etl_dead_letter_queue', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.etl_dead_letter_queue
    (
        Id                  BIGINT IDENTITY(1, 1) NOT NULL,
        JobRunId            UNIQUEIDENTIFIER      NOT NULL,
        EntityName          NVARCHAR(64)          NOT NULL,
        SalesforceJobId     NVARCHAR(64)          NOT NULL,
        LegacyId            NVARCHAR(64)          NOT NULL,
        ErrorCode           NVARCHAR(128)         NOT NULL,
        ErrorMessage        NVARCHAR(2000)        NOT NULL,
        RedactedPayloadJson NVARCHAR(MAX)         NOT NULL,
        CapturedAtUtc       DATETIME2(3)          NOT NULL,
        CONSTRAINT PK_etl_dead_letter_queue PRIMARY KEY CLUSTERED (Id ASC)
    );

    CREATE NONCLUSTERED INDEX IX_etl_dead_letter_queue_JobRunId_Entity
        ON dbo.etl_dead_letter_queue (JobRunId ASC, EntityName ASC)
        INCLUDE (LegacyId, ErrorCode, CapturedAtUtc);
END;
GO
