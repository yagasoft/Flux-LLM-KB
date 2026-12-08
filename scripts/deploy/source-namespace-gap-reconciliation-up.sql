ALTER TABLE dbo.SourceRootScanStates ADD
    EarlyReconciliationDueAtUtc datetimeoffset NULL,
    EarlyReconciliationRequestId uniqueidentifier NULL,
    LastNamespaceCoverageAtUtc datetimeoffset NULL,
    LastNamespaceCoverageGeneration bigint NULL,
    NamespaceGapReason nvarchar(64) NULL,
    WeeklyReconciliationAnchorAtUtc datetimeoffset NULL;
GO

INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
VALUES (N'20261201234054_ScheduleSourceNamespaceGapReconciliation', N'10.0.10');
