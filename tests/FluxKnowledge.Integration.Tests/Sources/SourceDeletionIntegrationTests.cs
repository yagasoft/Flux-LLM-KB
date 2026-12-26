using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Infrastructure.Inference.Search;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.IntegrationV1.Corpus;
using FluxKnowledge.Infrastructure.SqlServer.Visibility;
using System.Text.Json;
using FluxKnowledge.Domain.Gpu;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

/// <summary>Source deletion is scoped to one root; a second root is the control for every purge assertion.</summary>
public sealed partial class SourceDeletionIntegrationTests(NativeSqlServerFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
    : IClassFixture<NativeSqlServerFixture>, IAsyncLifetime
{
    private readonly NativeSqlServerFixture _fixture = fixture;

    [NativeSqlServerFact]
    public async Task An_already_queued_or_leased_watched_source_deletion_cannot_clean_up_files()
    {
        var now = DateTimeOffset.UtcNow;
        var watched = await SeedRootAsync("watched-cleanup", SourceRootState.Deleting, now);
        var capture = await SeedRootAsync("private-capture", SourceRootState.Paused, now);
        var operationId = await AddDeletionAsync(watched, now);
        await using var db = CreateContext();
        var operation = await db.SourceDeletionOperations.SingleAsync(row => row.Id == operationId);
        operation.Phase = "cleanup-files";
        db.SourceDeletionCleanupItems.Add(new() { Id = Guid.NewGuid(), SourceDeletionOperationId = operationId,
            StorageKind = 2, RelativePath = Guid.NewGuid().ToString("N"), State = 0, CreatedAtUtc = now, UpdatedAtUtc = now });
        await db.SaveChangesAsync();
        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var claim = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));
        Assert.Single(await store.ReadPendingCleanupAsync(claim, default));

        var profile = new OutlookCaptureProfileEntity { Id = Guid.NewGuid(), SourceRootId = capture.RootId,
            WatchedSourceRootId = watched.RootId, DisplayName = "Bound capture", SpoolRoot = @"C:\outlook-spool",
            ConfigurationRevision = 1, CreatedAtUtc = now, UpdatedAtUtc = now };
        db.OutlookCaptureProfiles.Add(profile);
        await db.SaveChangesAsync();
        try
        {
            Assert.Empty(await store.ReadPendingCleanupAsync(claim, default));
            Assert.Equal("outlook-source-delete-unsupported", (await store.PurgeAsync(claim, null, default)).ReasonCode);
            await db.Entry(operation).ReloadAsync();
            operation.State = 0;
            operation.Phase = "cleanup-files";
            await db.SaveChangesAsync();
            Assert.Null(await store.ClaimNextAsync(default));
            await db.Entry(operation).ReloadAsync();
            Assert.Equal("outlook-source-delete-unsupported", operation.ReasonCode);
            Assert.True(await db.SourceRootConfigurations.AnyAsync(row => row.Id == watched.RootId));
            Assert.True(await db.SourceDeletionCleanupItems.AnyAsync(row => row.SourceDeletionOperationId == operationId && row.State == 0));
        }
        finally
        {
            db.OutlookCaptureProfiles.Remove(profile);
            await db.SaveChangesAsync();
        }
    }

    [NativeSqlServerFact]
    public async Task A_lost_claim_acknowledgement_recovers_the_same_operation_without_claiming_another()
    {
        var now = DateTimeOffset.UtcNow;
        var first = await SeedRootAsync("first-claim", SourceRootState.Deleting, now);
        var second = await SeedRootAsync("second-claim", SourceRootState.Deleting, now);
        var firstOperation = await AddDeletionAsync(first, now);
        await AddDeletionAsync(second, now.AddSeconds(1));
        var store = new SqlSourceDeletionStore(new CommitLossContextFactory(_fixture.ConnectionString), TimeProvider.System);

        var claim = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));

        Assert.Equal(firstOperation, claim.OperationId);
        await using var check = CreateContext();
        Assert.Equal(1, await check.SourceDeletionOperations.CountAsync(row => row.State == 1));
        Assert.Equal(0, await check.SourceDeletionOperations.Where(row => row.SourceRootId == second.RootId)
            .Select(row => row.State).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task A_lost_unit_acknowledgement_returns_committed_progress_without_attention()
    {
        var now = DateTimeOffset.UtcNow;
        var source = await SeedRootAsync("lost-unit-ack", SourceRootState.Deleting, now);
        var operationId = await AddDeletionAsync(source, now);
        var ordinary = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var claim = Assert.IsType<SourceDeletionWorkItem>(await ordinary.ClaimNextAsync(default));
        var store = new SqlSourceDeletionStore(new CommitLossContextFactory(_fixture.ConnectionString), TimeProvider.System);

        var outcome = await store.PurgeAsync(claim, null, default);

        Assert.Equal("rebuild-index", outcome.Phase);
        Assert.True(outcome.ContinueImmediately);
        await using var check = CreateContext();
        var operation = await check.SourceDeletionOperations.SingleAsync(row => row.Id == operationId);
        Assert.Equal(0, operation.State);
        Assert.Null(operation.LeaseId);
        Assert.Null(operation.ReasonCode);
        Assert.True(await check.PipelineRecords.Where(row => row.Id == source.RecordId)
            .Select(row => row.IsDeleted).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Historical_memberships_drain_in_bounded_commits_and_same_claim_replay_does_not_drain_twice()
    {
        var now = DateTimeOffset.UtcNow;
        var source = await SeedRootAsync("fan-out", SourceRootState.Deleting, now);
        var operationId = await AddDeletionAsync(source, now);
        var generations = Enumerable.Range(0, 32001).Select(_ => new IndexGenerationEntity
        {
            Id = Guid.NewGuid(), ModelFingerprint = "source-deletion-test:1", Dimensions = 1,
            IndexPath = "historical-fan-out", MetadataChecksum = new string('a', 64), VectorCount = 1,
            CreatedAtUtc = now, ValidatedAtUtc = now
        }).ToArray();
        await using (var setup = CreateContext())
        {
            setup.IndexGenerations.AddRange(generations);
            await setup.SaveChangesAsync();
        }
        var vector = await AddVectorAsync(source, generations[0].Id, "owned fan-out", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.AddRange(generations.Select(generation => new IndexGenerationVectorEntity
                { GenerationId = generation.Id, VectorId = vector.VectorId }));
            await setup.SaveChangesAsync();
        }
        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var accepted = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));
        await store.PurgeAsync(accepted, null, default);
        var rebuilding = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));
        Assert.Equal("cleanup-memberships", (await store.PurgeAsync(rebuilding, null, default)).Phase);
        var firstBatch = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));

        var lostBatchAcknowledgement = new SqlSourceDeletionStore(new CommitLossContextFactory(_fixture.ConnectionString), TimeProvider.System);
        Assert.True((await lostBatchAcknowledgement.PurgeAsync(firstBatch, null, default)).ContinueImmediately);
        await using (var check = CreateContext())
        {
            Assert.Equal(16001, await check.IndexGenerationVectors.CountAsync(row => row.VectorId == vector.VectorId));
            Assert.Equal(32001, await check.SourceDeletionCleanupItems.CountAsync(row => row.SourceDeletionOperationId == operationId));
            var progress = await check.SourceDeletionOperations.SingleAsync();
            Assert.Equal(16000, progress.MembershipRowsDeleted);
            Assert.Null(progress.MembershipVectorCursor);
            Assert.Equal(firstBatch.LeaseId, progress.LastCommittedLeaseId);
        }
        Assert.True((await store.PurgeAsync(firstBatch, null, default)).ContinueImmediately);
        await using (var check = CreateContext())
        {
            Assert.Equal(16001, await check.IndexGenerationVectors.CountAsync(row => row.VectorId == vector.VectorId));
            Assert.Equal(16000, await check.SourceDeletionOperations.Select(row => row.MembershipRowsDeleted).SingleAsync());
        }
        var resumed = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var secondBatch = Assert.IsType<SourceDeletionWorkItem>(await resumed.ClaimNextAsync(default));
        await resumed.PurgeAsync(secondBatch, null, default);
        await using (var check = CreateContext())
        {
            Assert.Equal(1, await check.IndexGenerationVectors.CountAsync(row => row.VectorId == vector.VectorId));
            Assert.Equal(32000, await check.SourceDeletionOperations.Select(row => row.MembershipRowsDeleted).SingleAsync());
            Assert.Null(await check.SourceDeletionOperations.Select(row => row.MembershipVectorCursor).SingleAsync());
        }
        var finalBatch = Assert.IsType<SourceDeletionWorkItem>(await resumed.ClaimNextAsync(default));
        await resumed.PurgeAsync(finalBatch, null, default);
        await using var finalCheck = CreateContext();
        Assert.False(await finalCheck.IndexGenerationVectors.AnyAsync(row => row.VectorId == vector.VectorId));
        Assert.True(await finalCheck.Vectors.AnyAsync(row => row.VectorId == vector.VectorId));
        Assert.Equal(32001, await finalCheck.SourceDeletionOperations.Select(row => row.MembershipRowsDeleted).SingleAsync());
        Assert.Equal(vector.VectorId, await finalCheck.SourceDeletionOperations.Select(row => row.MembershipVectorCursor).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Survivor_cutover_commits_cleanup_targets_before_removing_historical_memberships()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("durable-cutover", SourceRootState.Deleting, now);
        var generationId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.IndexGenerations.Add(new IndexGenerationEntity
            {
                Id = generationId, ModelFingerprint = "source-deletion-test:1", Dimensions = 1,
                IndexPath = "historical-durable-cutover", MetadataChecksum = new string('a', 64),
                VectorCount = 1, CreatedAtUtc = now, ValidatedAtUtc = now
            });
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId, SourceRootId = deleting.RootId, State = 0, Phase = "accepted",
                CreatedAtUtc = now, UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }
        var vector = await AddVectorAsync(deleting, generationId, "owned", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.Add(new() { GenerationId = generationId, VectorId = vector.VectorId });
            await setup.SaveChangesAsync();
        }
        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var accepted = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));
        Assert.True((await store.PurgeAsync(accepted, null, default)).RequiresIndexBuild);
        var rebuilding = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));

        var cutover = await store.PurgeAsync(rebuilding, null, default);

        Assert.Equal("cleanup-memberships", cutover.Phase);
        await using var check = CreateContext();
        Assert.True(await check.PipelineRecords.AnyAsync(row => row.Id == deleting.RecordId));
        Assert.True(await check.Vectors.AnyAsync(row => row.VectorId == vector.VectorId && row.IsDeleted));
        Assert.True(await check.IndexGenerationVectors.AnyAsync(row => row.VectorId == vector.VectorId));
        Assert.NotNull(await check.IndexGenerations.Where(row => row.Id == generationId)
            .Select(row => row.RetiredAtUtc).SingleAsync());
        Assert.Equal(generationId.ToString("N"), await check.SourceDeletionCleanupItems
            .Where(row => row.SourceDeletionOperationId == operationId && row.StorageKind == 2)
            .Select(row => row.RelativePath).SingleAsync());
        var recovery = await new SqlDerivedIndexRecoveryStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System)
            .ReadActiveAsync(default);
        Assert.True(recovery.IsProjectionUnavailable);
        Assert.False(recovery.IsValidatedEmptyCatalogue);
    }

    [NativeSqlServerFact]
    public async Task Generation_file_cleanup_waits_for_cross_instance_queries_then_resumes()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("query-file-cleanup", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId, SourceRootId = deleting.RootId, State = 0, Phase = "accepted", CreatedAtUtc = now, UpdatedAtUtc = now
            });
            setup.SourceDeletionCleanupItems.Add(new SourceDeletionCleanupItemEntity
            {
                Id = Guid.NewGuid(), SourceDeletionOperationId = operationId, StorageKind = 2,
                RelativePath = "generations\\query-pinned", State = 0, CreatedAtUtc = now, UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }
        var factory = SqlTestData.CreateFactory(_fixture);
        var deletionStore = new SqlSourceDeletionStore(factory, TimeProvider.System);
        // Reach cleanup through the real graph purge; a synthetic cleanup phase with
        // undeleted source rows would correctly fail the final root FK constraints.
        var deletingWork = await deletionStore.ClaimNextAsync(CancellationToken.None);
        Assert.NotNull(deletingWork);
        Assert.True((await deletionStore.PurgeAsync(deletingWork, null, CancellationToken.None)).RequiresIndexBuild);
        var rebuildingWork = await deletionStore.ClaimNextAsync(CancellationToken.None);
        Assert.NotNull(rebuildingWork);
        Assert.Equal("cleanup-memberships", (await deletionStore.PurgeAsync(rebuildingWork, null, CancellationToken.None)).Phase);
        await AdvanceSqlToFilesAsync(deletionStore, operationId);
        var files = new RecordingFileStore();
        var coordinator = new SourceDeletionCoordinator(deletionStore, fileStore: files,
            queryCleanupGate: new SqlDerivedIndexRecoveryStore(factory, TimeProvider.System));
        await using (var querySession = new SqlConnection(new SqlConnectionStringBuilder(_fixture.ConnectionString) { Pooling = false }.ConnectionString))
        {
            await querySession.OpenAsync();
            await using var pin = new SqlCommand("""
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = 'FluxKnowledge.DerivedIndexRecovery',
                    @LockMode = 'Shared', @LockOwner = 'Session', @LockTimeout = 0;
                SELECT @result;
                """, querySession);
            Assert.True(Convert.ToInt32(await pin.ExecuteScalarAsync()) >= 0);
            Assert.False(await coordinator.RunOneAsync(CancellationToken.None));
            Assert.Equal(0, files.DeleteCalls);
            await using var verification = CreateContext();
            var operation = await verification.SourceDeletionOperations.SingleAsync(value => value.Id == operationId);
            Assert.Equal(0, operation.State);
            Assert.Equal("cleanup-files", operation.Phase);
            Assert.Equal("source-delete-search-queries-active", operation.ReasonCode);
            Assert.Equal(0, (await verification.SourceDeletionCleanupItems.SingleAsync()).State);
            // A client disconnect is not a server acknowledgement of lock release.
            await using var releasePin = new SqlCommand("""
                DECLARE @result int;
                EXEC @result = sp_releaseapplock @Resource = 'FluxKnowledge.DerivedIndexRecovery', @LockOwner = 'Session';
                SELECT @result;
                """, querySession);
            Assert.True(Convert.ToInt32(await releasePin.ExecuteScalarAsync()) >= 0);
        }
        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));
        Assert.Equal(1, files.DeleteCalls);
    }

    public async Task InitializeAsync()
    {
        await using (var context = CreateContext())
        {
            await context.SourceDeletionCleanupItems.ExecuteDeleteAsync();
            await context.SourceDeletionOperations.ExecuteDeleteAsync();
            await SqlSourceDeletionPendingQueueIndex.EnsureAsync(context, default);
        }

        await SqlTestData.ClearPhase3SourceDataAsync(_fixture);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [NativeSqlServerFact]
    public async Task Expired_interactive_Visio_job_blocks_deletion_until_cleanup_is_proven()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("visio-expired", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            await setup.Jobs.Where(row => row.Id == deleting.JobId).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.Operation, "extract document visio interactive")
                .SetProperty(row => row.PublicState, (int)FluxKnowledge.Domain.Jobs.PublicJobState.WorkerProcessing)
                .SetProperty(row => row.LeaseOwner, "desktop-terminated")
                .SetProperty(row => row.LeaseExpiresAtUtc, now.AddMinutes(-1)));
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId, SourceRootId = deleting.RootId, State = 0, Phase = "accepted",
                CreatedAtUtc = now, UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }
        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));
        Assert.False(await coordinator.RunOneAsync(default));
        await using var check = CreateContext();
        Assert.True(await check.SourceRootConfigurations.AnyAsync(row => row.Id == deleting.RootId));
        Assert.Equal("draining", (await check.SourceDeletionOperations.SingleAsync(row => row.Id == operationId)).Phase);
        // Recovery may release this fence only after the exact desktop process has exited.
        await check.Jobs.Where(row => row.Id == deleting.JobId).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.PublicState, (int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed)
            .SetProperty(row => row.LeaseOwner, (string?)null));
        Assert.True(await coordinator.RunOneAsync(default));
        Assert.False(await check.SourceRootConfigurations.AnyAsync(row => row.Id == deleting.RootId));
    }

    [NativeSqlServerFact]
    public async Task Claim_next_allows_an_empty_queue_when_sql_retry_is_enabled()
    {
        var store = new SqlSourceDeletionStore(new RetryingContextFactory(_fixture.ConnectionString), TimeProvider.System);

        Assert.Null(await store.ClaimNextAsync(CancellationToken.None));
    }

    [NativeSqlServerFact]
    public async Task Recording_a_completed_cleanup_item_allows_sql_retry_strategy()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("retry-cleanup-receipt", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        var cleanupItemId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 1,
                LeaseId = leaseId,
                LeaseExpiresAtUtc = now.AddMinutes(5),
                Phase = "cleanup-files",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceDeletionCleanupItems.Add(new SourceDeletionCleanupItemEntity
            {
                Id = cleanupItemId,
                SourceDeletionOperationId = operationId,
                StorageKind = 2,
                RelativePath = Guid.NewGuid().ToString("N"),
                State = 0,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var store = new SqlSourceDeletionStore(new RetryingContextFactory(_fixture.ConnectionString), TimeProvider.System);
        await store.RecordCleanupResultAsync(
            new SourceDeletionWorkItem(operationId, deleting.RootId, leaseId, "cleanup-files"),
            cleanupItemId,
            new SourceDeletionFileResult(true),
            CancellationToken.None);

        await using var verification = CreateContext();
        Assert.Equal(1, await verification.SourceDeletionCleanupItems
            .Where(item => item.Id == cleanupItemId)
            .Select(item => item.State)
            .SingleAsync());
        Assert.Equal(0, await verification.SourceDeletionOperations
            .Where(operation => operation.Id == operationId)
            .Select(operation => operation.State)
            .SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Coordinator_purges_only_the_deleting_root_and_retains_the_terminal_operation_receipt()
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:00:00+00:00");
        var deleting = await SeedRootAsync("deleting", SourceRootState.Deleting, now);
        var control = await SeedRootAsync("control", SourceRootState.Enabled, now);
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(
            SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        await using (var querySession = new SqlConnection(new SqlConnectionStringBuilder(_fixture.ConnectionString) { Pooling = false }.ConnectionString))
        {
            await querySession.OpenAsync();
            await using var queryPin = new SqlCommand("""
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = 'FluxKnowledge.DerivedIndexRecovery',
                    @LockMode = 'Shared', @LockOwner = 'Session', @LockTimeout = 0;
                SELECT @result;
                """, querySession);
            Assert.True(Convert.ToInt32(await queryPin.ExecuteScalarAsync()) >= 0);
            Assert.False(await coordinator.RunOneAsync(CancellationToken.None));
            await using var stillPinned = CreateContext();
            Assert.True(await stillPinned.SourceRootConfigurations.AnyAsync(value => value.Id == deleting.RootId));
            Assert.False((await stillPinned.PipelineRecords.SingleAsync(value => value.Id == deleting.RecordId)).IsDeleted);
            Assert.Equal(0, (await stillPinned.SourceDeletionOperations.SingleAsync(value => value.Id == operationId)).State);
            // Prove the test's release premise before requiring immediate progress.
            await using var releasePin = new SqlCommand("""
                DECLARE @result int;
                EXEC @result = sp_releaseapplock @Resource = 'FluxKnowledge.DerivedIndexRecovery', @LockOwner = 'Session';
                SELECT @result;
                """, querySession);
            Assert.True(Convert.ToInt32(await releasePin.ExecuteScalarAsync()) >= 0);
        }
        var completed = await coordinator.RunOneAsync(CancellationToken.None);
        await using var verification = CreateContext();
        var observedOperation = await verification.SourceDeletionOperations.SingleAsync(row => row.Id == operationId);
        Assert.True(completed, $"Deletion returned false: state={observedOperation.State}; phase={observedOperation.Phase}; reason={observedOperation.ReasonCode}");
        Assert.DoesNotContain(await verification.SourceRootConfigurations.ToListAsync(), row => row.Id == deleting.RootId);
        Assert.DoesNotContain(await verification.SourceRevisions.ToListAsync(), row => row.SourceRootId == deleting.RootId);
        Assert.DoesNotContain(await verification.PipelineRecords.ToListAsync(), row => row.SourceRevisionId == deleting.RevisionId);
        Assert.DoesNotContain(await verification.Jobs.ToListAsync(), row => row.PipelineRecordId == deleting.RecordId);
        Assert.DoesNotContain(await verification.OutboxMessages.ToListAsync(), row => row.PipelineRecordId == deleting.RecordId);
        Assert.Contains(await verification.SourceRootConfigurations.ToListAsync(), row => row.Id == control.RootId);
        Assert.Contains(await verification.PipelineRecords.ToListAsync(), row => row.Id == control.RecordId);
        var receipt = await verification.SourceDeletionOperations.SingleAsync(row => row.Id == operationId);
        Assert.Equal("completed", receipt.Phase);
        Assert.Equal(3, receipt.State);
        Assert.Null(receipt.ReasonCode);
    }

    [NativeSqlServerFact]
    public async Task Coordinator_removes_a_document_publication_before_its_owned_branch_record_and_revisions()
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:02:00+00:00");
        var deleting = await SeedRootAsync("document-publication", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        var documentInputRevisionId = Guid.NewGuid();
        var documentIdentityId = Guid.NewGuid();
        var documentRecordId = Guid.NewGuid();
        var ownerActivityId = Guid.NewGuid();
        var documentActivityId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId, SourceRootId = deleting.RootId, State = 0, Phase = "accepted",
                CreatedAtUtc = now, UpdatedAtUtc = now
            });
            setup.SourceIdentities.Add(new SourceIdentityEntity
            {
                Id = documentIdentityId, SourceKind = "retained local source", StableKey = "document-input",
                CreatedAtUtc = now
            });
            setup.SourceRevisions.Add(new SourceRevisionEntity
            {
                Id = documentInputRevisionId, SourceRootId = deleting.RootId, StableSourceIdentity = "document-input",
                Revision = 1, ContentSha256 = new string('a', 64),
                CanonicalPath = $"C:\\retained\\{documentInputRevisionId:N}.vsdx", ParentSourceRevisionId = deleting.RevisionId,
                Classification = "DocumentProcessingInput", Extension = ".vsdx", OriginKind = 2, ByteLength = 4,
                DiscoveredAtUtc = now
            });
            setup.PipelineRecords.Add(new PipelineRecordEntity
            {
                Id = documentRecordId, SourceIdentityId = documentIdentityId, SourceRevisionId = documentInputRevisionId,
                Revision = 1, ContentHash = new string('a', 64), RootLineageRecordId = documentRecordId,
                CurrentStage = 3, RegisteredAtUtc = now
            });
            setup.SourceActivities.AddRange(
                new SourceActivityEntity
                {
                    Id = ownerActivityId, SourceRevisionId = deleting.RevisionId,
                    ActivityKind = (int)SourceActivityKind.ArchiveExpansion, ExecutionClass = 1,
                    ProcessorVersion = "phase-6-vsdx-structural-v1", InputFingerprint = new string('a', 64),
                    State = (int)SourceActivityState.Completed, CreatedAtUtc = now, UpdatedAtUtc = now
                },
                new SourceActivityEntity
                {
                    Id = documentActivityId, SourceRevisionId = documentInputRevisionId,
                    ActivityKind = (int)SourceActivityKind.DocumentParsing, ExecutionClass = 1,
                    ProcessorVersion = "phase-6-vsdx-document-v1", InputFingerprint = new string('a', 64),
                    State = (int)SourceActivityState.Completed, ResultingPipelineRecordId = documentRecordId,
                    ResultingPipelineRecordRevision = 1, CreatedAtUtc = now, UpdatedAtUtc = now
                });
            setup.SourceProcessorBranches.Add(new SourceProcessorBranchEntity
            {
                Id = branchId, SourceActivityId = ownerActivityId, SourceRevisionId = deleting.RevisionId,
                InputSha256 = new string('a', 64), ProcessorVersion = "phase-6-vsdx-structural-v1",
                ProcessorFingerprint = "phase-6-vsdx-retained-structural-v1",
                State = (int)RetainedProcessorBranchState.Completed, CreatedAtUtc = now, UpdatedAtUtc = now
            });
            setup.SourceProcessorBranchMembers.Add(new SourceProcessorBranchMemberEntity
            {
                Id = Guid.NewGuid(), BranchId = branchId, MemberFingerprint = new string('b', 64),
                ChildSourceRevisionId = documentInputRevisionId, ChildSourceActivityId = documentActivityId,
                Disposition = "completed", ByteLength = 4, CreatedAtUtc = now
            });
            setup.DocumentPublications.Add(new DocumentPublicationEntity
            {
                OwnerSourceRevisionId = deleting.RevisionId, DocumentInputSourceRevisionId = documentInputRevisionId,
                SourceProcessorBranchId = branchId, PipelineRecordId = documentRecordId, PipelineRecordRevision = 1,
                ProcessorFingerprint = "phase-6-vsdx-retained-structural-v1", PublishedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(
            SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        Assert.Null(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == deleting.RootId));
        Assert.DoesNotContain(await verification.DocumentPublications.ToListAsync(), value =>
            value.OwnerSourceRevisionId == deleting.RevisionId || value.DocumentInputSourceRevisionId == documentInputRevisionId);
        Assert.DoesNotContain(await verification.SourceProcessorBranches.ToListAsync(), value => value.Id == branchId);
        Assert.DoesNotContain(await verification.PipelineRecords.ToListAsync(), value => value.Id == documentRecordId);
        Assert.Equal("completed", await verification.SourceDeletionOperations.Where(value => value.Id == operationId)
            .Select(value => value.Phase).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Coordinator_clears_the_active_generation_before_removing_the_final_source()
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:05:00+00:00");
        var deleting = await SeedRootAsync("final-source", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        var generationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.IndexGenerations.Add(new IndexGenerationEntity
            {
                Id = generationId,
                ModelFingerprint = "source-deletion-test:1",
                Dimensions = 1,
                IndexPath = "final-source-generation",
                MetadataChecksum = new string('a', 64),
                VectorCount = 1,
                CreatedAtUtc = now,
                ValidatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var vector = await AddVectorAsync(deleting, generationId, "final source", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.Add(new IndexGenerationVectorEntity
            {
                GenerationId = generationId,
                VectorId = vector.VectorId
            });
            var indexState = await setup.IndexState.SingleAsync(value => value.Id == 1);
            indexState.ActiveIndexGenerationId = generationId;
            indexState.EmptyCatalogueValidatedAtUtc = null;
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(
            new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System),
            fileStore: new SuccessfulFileStore(),
            queryCleanupGate: new SqlDerivedIndexRecoveryStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await RunDeletionUntilStoppedAsync(coordinator));

        await using var verification = CreateContext();
        Assert.Null(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == deleting.RootId));
        Assert.Null((await verification.IndexState.SingleAsync(value => value.Id == 1)).ActiveIndexGenerationId);
        Assert.Empty(await verification.IndexGenerations.ToListAsync());
        Assert.Equal("completed", await verification.SourceDeletionOperations
            .Where(value => value.Id == operationId)
            .Select(value => value.Phase)
            .SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Coordinator_allows_the_exact_deleting_root_to_remove_immutable_csharp_facts()
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:15:00+00:00");
        var deleting = await SeedRootAsync("csharp", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var hash = new string('c', 64);
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            var activityId = Guid.NewGuid();
            setup.SourceActivities.Add(new SourceActivityEntity
            {
                Id = activityId,
                SourceRevisionId = deleting.RevisionId,
                ActivityKind = (int)SourceActivityKind.CodeParsing,
                ExecutionClass = (int)ExecutionClass.InProcess,
                ProcessorVersion = "source-deletion-test",
                InputFingerprint = hash,
                State = (int)SourceActivityState.Completed,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceProcessorBranches.Add(new SourceProcessorBranchEntity
            {
                Id = branchId,
                SourceActivityId = activityId,
                SourceRevisionId = deleting.RevisionId,
                InputSha256 = hash,
                ProcessorVersion = "source-deletion-test",
                ProcessorFingerprint = new string('a', 64),
                State = (int)RetainedProcessorBranchState.Completed,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceProcessorCodeDocuments.Add(new SourceProcessorCodeDocumentEntity
            {
                SourceProcessorBranchId = branchId,
                SourceRevisionId = deleting.RevisionId,
                RetainedArtifactSha256 = hash,
                DescriptorFingerprint = new string('b', 64),
                ParserFingerprint = new string('d', 64),
                HandlerImplementationId = "source-deletion-test",
                DecodedCharacterCount = 1,
                LineCount = 1,
                SymbolCount = 1,
                DocumentFingerprint = new string('e', 64),
                CompletionFingerprint = new string('f', 64)
            });
            setup.SourceProcessorCodeSymbols.Add(new SourceProcessorCodeSymbolEntity
            {
                DocumentId = branchId,
                Ordinal = 0,
                DeclarationKindCode = 1,
                LocalName = "Symbol",
                QualifiedName = "Symbol",
                RenderedSignature = "Symbol",
                Modifiers = "public",
                LexicalParentOrdinal = -1,
                SpanStartUtf16 = 0,
                SpanLengthUtf16 = 1,
                SymbolFingerprint = new string('e', 64)
            });
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        Assert.Empty(await verification.SourceProcessorCodeDocuments.ToListAsync());
        Assert.Empty(await verification.SourceProcessorCodeSymbols.ToListAsync());
        Assert.Equal("completed", (await verification.SourceDeletionOperations.SingleAsync(row => row.Id == operationId)).Phase);
    }

    [NativeSqlServerFact]
    public async Task Coordinator_refuses_any_gpu_owned_source_before_removing_local_state()
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:30:00+00:00");
        var deleting = await SeedRootAsync("gpu-owned", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.GpuMiniTasks.Add(new GpuMiniTaskEntity
            {
                Id = Guid.NewGuid(),
                ParentJobId = deleting.JobId,
                SourceRevision = 1,
                PriorityLane = 0,
                ModelRuntimeKey = "test-runtime",
                SettingsFingerprint = "test-settings",
                EstimatedBytes = 1,
                IdempotencyKey = $"source-delete:{deleting.RootId:N}",
                ExecutionState = 3,
                CreatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.False(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(row => row.Id == deleting.RootId));
        Assert.NotNull(await verification.Jobs.SingleOrDefaultAsync(row => row.Id == deleting.JobId));
        var operation = await verification.SourceDeletionOperations.SingleAsync(row => row.Id == operationId);
        Assert.Equal(4, operation.State);
        Assert.Equal("attention", operation.Phase);
        Assert.Equal("source-delete-external-execution-owned", operation.ReasonCode);
    }

    [NativeSqlServerTheory]
    [InlineData("matching")]
    [InlineData("missing")]
    [InlineData("other-source")]
    [InlineData("other-runtime")]
    public async Task Public_delete_accepts_only_exact_source_bound_local_ocr_work(string binding)
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("public-ocr-deleting", SourceRootState.Enabled, now);
        var control = await SeedRootAsync("public-ocr-control", SourceRootState.Enabled, now);
        var taskId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            AddLocalOcrTask(setup, deleting, taskId, GpuMiniTaskExecutionState.Completed, now);
            AddLocalOcrTask(setup, control, Guid.NewGuid(), GpuMiniTaskExecutionState.Completed, now);
            var request = setup.DocumentOcrRequests.Local.Single(value => value.MiniTaskId == taskId);
            if (binding == "missing") setup.DocumentOcrRequests.Remove(request);
            if (binding == "other-runtime") request.ModelRuntimeKey = "unknown-runtime";
            if (binding == "other-source")
            {
                request.PipelineRecordId = control.RecordId;
                request.RetainedSourceRevisionId = control.RevisionId;
            }
            await setup.SaveChangesAsync();
        }
        var factory = SqlTestData.CreateFactory(_fixture);
        var service = new NativeCorpusCommandService(
            new SqlNativeOperationStore(factory, TimeProvider.System),
            new SqlNativeCorpusActionStore(factory, new NoRootCreationPolicy(), new LocalPrivateContentDisclosure()));
        var mutation = new NativeCorpusMutation("root_delete", JsonSerializer.SerializeToElement(new { rootId = deleting.RootId }));
        var preview = await service.PreviewAsync(mutation, "test", CancellationToken.None);
        long initialCorpusVersion;
        await using (var initialState = CreateContext())
            initialCorpusVersion = (await initialState.IndexState.SingleAsync()).CorpusVersion;
        if (binding == "matching")
        {
            var receipt = await service.CommitAsync(mutation, preview.ConfirmationId, $"delete-ocr:{deleting.RootId:N}", "test", CancellationToken.None);
            Assert.Equal("completed", receipt.Outcome);
            await using (var afterDelete = CreateContext())
                Assert.Equal(initialCorpusVersion + 1, (await afterDelete.IndexState.SingleAsync()).CorpusVersion);
            Assert.True(await new SourceDeletionCoordinator(new SqlSourceDeletionStore(factory, TimeProvider.System)).RunOneAsync(CancellationToken.None));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<NativeOperationException>(() => service.CommitAsync(
                mutation, preview.ConfirmationId, $"delete-ocr:{deleting.RootId:N}", "test", CancellationToken.None).AsTask());
            Assert.Equal("source-delete-external-execution-owned", failure.ReasonCode);
        }
        await using var verification = CreateContext();
        Assert.Equal(binding != "matching", await verification.SourceRootConfigurations.AnyAsync(value => value.Id == deleting.RootId));
        Assert.Equal(binding != "matching", await verification.GpuMiniTasks.AnyAsync(value => value.Id == taskId));
        Assert.True(await verification.SourceRootConfigurations.AnyAsync(value => value.Id == control.RootId));
        Assert.True(await verification.DocumentOcrRequests.AnyAsync(value => value.PipelineRecordId == control.RecordId));
        Assert.True(await verification.GpuMiniTasks.AnyAsync(value => value.ParentJobId == control.JobId));
    }

    [NativeSqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reversed_embedding_request_refuses_deletion_and_preserves_the_other_roots_execution(bool publicPath)
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("embedding-reverse-delete", publicPath ? SourceRootState.Enabled : SourceRootState.Deleting, now);
        var control = await SeedRootAsync("embedding-reverse-control", SourceRootState.Enabled, now);
        var runtime = new EmbeddingGpuRuntime(BgeOfflineModels.GpuRuntimeKey, BgeOfflineModels.GpuSettingsFingerprint,
            new(BgeOfflineModels.EmbeddingFingerprint, 1024), 1024);
        var miniTaskId = Guid.NewGuid();
        var generationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            var job = await setup.Jobs.SingleAsync(value => value.Id == control.JobId);
            job.Stage = (int)FluxKnowledge.Domain.Pipeline.PipelineStage.Embed;
            job.Operation = PipelineOperations.Embed;
            setup.IndexGenerations.Add(new IndexGenerationEntity
            {
                Id = generationId, EmbeddingJobId = job.Id, CorpusEpoch = (await setup.IndexState.SingleAsync()).CorpusEpoch,
                CorpusVersion = (await setup.IndexState.SingleAsync()).CorpusVersion,
                ModelFingerprint = runtime.Profile.ModelFingerprint, Dimensions = 1024, IndexPath = "", MetadataChecksum = EmbedDraftDefaults.MetadataChecksum,
                VectorCount = 0, CreatedAtUtc = now
            });
            setup.GpuMiniTasks.Add(new GpuMiniTaskEntity
            {
                Id = miniTaskId, ParentJobId = job.Id, SourceRevision = 1, PriorityLane = (int)GpuPriorityLane.DocumentIndexing,
                ModelRuntimeKey = runtime.RuntimeKey, SettingsFingerprint = runtime.SettingsFingerprint, EstimatedBytes = 1024,
                IdempotencyKey = $"embedding-reverse:{miniTaskId:N}", ExecutionState = (int)GpuMiniTaskExecutionState.Completed, CreatedAtUtc = now
            });
            setup.EmbeddingGpuRequests.Add(new EmbeddingGpuRequestEntity
            {
                MiniTaskId = miniTaskId, ParentJobId = job.Id, PipelineRecordId = deleting.RecordId, SourceRevision = 1,
                GenerationId = generationId, CorpusEpoch = (await setup.IndexState.SingleAsync()).CorpusEpoch,
                ModelFingerprint = runtime.Profile.ModelFingerprint, Dimensions = 1024, InputsJson = "[]",
                InputDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("[]"u8.ToArray())),
                State = 2, NativeCleanupConfirmed = true, CleanupConfirmedAtUtc = now, CreatedAtUtc = now, UpdatedAtUtc = now
            });
            if (!publicPath) setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = Guid.NewGuid(), SourceRootId = deleting.RootId, State = 0, Phase = "accepted", CreatedAtUtc = now, UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }
        var factory = SqlTestData.CreateFactory(_fixture);
        if (publicPath)
        {
            var service = new NativeCorpusCommandService(new SqlNativeOperationStore(factory, TimeProvider.System, embeddingRuntime: runtime),
                new SqlNativeCorpusActionStore(factory, new NoRootCreationPolicy(), new LocalPrivateContentDisclosure()));
            var mutation = new NativeCorpusMutation("root_delete", JsonSerializer.SerializeToElement(new { rootId = deleting.RootId }));
            var preview = await service.PreviewAsync(mutation, "test", CancellationToken.None);
            var refusal = await Assert.ThrowsAsync<NativeOperationException>(() => service.CommitAsync(mutation, preview.ConfirmationId,
                $"embedding-reverse-delete:{deleting.RootId:N}", "test", CancellationToken.None).AsTask());
            Assert.Equal("source-delete-external-execution-owned", refusal.ReasonCode);
        }
        else
        {
            Assert.False(await new SourceDeletionCoordinator(new SqlSourceDeletionStore(factory, TimeProvider.System, embeddingRuntime: runtime)).RunOneAsync(CancellationToken.None));
            await using var failure = CreateContext();
            Assert.Equal("source-delete-external-execution-owned", (await failure.SourceDeletionOperations.SingleAsync()).ReasonCode);
        }
        await using var check = CreateContext();
        Assert.True(await check.GpuMiniTasks.AnyAsync(value => value.Id == miniTaskId && value.ParentJobId == control.JobId));
        Assert.True(await check.EmbeddingGpuRequests.AnyAsync(value => value.MiniTaskId == miniTaskId));
        Assert.True(await check.IndexGenerations.AnyAsync(value => value.Id == generationId && value.EmbeddingJobId == control.JobId));
        Assert.True(await check.SourceRootConfigurations.AnyAsync(value => value.Id == control.RootId));
        Assert.True(await check.PipelineRecords.AnyAsync(value => value.Id == control.RecordId));
        Assert.True(await check.PipelineRecords.AnyAsync(value => value.Id == deleting.RecordId));
    }

    private sealed class NoRootCreationPolicy : ISourceRootPathPolicy
    {
        public SourceRootPathValidation ValidateAndCanonicalise(SourceRootCreateRequest request) => throw new NotSupportedException();
    }

    [NativeSqlServerFact]
    public async Task Coordinator_purges_only_completed_local_ocr_execution_owned_by_the_deleting_source()
    {
        var now = DateTimeOffset.Parse("2026-09-20T15:30:00+00:00");
        var deleting = await SeedRootAsync("local-ocr-deleting", SourceRootState.Deleting, now);
        var control = await SeedRootAsync("local-ocr-control", SourceRootState.Enabled, now);
        var operationId = Guid.NewGuid();
        var deletingTaskId = Guid.NewGuid();
        var orphanedDeletingRequestId = Guid.NewGuid();
        var controlTaskId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            AddLocalOcrTask(setup, deleting, deletingTaskId, GpuMiniTaskExecutionState.Completed, now);
            AddLocalOcrRequest(setup, deleting, orphanedDeletingRequestId, now);
            AddLocalOcrTask(setup, control, controlTaskId, GpuMiniTaskExecutionState.Completed, now);
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(
            new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        Assert.Null(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == deleting.RootId));
        Assert.Null(await verification.DocumentOcrRequests.SingleOrDefaultAsync(value => value.MiniTaskId == deletingTaskId));
        Assert.Null(await verification.DocumentOcrRequests.SingleOrDefaultAsync(value => value.MiniTaskId == orphanedDeletingRequestId));
        Assert.Null(await verification.GpuMiniTasks.SingleOrDefaultAsync(value => value.Id == deletingTaskId));
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == control.RootId));
        Assert.NotNull(await verification.DocumentOcrRequests.SingleOrDefaultAsync(value => value.MiniTaskId == controlTaskId));
        Assert.NotNull(await verification.GpuMiniTasks.SingleOrDefaultAsync(value => value.Id == controlTaskId));
        Assert.Equal("completed", await verification.SourceDeletionOperations.Where(value => value.Id == operationId)
            .Select(value => value.Phase).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Coordinator_requests_cooperative_stop_before_deleting_an_active_local_ocr_execution()
    {
        var now = DateTimeOffset.Parse("2026-09-20T15:35:00+00:00");
        var deleting = await SeedRootAsync("local-ocr-active", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        var miniTaskId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            AddLocalOcrTask(setup, deleting, miniTaskId, GpuMiniTaskExecutionState.Active, now);
            await setup.SaveChangesAsync();
        }

        var executions = new PaddleOcrVlmExecutionRegistry();
        using var execution = executions.Begin(miniTaskId);
        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(
            SqlTestData.CreateFactory(_fixture), TimeProvider.System, executions));

        Assert.False(await coordinator.RunOneAsync(CancellationToken.None));
        Assert.True(execution.IsCancellationRequested);

        await using var verification = CreateContext();
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == deleting.RootId));
        Assert.NotNull(await verification.DocumentOcrRequests.SingleOrDefaultAsync(value => value.MiniTaskId == miniTaskId));
        Assert.NotNull(await verification.GpuMiniTasks.SingleOrDefaultAsync(value => value.Id == miniTaskId));
        var operation = await verification.SourceDeletionOperations.SingleAsync(value => value.Id == operationId);
        Assert.Equal(0, operation.State);
        Assert.Equal("draining", operation.Phase);
    }

    [NativeSqlServerFact]
    public async Task Expired_deletion_claim_is_recovered_and_the_previous_worker_cannot_fail_the_new_owner()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("expired-lease", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        var expiredLeaseId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 1,
                LeaseId = expiredLeaseId,
                LeaseExpiresAtUtc = now.AddMinutes(-1),
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var recovered = await store.ClaimNextAsync(CancellationToken.None);
        Assert.NotNull(recovered);
        Assert.Equal(operationId, recovered.OperationId);
        Assert.NotEqual(expiredLeaseId, recovered.LeaseId);
        await store.FailAsync(
            new SourceDeletionWorkItem(operationId, deleting.RootId, expiredLeaseId, "accepted"),
            "stale-worker",
            CancellationToken.None);

        await using var verification = CreateContext();
        var operation = await verification.SourceDeletionOperations.SingleAsync(row => row.Id == operationId);
        Assert.Equal(1, operation.State);
        Assert.Equal(recovered.LeaseId, operation.LeaseId);
        Assert.NotEqual("stale-worker", operation.ReasonCode);
    }

    [NativeSqlServerFact]
    public async Task Cleanup_rechecks_a_late_shared_artifact_before_removing_its_physical_target()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("late-shared-artifact", SourceRootState.Deleting, now);
        var control = await SeedRootAsync("late-shared-control", SourceRootState.Enabled, now);
        var operationId = Guid.NewGuid();
        var contentSha256 = new string('b', 64);
        var relativePath = $"sha256\\{contentSha256[..2]}\\{contentSha256}.bin";
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceArtifacts.Add(new SourceArtifactEntity
            {
                Id = Guid.NewGuid(),
                SourceRevisionId = deleting.RevisionId,
                ContentSha256 = contentSha256,
                StoreRelativePath = relativePath,
                ByteLength = 4,
                ChecksumVerifiedAtUtc = now,
                ReferenceCount = 1
            });
            await setup.SaveChangesAsync();
        }

        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        await AdvanceSqlToFilesAsync(store, operationId);

        await using (var writer = CreateContext())
        {
            writer.SourceArtifacts.Add(new SourceArtifactEntity
            {
                Id = Guid.NewGuid(),
                SourceRevisionId = control.RevisionId,
                ContentSha256 = contentSha256,
                StoreRelativePath = relativePath,
                ByteLength = 4,
                ChecksumVerifiedAtUtc = now,
                ReferenceCount = 1
            });
            await writer.SaveChangesAsync();
        }

        var files = new RecordingFileStore();
        var coordinator = new SourceDeletionCoordinator(store, fileStore: files,
            artifactPublicationGate: new SqlSourceArtifactPublicationGate(SqlTestData.CreateFactory(_fixture)));
        Assert.True(await RunDeletionUntilStoppedAsync(coordinator));
        Assert.Equal(0, files.DeleteCalls);

        await using var verification = CreateContext();
        Assert.Contains(await verification.SourceArtifacts.ToListAsync(), artifact => artifact.SourceRevisionId == control.RevisionId);
        Assert.Equal(1, await verification.SourceDeletionOperations.Where(item => item.Id == operationId)
            .Select(item => item.SharedArtifactCount).SingleAsync());
        Assert.Equal(3, await verification.SourceDeletionOperations.Where(item => item.Id == operationId)
            .Select(item => item.State).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Cleanup_waits_for_shared_publication_then_preserves_the_new_reference()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("publication-race-delete", SourceRootState.Deleting, now);
        var control = await SeedRootAsync("publication-race-control", SourceRootState.Enabled, now);
        var operationId = Guid.NewGuid();
        var contentSha256 = new string('c', 64);
        var relativePath = $"sha256\\{contentSha256[..2]}\\{contentSha256}.bin";
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceArtifacts.Add(new SourceArtifactEntity
            {
                Id = Guid.NewGuid(),
                SourceRevisionId = deleting.RevisionId,
                ContentSha256 = contentSha256,
                StoreRelativePath = relativePath,
                ByteLength = 4,
                ChecksumVerifiedAtUtc = now,
                ReferenceCount = 1
            });
            await setup.SaveChangesAsync();
        }

        var factory = SqlTestData.CreateFactory(_fixture);
        var gate = new SqlSourceArtifactPublicationGate(factory);
        var fileStore = new RecordingFileStore();
        var coordinator = new SourceDeletionCoordinator(
            new SqlSourceDeletionStore(factory, TimeProvider.System),
            fileStore: fileStore,
            artifactPublicationGate: gate);
        await using var publicationLease = await gate.AcquireSharedAsync(contentSha256, CancellationToken.None);

        Assert.False(await coordinator.RunOneAsync(CancellationToken.None));
        Assert.Equal(0, fileStore.DeleteCalls);

        await using (var writer = CreateContext())
        {
            writer.SourceArtifacts.Add(new SourceArtifactEntity
            {
                Id = Guid.NewGuid(),
                SourceRevisionId = control.RevisionId,
                ContentSha256 = contentSha256,
                StoreRelativePath = relativePath,
                ByteLength = 4,
                ChecksumVerifiedAtUtc = now,
                ReferenceCount = 1
            });
            await writer.SaveChangesAsync();
        }
        await publicationLease.DisposeAsync();

        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));
        Assert.Equal(0, fileStore.DeleteCalls);
        await using var verification = CreateContext();
        Assert.NotNull(await verification.SourceArtifacts.SingleOrDefaultAsync(artifact => artifact.SourceRevisionId == control.RevisionId));
        Assert.Equal("completed", await verification.SourceDeletionOperations
            .Where(operation => operation.Id == operationId)
            .Select(operation => operation.Phase)
            .SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Coordinator_removes_an_expired_processing_job_instead_of_draining_forever()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("expired-processing-job", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            var job = await setup.Jobs.SingleAsync(value => value.Id == deleting.JobId);
            job.PublicState = (int)FluxKnowledge.Domain.Jobs.PublicJobState.WorkerProcessing;
            job.LeaseOwner = "crashed-source-worker";
            job.LeaseExpiresAtUtc = now.AddMinutes(-1);
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(
            SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        Assert.Null(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == deleting.RootId));
        Assert.Null(await verification.Jobs.SingleOrDefaultAsync(value => value.Id == deleting.JobId));
        Assert.Equal("completed", await verification.SourceDeletionOperations
            .Where(value => value.Id == operationId)
            .Select(value => value.Phase)
            .SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Coordinator_drains_a_live_outbox_lease_before_removing_owned_state()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("outbox-lease", SourceRootState.Deleting, now);
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            var outbox = await setup.OutboxMessages.SingleAsync(value => value.PipelineRecordId == deleting.RecordId);
            outbox.LeaseOwner = "live-source-delete-test";
            outbox.LeaseExpiresAtUtc = now.AddMinutes(1);
            await setup.SaveChangesAsync();
        }

        var coordinator = new SourceDeletionCoordinator(new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.False(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(value => value.Id == deleting.RootId));
        var operation = await verification.SourceDeletionOperations.SingleAsync(value => value.Id == operationId);
        Assert.Equal(0, operation.State);
        Assert.Equal("draining", operation.Phase);
    }

    [NativeSqlServerFact]
    public async Task Coordinator_cuts_over_to_a_survivor_generation_before_removing_a_vector_owning_root()
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:45:00+00:00");
        var deleting = await SeedRootAsync("cutover-deleting", SourceRootState.Deleting, now);
        var survivor = await SeedRootAsync("cutover-survivor", SourceRootState.Enabled, now);
        var retiredGenerationId = Guid.NewGuid();
        var survivorGenerationId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.IndexGenerations.Add(new IndexGenerationEntity
            {
                Id = retiredGenerationId,
                ModelFingerprint = "source-deletion-test:1",
                Dimensions = 1,
                IndexPath = "retired",
                MetadataChecksum = new string('a', 64),
                VectorCount = 2,
                CreatedAtUtc = now,
                ValidatedAtUtc = now
            });
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var deletingVector = await AddVectorAsync(deleting, retiredGenerationId, "remove", now);
        var survivorVector = await AddVectorAsync(survivor, retiredGenerationId, "retain", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.AddRange(
                new IndexGenerationVectorEntity { GenerationId = retiredGenerationId, VectorId = deletingVector.VectorId },
                new IndexGenerationVectorEntity { GenerationId = retiredGenerationId, VectorId = survivorVector.VectorId });
            await setup.SaveChangesAsync();
        }

        await using var stampContext = CreateContext();
        var corpusState = await stampContext.IndexState.SingleAsync();
        var corpusStamp = new CorpusPublicationStamp(corpusState.CorpusEpoch, corpusState.CorpusVersion);
        var candidate = new IndexGenerationCandidateSnapshot(
            new IndexGenerationDescriptor(
                survivorGenerationId,
                "source-deletion-test:1",
                1,
                "survivor",
                ComputeMetadataChecksum("source-deletion-test:1", 1, [Canonical(survivorVector)]),
                1, corpusStamp),
            [Canonical(survivorVector)], corpusStamp);
        var coordinator = new SourceDeletionCoordinator(
            new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System),
            new FixedGenerationPublisher(candidate),
            new SuccessfulFileStore(),
            queryCleanupGate: new SqlDerivedIndexRecoveryStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await RunDeletionUntilStoppedAsync(coordinator));

        await using var verification = CreateContext();
        Assert.Null(await verification.SourceRootConfigurations.SingleOrDefaultAsync(row => row.Id == deleting.RootId));
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(row => row.Id == survivor.RootId));
        Assert.Null(await verification.Vectors.SingleOrDefaultAsync(row => row.VectorId == deletingVector.VectorId));
        Assert.NotNull(await verification.Vectors.SingleOrDefaultAsync(row => row.VectorId == survivorVector.VectorId));
        var retired = await verification.IndexGenerations.SingleAsync(row => row.Id == retiredGenerationId);
        Assert.NotNull(retired.RetiredAtUtc);
        Assert.Equal(survivorGenerationId, (await verification.IndexState.SingleAsync(row => row.Id == 1)).ActiveIndexGenerationId);
        Assert.Equal([survivorVector.VectorId], await verification.IndexGenerationVectors
            .Where(row => row.GenerationId == survivorGenerationId)
            .Select(row => row.VectorId)
            .ToArrayAsync());
        Assert.Equal("completed", (await verification.SourceDeletionOperations.SingleAsync(row => row.Id == operationId)).Phase);
    }

    [NativeSqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Coordinator_retires_an_owned_unplaced_embedding_draft_without_vectors(bool hasOwningJob)
    {
        var now = DateTimeOffset.Parse("2026-09-18T11:55:00+00:00");
        var deleting = await SeedRootAsync("draft-deleting", SourceRootState.Deleting, now);
        var survivor = await SeedRootAsync("draft-survivor", SourceRootState.Enabled, now);
        var activeGenerationId = Guid.NewGuid();
        var survivorGenerationId = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            // A pointer on its own cannot prove ownership of a draft with no vectors.
            var job = await setup.Jobs.SingleAsync(row => row.Id == deleting.JobId);
            var delivery = await setup.OutboxMessages.SingleAsync(row => row.JobId == job.Id);
            job.Stage = delivery.Stage = (int)FluxKnowledge.Domain.Pipeline.PipelineStage.Embed;
            job.Operation = delivery.Operation = PipelineOperations.Embed;
            setup.IndexGenerations.AddRange(
                new IndexGenerationEntity
                {
                    Id = activeGenerationId,
                    ModelFingerprint = "source-deletion-test:1",
                    Dimensions = 1,
                    IndexPath = "draft-active",
                    MetadataChecksum = new string('a', 64),
                    VectorCount = 2,
                    CreatedAtUtc = now,
                    ValidatedAtUtc = now
                },
                new IndexGenerationEntity
                {
                    Id = draftId,
                    EmbeddingJobId = hasOwningJob ? job.Id : null,
                    ModelFingerprint = "source-deletion-test:1",
                    Dimensions = 1,
                    IndexPath = string.Empty,
                    MetadataChecksum = new string('0', 64),
                    VectorCount = 0,
                    CreatedAtUtc = now
                });
            setup.Artifacts.Add(new ArtifactEntity
            {
                Id = Guid.NewGuid(),
                PipelineRecordId = deleting.RecordId,
                SourceRevision = 1,
                Stage = (int)FluxKnowledge.Domain.Pipeline.PipelineStage.Embed,
                ContentHash = EmbedDraftDefaults.EmptyArtifactContentHash,
                ContentType = EmbedDraftDefaults.ArtifactContentType,
                SearchText = draftId.ToString("D"),
                CreatedAtUtc = now
            });
            setup.SourceDeletionOperations.Add(new SourceDeletionOperationEntity
            {
                Id = operationId,
                SourceRootId = deleting.RootId,
                State = 0,
                Phase = "accepted",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            await setup.SaveChangesAsync();
        }

        var deletingVector = await AddVectorAsync(deleting, activeGenerationId, "remove draft owner", now);
        var survivorVector = await AddVectorAsync(survivor, activeGenerationId, "retain draft survivor", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.AddRange(
                new IndexGenerationVectorEntity { GenerationId = activeGenerationId, VectorId = deletingVector.VectorId },
                new IndexGenerationVectorEntity { GenerationId = activeGenerationId, VectorId = survivorVector.VectorId });
            var indexState = await setup.IndexState.SingleAsync(row => row.Id == 1);
            indexState.ActiveIndexGenerationId = activeGenerationId;
            indexState.EmptyCatalogueValidatedAtUtc = null;
            await setup.SaveChangesAsync();
        }

        await using var stampContext = CreateContext();
        var corpusState = await stampContext.IndexState.SingleAsync();
        var corpusStamp = new CorpusPublicationStamp(corpusState.CorpusEpoch, corpusState.CorpusVersion);
        var candidate = new IndexGenerationCandidateSnapshot(
            new IndexGenerationDescriptor(
                survivorGenerationId,
                "source-deletion-test:1",
                1,
                "draft-survivor-generation",
                ComputeMetadataChecksum("source-deletion-test:1", 1, [Canonical(survivorVector)]),
                1, corpusStamp),
            [Canonical(survivorVector)], corpusStamp);
        var coordinator = new SourceDeletionCoordinator(
            new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System),
            new FixedGenerationPublisher(candidate),
            new SuccessfulFileStore(),
            queryCleanupGate: new SqlDerivedIndexRecoveryStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System));

        Assert.True(await coordinator.RunOneAsync(CancellationToken.None));

        await using var verification = CreateContext();
        var draft = await verification.IndexGenerations.SingleAsync(row => row.Id == draftId);
        if (hasOwningJob) Assert.NotNull(draft.RetiredAtUtc);
        else Assert.Null(draft.RetiredAtUtc);
        Assert.Null(draft.EmbeddingJobId);
        Assert.False(await verification.Artifacts.AnyAsync(row => row.PipelineRecordId == deleting.RecordId));
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(row => row.Id == survivor.RootId));
    }

    [NativeSqlServerFact]
    public async Task Older_deletion_clears_search_without_purging_a_later_pending_deletions_owned_vector()
    {
        var now = DateTimeOffset.Parse("2026-09-18T12:00:00+00:00");
        var older = await SeedRootAsync("older-deletion", SourceRootState.Deleting, now);
        var later = await SeedRootAsync("later-deletion", SourceRootState.Deleting, now);
        var retiredGenerationId = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            setup.IndexGenerations.Add(new IndexGenerationEntity
            {
                Id = retiredGenerationId,
                ModelFingerprint = "source-deletion-test:1",
                Dimensions = 1,
                IndexPath = "retired-two-deletions",
                MetadataChecksum = new string('a', 64),
                VectorCount = 2,
                CreatedAtUtc = now,
                ValidatedAtUtc = now
            });
            setup.SourceDeletionOperations.AddRange(
                new SourceDeletionOperationEntity
                {
                    Id = Guid.NewGuid(),
                    SourceRootId = older.RootId,
                    State = 0,
                    Phase = "accepted",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SourceDeletionOperationEntity
                {
                    Id = Guid.NewGuid(),
                    SourceRootId = later.RootId,
                    State = 0,
                    Phase = "accepted",
                    CreatedAtUtc = now.AddSeconds(1),
                    UpdatedAtUtc = now.AddSeconds(1)
                });
            await setup.SaveChangesAsync();
        }

        var olderVector = await AddVectorAsync(older, retiredGenerationId, "older", now);
        var laterVector = await AddVectorAsync(later, retiredGenerationId, "later", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.AddRange(
                new IndexGenerationVectorEntity { GenerationId = retiredGenerationId, VectorId = olderVector.VectorId },
                new IndexGenerationVectorEntity { GenerationId = retiredGenerationId, VectorId = laterVector.VectorId });
            await setup.SaveChangesAsync();
        }

        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        var claimed = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(CancellationToken.None));
        Assert.Equal(older.RootId, claimed.SourceRootId);
        Assert.True((await store.PurgeAsync(claimed, survivorGeneration: null, CancellationToken.None)).RequiresIndexBuild);

        var membership = await new SqlPipelineStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System)
            .ReadEligibleVectorsAsync(CancellationToken.None);
        Assert.Empty(membership);

        var rebuilding = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(CancellationToken.None));
        var completedPurge = await store.PurgeAsync(rebuilding, survivorGeneration: null, CancellationToken.None);

        Assert.Equal("cleanup-memberships", completedPurge.Phase);
        await AdvanceSqlToFilesAsync(store, claimed.OperationId);
        await using var verification = CreateContext();
        var projection = await verification.IndexState.SingleAsync();
        Assert.Null(projection.ActiveIndexGenerationId);
        Assert.Null(projection.EmptyCatalogueValidatedAtUtc);
        Assert.NotNull(await verification.IndexGenerations.SingleOrDefaultAsync(generation => generation.Id == retiredGenerationId));
        Assert.NotNull(await verification.SourceRootConfigurations.SingleOrDefaultAsync(root => root.Id == later.RootId));
        Assert.False(await verification.Vectors.Where(vector => vector.VectorId == laterVector.VectorId)
            .Select(vector => vector.IsDeleted).SingleAsync());
        var recovery = await new SqlDerivedIndexRecoveryStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System)
            .ReadActiveAsync(CancellationToken.None);
        Assert.True(recovery.IsProjectionUnavailable);
        Assert.False(recovery.IsValidatedEmptyCatalogue);
    }

    private async Task<SeededRoot> SeedRootAsync(string name, SourceRootState state, DateTimeOffset now)
    {
        var rootId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var identityId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var outboxId = Guid.NewGuid();
        await using var context = CreateContext();
        context.SourceRootConfigurations.Add(new SourceRootConfigurationEntity
        {
            Id = rootId,
            CanonicalPath = $"C:\\source-deletion-tests\\{rootId:N}",
            DisplayName = name,
            State = (int)state,
            Recursive = true,
            IncludePatternsJson = "[]",
            ExcludePatternsJson = "[]",
            AllowedClassificationsJson = "[\"text/plain\"]",
            MaximumFileBytes = 16L * 1024 * 1024,
            ReconciliationCadenceSeconds = 900,
            ConfigurationRevision = 1,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        context.SourceRevisions.Add(new SourceRevisionEntity
        {
            Id = revisionId,
            SourceRootId = rootId,
            StableSourceIdentity = $"source-deletion:{revisionId:N}",
            Revision = 1,
            ContentSha256 = new string('a', 64),
            CanonicalPath = $"C:\\source-deletion-tests\\{rootId:N}\\document.txt",
            Classification = "AcceptedUtf8Text",
            Extension = ".txt",
            ByteLength = 4,
            DiscoveredAtUtc = now,
            DiscoveryEvidenceJson = "{}"
        });
        context.SourceIdentities.Add(new SourceIdentityEntity
        {
            Id = identityId,
            SourceKind = "local file",
            StableKey = $"source-deletion:{rootId:N}",
            CreatedAtUtc = now
        });
        context.PipelineRecords.Add(new PipelineRecordEntity
        {
            Id = recordId,
            SourceIdentityId = identityId,
            SourceRevisionId = revisionId,
            Revision = 1,
            ContentHash = new string('a', 64),
            RootLineageRecordId = recordId,
            CurrentStage = 0,
            RegisteredAtUtc = now
        });
        context.Jobs.Add(new JobEntity
        {
            Id = jobId,
            PipelineRecordId = recordId,
            SourceRevision = 1,
            Stage = 0,
            Operation = "extract-utf8",
            PublicState = 0,
            DueAtUtc = now
        });
        context.OutboxMessages.Add(new OutboxMessageEntity
        {
            Id = outboxId,
            JobId = jobId,
            PipelineRecordId = recordId,
            SourceRevision = 1,
            Stage = 0,
            Operation = "extract-utf8",
            DispatchGeneration = 0,
            IdempotencyKey = $"source-deletion:{rootId:N}",
            DueAtUtc = now,
            CreatedAtUtc = now
        });
        await context.SaveChangesAsync();
        return new SeededRoot(rootId, revisionId, recordId, jobId);
    }

    private async Task<Guid> AddDeletionAsync(SeededRoot source, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        await using var context = CreateContext();
        context.SourceDeletionOperations.Add(new()
        {
            Id = id, SourceRootId = source.RootId, State = 0, Phase = "accepted",
            CreatedAtUtc = now, UpdatedAtUtc = now
        });
        await context.SaveChangesAsync();
        return id;
    }

    private FluxKnowledgeDbContext CreateContext() => new(
        new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(_fixture.ConnectionString)
            .Options);

    private sealed record SeededRoot(Guid RootId, Guid RevisionId, Guid RecordId, Guid JobId);

    private static void AddLocalOcrTask(
        FluxKnowledgeDbContext context,
        SeededRoot root,
        Guid miniTaskId,
        GpuMiniTaskExecutionState executionState,
        DateTimeOffset now)
    {
        context.GpuMiniTasks.Add(new GpuMiniTaskEntity
        {
            Id = miniTaskId,
            ParentJobId = root.JobId,
            SourceRevision = 1,
            PriorityLane = 0,
            ModelRuntimeKey = PaddleOcrVlmRuntimeContract.ModelRuntimeKey,
            SettingsFingerprint = PaddleOcrVlmRuntimeContract.SettingsFingerprint,
            EstimatedBytes = PaddleOcrVlmRuntimeContract.EstimatedDocumentBytes,
            IdempotencyKey = $"source-delete-local-ocr:{root.RecordId:N}:{miniTaskId:N}",
            ExecutionState = (int)executionState,
            CreatedAtUtc = now
        });
        AddLocalOcrRequest(context, root, miniTaskId, now);
    }

    private static void AddLocalOcrRequest(
        FluxKnowledgeDbContext context,
        SeededRoot root,
        Guid miniTaskId,
        DateTimeOffset now)
    {
        context.DocumentOcrRequests.Add(new DocumentOcrRequestEntity
        {
            MiniTaskId = miniTaskId,
            ParentJobId = root.JobId,
            PipelineRecordId = root.RecordId,
            SourceRevision = 1,
            RetainedSourceRevisionId = root.RevisionId,
            ContentSha256 = new string('a', 64),
            RequestedPageIndexesJson = "[0]",
            ModelRuntimeKey = PaddleOcrVlmRuntimeContract.ModelRuntimeKey,
            SettingsFingerprint = PaddleOcrVlmRuntimeContract.SettingsFingerprint,
            State = (int)DocumentOcrRequestState.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
    }

    private async Task<VectorEntity> AddVectorAsync(SeededRoot root, Guid generationId, string content, DateTimeOffset now)
    {
        var values = new byte[] { 0, 0, 0, 0 };
        await using var context = CreateContext();
        var published = await context.PipelineRecords.SingleAsync(record => record.Id == root.RecordId);
        published.CurrentStage = (int)FluxKnowledge.Domain.Pipeline.PipelineStage.Publish;
        published.CompletionCriteriaMet = true;
        var artifact = new ArtifactEntity
        {
            Id = Guid.NewGuid(),
            PipelineRecordId = root.RecordId,
            SourceRevision = 1,
            Stage = 3,
            ContentHash = new string('a', 64),
            ContentType = "text/plain",
            SearchText = content,
            CreatedAtUtc = now
        };
        var chunk = new TextChunkEntity
        {
            Artifact = artifact,
            SourceRevision = 1,
            Ordinal = 0,
            StartOffset = 0,
            Length = content.Length,
            Content = content,
            ContentHash = new string('c', 64)
        };
        var vector = new VectorEntity
        {
            TextChunk = chunk,
            SourceRevision = 1,
            ModelFingerprint = "source-deletion-test:1",
            Dimensions = 1,
            Values = values,
            TextChunkContentHash = chunk.ContentHash,
            PayloadChecksum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(values)),
            IndexGenerationId = generationId,
            CreatedAtUtc = now
        };
        context.Vectors.Add(vector);
        await context.SaveChangesAsync();
        return vector;
    }

    private static CanonicalVector Canonical(VectorEntity vector) => new(
        vector.VectorId,
        vector.TextChunkId,
        vector.ModelFingerprint,
        vector.Dimensions,
        vector.Values,
        vector.TextChunkContentHash,
        vector.PayloadChecksum,
        vector.SourceRevision);

    private static string ComputeMetadataChecksum(string modelFingerprint, int dimensions, IReadOnlyList<CanonicalVector> vectors)
    {
        var data = $"{modelFingerprint}|cos|{dimensions}|{string.Join(',', vectors.Select(vector => $"{vector.VectorId}:{vector.PayloadChecksum}"))}";
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data)));
    }

    private sealed class FixedGenerationPublisher(IndexGenerationCandidateSnapshot candidate) : IIndexGenerationPublisher
    {
        public ValueTask<IndexGenerationCandidateSnapshot> BuildAndPlaceAsync(Guid indexGenerationId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(candidate);

        public ValueTask<IndexGenerationDescriptor> RebuildFromSqlAsync(Guid indexGenerationId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(candidate.Generation);
    }

    private sealed class SuccessfulFileStore : ISourceDeletionFileStore
    {
        public ValueTask<SourceDeletionFileResult> DeleteAsync(SourceDeletionFileTarget target, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new SourceDeletionFileResult(true));
    }

    private sealed class RecordingFileStore : ISourceDeletionFileStore
    {
        public int DeleteCalls { get; private set; }

        public ValueTask<SourceDeletionFileResult> DeleteAsync(SourceDeletionFileTarget target, CancellationToken cancellationToken)
        {
            DeleteCalls++;
            return ValueTask.FromResult(new SourceDeletionFileResult(true));
        }
    }

    private sealed class RetryingContextFactory(string connectionString) : IDbContextFactory<FluxKnowledgeDbContext>
    {
        private readonly DbContextOptions<FluxKnowledgeDbContext> _options =
            new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
                .UseSqlServer(connectionString, sqlServer => sqlServer.EnableRetryOnFailure())
                .Options;

        public FluxKnowledgeDbContext CreateDbContext() => new(_options);
    }

    private sealed class CommitLossContextFactory(string connectionString) : IDbContextFactory<FluxKnowledgeDbContext>
    {
        private readonly DbContextOptions<FluxKnowledgeDbContext> _options = new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(connectionString, sql => sql.ExecutionStrategy(dependencies => new CommitLossRetryStrategy(dependencies)))
            .AddInterceptors(new LoseOneCommitAcknowledgement())
            .Options;
        public FluxKnowledgeDbContext CreateDbContext() => new(_options);
    }

    private sealed class LoseOneCommitAcknowledgement : DbTransactionInterceptor
    {
        private int _commits;
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _commits) == 1) throw new CommitAcknowledgementLostException();
            return Task.CompletedTask;
        }
    }

    private sealed class CommitLossRetryStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is CommitAcknowledgementLostException;
    }

    private sealed class CommitAcknowledgementLostException : Exception;
}
