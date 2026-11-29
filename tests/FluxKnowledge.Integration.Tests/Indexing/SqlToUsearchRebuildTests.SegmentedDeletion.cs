using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.Usearch;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Files;
using FluxKnowledge.Integrations.Windows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Indexing;

public sealed partial class SqlToUsearchRebuildTests
{
    [NativeSqlServerFact]
    public async Task Segmented_deletion_resumes_after_committed_native_reclamation_before_its_receipt()
    {
        await using var environment = await PipelineEnvironment.CreateAsync(_fixture, "The independent keeper remains published.", segmented: true);
        var recordId = await environment.AddRetainedAndPumpAsync("The temporary rooted source must be removed through every native retirement phase.");
        var operation = Guid.NewGuid(); Guid root;
        await using (var db = await environment.Factory.CreateDbContextAsync())
        {
            root = await (from record in db.PipelineRecords join revision in db.SourceRevisions on record.SourceRevisionId equals revision.Id
                where record.Id == recordId select revision.SourceRootId).SingleAsync();
            (await db.SourceRootConfigurations.SingleAsync(r => r.Id == root)).State = (int)SourceRootState.Deleting;
            var state = await db.IndexState.SingleAsync(); state.CorpusVersion++;
            db.IndexProjectionChanges.Add(new() { CorpusEpoch = state.CorpusEpoch, CorpusVersion = state.CorpusVersion,
                ScopeKind = 3, ScopeId = root, CreatedAtUtc = DateTimeOffset.UtcNow });
            db.SourceDeletionOperations.Add(new() { Id = operation, SourceRootId = root, Phase = "accepted",
                CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var recovery = Path.Combine(environment.IndexRoot, "test-recovery"); Directory.CreateDirectory(recovery);
        await AuditRecoveryAsync(environment, recovery);
        var store = new SqlSourceDeletionStore(environment.Factory, TimeProvider.System, queryOwnerProbe: new WindowsInteractiveGpuOwnerProbe());
        using var scope = environment.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>();
        Assert.Equal("rebuild-index", (await store.PurgeAsync(await LeaseDeletionFixtureAsync(environment, operation), null, default)).Phase);
        var candidate = await publisher.BuildAndPlaceAsync(Guid.Empty, default);
        Assert.Equal("cleanup-memberships", (await store.PurgeAsync(await LeaseDeletionFixtureAsync(environment, operation), candidate, default)).Phase);
        SourceDeletionCoordinator Coordinator(SqlSegmentRetirementOperations maintenance) => new(store, publisher,
            new WindowsSourceDeletionFileStore(environment.ArtifactRoot, environment.IndexRoot),
            new SqlSourceArtifactPublicationGate(environment.Factory), new SqlDerivedIndexRecoveryStore(environment.Factory, TimeProvider.System),
            indexMaintenance: maintenance);
        var interrupted = false;
        var retirement = new SqlSegmentRetirementOperations(environment.Factory, new WindowsIndexProjectionFileStore(environment.IndexRoot),
            environment.IndexRoot, recovery, TimeProvider.System, new WindowsInteractiveGpuOwnerProbe())
        {
            FileOperationCheckpoint = (phase, _, _) =>
            {
                if (phase == "manifest-page-reclaimed")
                {
                    interrupted = true;
                    throw new OperationCanceledException("simulated-shutdown-before-receipt");
                }
                return ValueTask.CompletedTask;
            }
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => Coordinator(retirement).RunOneAsync(default).AsTask());
        Assert.True(interrupted);
        {
            await using var db = await environment.Factory.CreateDbContextAsync();
            var current = await db.SourceDeletionOperations.SingleAsync(d => d.Id == operation);
            Assert.Equal(1, current.State); Assert.NotNull(current.LeaseId);
            Assert.True(await db.IndexSegments.AnyAsync(s => s.State == 3 && db.SourceDeletionCleanupItems.Any(i =>
                i.SourceDeletionOperationId == operation && i.StorageKind == 4 && i.RelativePath == s.Id)));
            var manifestPaths = await db.SourceDeletionCleanupItems.Where(i => i.SourceDeletionOperationId == operation && i.StorageKind == 3 && i.State == 0)
                .Select(i => i.RelativePath).ToArrayAsync();
            Assert.NotEmpty(manifestPaths);
            var manifestIds = manifestPaths.Select(p => Guid.ParseExact(p, "N")).ToArray();
            Assert.Equal(manifestIds.Length, await db.IndexGenerations.CountAsync(g => manifestIds.Contains(g.Id) && g.RetiredAtUtc != null && g.ReclaimedAtUtc != null));
            // The interrupted worker has unwound. Simulate its durable lease
            // expiring before a fresh coordinator takes ownership.
            current.LeaseExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        var resumed = Coordinator(new SqlSegmentRetirementOperations(environment.Factory, new WindowsIndexProjectionFileStore(environment.IndexRoot),
            environment.IndexRoot, recovery, TimeProvider.System, new WindowsInteractiveGpuOwnerProbe()));
        for (var attempt = 0; attempt < 24; attempt++)
        {
            await using var db = await environment.Factory.CreateDbContextAsync();
            if (await db.SourceDeletionOperations.AnyAsync(d => d.Id == operation && d.State == 3)) break;
            Assert.True(await resumed.RunOneAsync(default));
        }
        await using var verify = await environment.Factory.CreateDbContextAsync();
        Assert.Equal(3, (await verify.SourceDeletionOperations.SingleAsync(d => d.Id == operation)).State);
        Assert.False(await verify.SourceRootConfigurations.AnyAsync(r => r.Id == root));
        Assert.False(await verify.PipelineRecords.AnyAsync(r => r.Id == recordId));
        await AssertSegmentedOracleAsync(environment);
    }

    [NativeSqlServerFact]
    public async Task Segmented_overlapping_deletions_replay_shared_manifest_and_segment_targets_without_a_pin_cycle()
    {
        await using var environment = await PipelineEnvironment.CreateAsync(_fixture, "The independent control remains published.", segmented: true);
        var first = await environment.AddRetainedAndPumpAsync("The first root contributes a passage to a shared compacted segment.");
        var second = await environment.AddRetainedAndPumpAsync("The second root contributes a passage to the same compacted segment.");
        await PackSegmentedFixtureAsync(environment);
        await AssertSegmentedOracleAsync(environment);
        Guid[] operations;
        await using (var context = await environment.Factory.CreateDbContextAsync())
        {
            var roots = await (from record in context.PipelineRecords join revision in context.SourceRevisions on record.SourceRevisionId equals revision.Id
                where record.Id == first || record.Id == second select revision.SourceRootId).ToArrayAsync();
            var state = await context.IndexState.SingleAsync();
            operations = roots.Select(_ => Guid.NewGuid()).ToArray();
            for (var index = 0; index < roots.Length; index++)
            {
                (await context.SourceRootConfigurations.SingleAsync(value => value.Id == roots[index])).State = (int)SourceRootState.Deleting;
                state.CorpusVersion++;
                context.IndexProjectionChanges.Add(new() { CorpusEpoch = state.CorpusEpoch, CorpusVersion = state.CorpusVersion,
                    ScopeKind = 3, ScopeId = roots[index], CreatedAtUtc = DateTimeOffset.UtcNow });
                context.SourceDeletionOperations.Add(new() { Id = operations[index], SourceRootId = roots[index], Phase = "accepted",
                    CreatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(index), UpdatedAtUtc = DateTimeOffset.UtcNow });
            }
            await context.SaveChangesAsync();
        }
        var store = new SqlSourceDeletionStore(environment.Factory, TimeProvider.System, queryOwnerProbe: new WindowsInteractiveGpuOwnerProbe());
        using var scope = environment.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>();
        // Interleave the two durable operations so both capture their overlapping targets before either reclaims files.
        foreach (var operation in operations)
        {
            Assert.Equal("rebuild-index", (await store.PurgeAsync(await LeaseDeletionFixtureAsync(environment, operation), null, CancellationToken.None)).Phase);
            var candidate = await publisher.BuildAndPlaceAsync(Guid.Empty, CancellationToken.None);
            Assert.Equal("cleanup-memberships", (await store.PurgeAsync(await LeaseDeletionFixtureAsync(environment, operation), candidate, CancellationToken.None)).Phase);
        }
        await using (var context = await environment.Factory.CreateDbContextAsync())
            foreach (var kind in new[] { 3, 4 })
                Assert.True(await context.SourceDeletionCleanupItems.Where(value => value.StorageKind == kind)
                    .GroupBy(value => value.RelativePath).AnyAsync(group => group.Count() == 2));
        var recovery = Path.Combine(environment.IndexRoot, "test-recovery"); Directory.CreateDirectory(recovery);
        await SqlToUsearchRebuildTests.AuditRecoveryAsync(environment, recovery);
        var maintenance = new SqlSegmentRetirementOperations(environment.Factory, new WindowsIndexProjectionFileStore(environment.IndexRoot),
            environment.IndexRoot, recovery, TimeProvider.System, new WindowsInteractiveGpuOwnerProbe());
        var coordinator = new SourceDeletionCoordinator(store, publisher,
            new WindowsSourceDeletionFileStore(environment.ArtifactRoot, environment.IndexRoot),
            new SqlSourceArtifactPublicationGate(environment.Factory), new SqlDerivedIndexRecoveryStore(environment.Factory, TimeProvider.System),
            indexMaintenance: maintenance);
        await using var verification = await environment.Factory.CreateDbContextAsync();
        for (var attempt = 0; attempt < 60 && await verification.SourceDeletionOperations.AnyAsync(value => value.State != 3); attempt++)
            await coordinator.RunOneAsync(CancellationToken.None);
        Assert.All(await verification.SourceDeletionOperations.AsNoTracking().ToArrayAsync(), value =>
        { Assert.Equal("completed", value.Phase); Assert.Null(value.ReasonCode); });
        Assert.False(await verification.SourceRootConfigurations.AnyAsync());
        await AssertSegmentedOracleAsync(environment);
    }

    [NativeSqlServerFact]
    public async Task Source_deletion_waits_for_a_sealed_publication_and_resumes_after_proved_owner_exit()
    {
        await using var environment = await PipelineEnvironment.CreateAsync(_fixture,
            "The unrelated keeper remains searchable.", segmented: true);
        var sourceDirectory = Path.Combine(environment.ArtifactRoot, "fixture-source");
        Directory.CreateDirectory(sourceDirectory);
        var sourceFile = Path.Combine(sourceDirectory, "publication.txt");
        const string sourceText = "The temporary source remains on disk after its index is deleted.";
        await File.WriteAllTextAsync(sourceFile, sourceText);
        var recordId = await environment.AddRetainedAndPumpAsync(sourceText, "publication", sourceDirectory);
        using var scope = environment.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>();
        // Leave the real sealed candidate unacknowledged, as on interruption before ownership handoff.
        var stranded = await publisher.BuildAndPlaceAsync(Guid.Empty, default);
        var candidateId = stranded.SegmentedCandidateId!.Value;
        var operation = Guid.NewGuid();
        Guid root;
        await using (var db = await environment.Factory.CreateDbContextAsync())
        {
            var candidate = await db.IndexPublicationCandidates.SingleAsync(value => value.Id == candidateId);
            Assert.Equal(1, candidate.State);
            Assert.Null(candidate.CompletedAtUtc);
            Assert.Equal(stranded.Generation.Id, candidate.ResultGenerationId);
            root = await (from record in db.PipelineRecords join revision in db.SourceRevisions on record.SourceRevisionId equals revision.Id
                where record.Id == recordId select revision.SourceRootId).SingleAsync();
            (await db.SourceRootConfigurations.SingleAsync(value => value.Id == root)).State = (int)SourceRootState.Deleting;
            var state = await db.IndexState.SingleAsync();
            db.IndexProjectionChanges.Add(new() { CorpusEpoch = state.CorpusEpoch, CorpusVersion = ++state.CorpusVersion,
                ScopeKind = 3, ScopeId = root, CreatedAtUtc = DateTimeOffset.UtcNow });
            db.SourceDeletionOperations.Add(new() { Id = operation, SourceRootId = root, Phase = "accepted",
                CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var ownerProbe = new PublicationRecoveryOwnerProbe();
        var maintenance = await SegmentCatalogueMaintenanceTests.OperationsAsync(environment, ownerProbe);
        var store = new SqlSourceDeletionStore(environment.Factory, TimeProvider.System, queryOwnerProbe: new WindowsInteractiveGpuOwnerProbe());
        var coordinator = new SourceDeletionCoordinator(store, publisher,
            new WindowsSourceDeletionFileStore(environment.ArtifactRoot, environment.IndexRoot),
            new SqlSourceArtifactPublicationGate(environment.Factory), new SqlDerivedIndexRecoveryStore(environment.Factory, TimeProvider.System),
            indexMaintenance: maintenance);

        await using var check = await environment.Factory.CreateDbContextAsync();
        var target = stranded.Generation.Id.ToString("N");
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await coordinator.RunOneAsync(default);
            if (await check.SourceDeletionOperations.AnyAsync(value => value.Id == operation &&
                value.ReasonCode == "source-delete-segment-retirement-manifest-referenced")) break;
        }
        foreach (var observation in new[] { GpuInteractiveOwnerObservation.Alive, GpuInteractiveOwnerObservation.Unknown })
        {
            ownerProbe.Observation = observation;
            await maintenance.RunOnceAsync(default);
            await coordinator.RunOneAsync(default);
            var deletion = await check.SourceDeletionOperations.AsNoTracking().SingleAsync(value => value.Id == operation);
            Assert.Equal("cleanup-memberships", deletion.Phase);
            Assert.Equal("source-delete-segment-retirement-manifest-referenced", deletion.ReasonCode);
            Assert.Equal(1, await check.IndexPublicationCandidates.Where(value => value.Id == candidateId).Select(value => value.State).SingleAsync());
            Assert.True(await check.SourceDeletionCleanupItems.AnyAsync(value => value.SourceDeletionOperationId == operation &&
                value.StorageKind == 3 && value.RelativePath == target && value.State == 0));
            Assert.True(File.Exists(Path.Combine(stranded.Generation.IndexPath, "manifest.json")));
        }

        ownerProbe.Observation = GpuInteractiveOwnerObservation.Exited;
        await maintenance.RunOnceAsync(default);
        var abandoned = await check.IndexPublicationCandidates.AsNoTracking().SingleAsync(value => value.Id == candidateId);
        Assert.Equal(3, abandoned.State);
        Assert.NotNull(abandoned.CompletedAtUtc);
        for (var attempt = 0; attempt < 24 && await check.SourceDeletionOperations.AnyAsync(value => value.Id == operation && value.State != 3); attempt++)
            await coordinator.RunOneAsync(default);

        Assert.Equal("completed", await check.SourceDeletionOperations.Where(value => value.Id == operation).Select(value => value.Phase).SingleAsync());
        Assert.False(await check.SourceRootConfigurations.AnyAsync(value => value.Id == root));
        Assert.Equal(sourceText, await File.ReadAllTextAsync(sourceFile));
        await AssertSegmentedOracleAsync(environment);
    }

    private sealed class PublicationRecoveryOwnerProbe : IGpuInteractiveOwnerProbe
    {
        public GpuInteractiveOwnerIdentity Current { get; } = new WindowsInteractiveGpuOwnerProbe().Current;
        public GpuInteractiveOwnerObservation Observation { get; set; } = GpuInteractiveOwnerObservation.Alive;

        public GpuInteractiveOwnerObservation Observe(GpuInteractiveOwnerIdentity owner) =>
            owner == Current ? Observation : GpuInteractiveOwnerObservation.Unknown;
    }

    private static async Task<SourceDeletionWorkItem> LeaseDeletionFixtureAsync(PipelineEnvironment environment, Guid id)
    {
        await using var context = await environment.Factory.CreateDbContextAsync();
        var operation = await context.SourceDeletionOperations.SingleAsync(value => value.Id == id);
        Assert.Equal(0, operation.State);
        operation.State = 1; operation.LeaseId = Guid.NewGuid(); operation.LeaseExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        await context.SaveChangesAsync();
        return new(operation.Id, operation.SourceRootId, operation.LeaseId.Value, operation.Phase);
    }

    private static async Task PackSegmentedFixtureAsync(PipelineEnvironment environment)
    {
        // Independent full-catalogue fixture simulates a valid bounded merge. Ordinary publication never uses this path.
        var vectors = await environment.Store.ReadEligibleVectorsAsync(CancellationToken.None);
        var paths = new WindowsIndexSegmentReadLeaseFactory(environment.IndexRoot);
        var segments = await new UsearchSegmentBuilder(new(environment.IndexRoot), paths, new(8192))
            .BuildAsync(vectors[0].ModelFingerprint, vectors[0].Dimensions, Stream(), CancellationToken.None);
        var segment = Assert.Single(segments);
        await using var context = await environment.Factory.CreateDbContextAsync();
        var state = await context.IndexState.SingleAsync();
        var manifest = new UsearchManifestValidator(new(environment.IndexRoot), paths).Place(new(state.CorpusEpoch, state.CorpusVersion),
            segment.ModelFingerprint, segment.Dimensions, segments);
        context.IndexSegments.Add(new() { Id = segment.Id, ModelFingerprint = segment.ModelFingerprint, Dimensions = segment.Dimensions,
            DirectoryPath = segment.DirectoryPath, MembershipChecksum = segment.MembershipChecksum, FileChecksum = segment.FileChecksum,
            FileLength = segment.FileLength, VectorCount = segment.VectorCount, NativeFormat = segment.NativeFormat, State = 1,
            ProducingCandidateId = await context.IndexPublicationCandidates.Where(value => value.State == 2).Select(value => value.Id).FirstAsync(),
            CreatedAtUtc = DateTimeOffset.UtcNow, SealedAtUtc = DateTimeOffset.UtcNow });
        context.IndexSegmentVectors.AddRange(vectors.Select(value => new IndexSegmentVectorEntity { SegmentId = segment.Id, VectorId = value.VectorId }));
        var generation = manifest.Generation;
        context.IndexGenerations.Add(new() { Id = generation.Id, ModelFingerprint = generation.ModelFingerprint, Dimensions = generation.Dimensions,
            IndexPath = generation.IndexPath, MetadataChecksum = generation.MetadataChecksum, VectorCount = generation.VectorCount,
            FormatVersion = 2, SegmentCount = 1, CorpusEpoch = state.CorpusEpoch, CorpusVersion = state.CorpusVersion,
            CreatedAtUtc = DateTimeOffset.UtcNow, ValidatedAtUtc = DateTimeOffset.UtcNow });
        context.IndexGenerationSegments.Add(new() { GenerationId = generation.Id, SegmentId = segment.Id });
        state.ActiveIndexGenerationId = generation.Id;
        await context.SaveChangesAsync();
        await context.CurrentIndexMembers.ExecuteUpdateAsync(update => update.SetProperty(value => value.SegmentId, segment.Id));
        async IAsyncEnumerable<CanonicalVector> Stream()
        { foreach (var vector in vectors.OrderBy(value => value.VectorId)) { yield return vector; await Task.Yield(); } }
    }
}
