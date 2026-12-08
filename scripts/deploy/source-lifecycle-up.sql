-- Run on the stopped release's verified connection in one SqlTransaction.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;

ALTER TABLE dbo.SourceRootScanStates ADD
    EarlyReconciliationDueAtUtc datetimeoffset NULL,
    EarlyReconciliationRequestId uniqueidentifier NULL,
    LastNamespaceCoverageAtUtc datetimeoffset NULL,
    LastNamespaceCoverageGeneration bigint NULL,
    NamespaceGapReason nvarchar(64) NULL,
    WeeklyReconciliationAnchorAtUtc datetimeoffset NULL;

INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
VALUES (N'20261201234054_ScheduleSourceNamespaceGapReconciliation', N'10.0.10');
GO

CREATE INDEX IX_SourceRevisions_SuppressedPhysical ON dbo.SourceRevisions (SourceRootId, Id)
    INCLUDE (SuppressedAtUtc) WHERE OriginKind = 0 AND SuppressedAtUtc IS NOT NULL;

INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
VALUES (N'20261202002042_IndexSuppressedPhysicalSourceCandidates', N'10.0.10');
GO

DROP INDEX IX_PipelineRecords_SourceRevisionId ON dbo.PipelineRecords;
ALTER TABLE dbo.PipelineRecords ADD CheckpointSupersededAtUtc datetimeoffset NULL;
GO

CREATE UNIQUE INDEX IX_PipelineRecords_SourceRevisionId ON dbo.PipelineRecords (SourceRevisionId)
    WHERE SourceRevisionId IS NOT NULL AND CheckpointSupersededAtUtc IS NULL;
ALTER TABLE dbo.PipelineRecords WITH CHECK ADD CONSTRAINT CK_PipelineRecords_CheckpointSuperseded
    CHECK (CheckpointSupersededAtUtc IS NULL OR (IsDeleted = 1 AND SourceRevisionId IS NOT NULL));

INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
VALUES (N'20261202004300_AddCheckpointExecutionLineage', N'10.0.10');
