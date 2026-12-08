using System.Data.Common;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Indexing;

public sealed partial class SqlToUsearchRebuildTests
{
    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Root_deletion_revalidates_the_sealed_candidate_and_membership_owner_before_cutover(bool canonical)
    {
        var observer = new BeforeRootActivationFence();
        await using var environment = await PipelineEnvironment.CreateAsync(_fixture, "The independent owner remains searchable.",
            segmented: true, configureServices: services => services.AddSingleton<IDbContextFactory<FluxKnowledgeDbContext>>(
                new SegmentedSelectionScaleTests.MetadataFactory(_fixture.ConnectionString, observer)));
        await environment.AddRetainedAndPumpAsync("This other retained source owns its own publication.");
        var record = await environment.AddRetainedAndPumpAsync("The exact root proof is checked during deletion cutover.");
        var operationId = Guid.NewGuid();
        Guid rootId;
        await using (var db = await environment.Factory.CreateDbContextAsync())
        {
            rootId = await (from pipeline in db.PipelineRecords
                join revision in db.SourceRevisions on pipeline.SourceRevisionId equals revision.Id
                where pipeline.Id == record select revision.SourceRootId).SingleAsync();
            (await db.SourceRootConfigurations.SingleAsync(root => root.Id == rootId)).State = (int)SourceRootState.Deleting;
            var state = await db.IndexState.SingleAsync();
            state.CorpusVersion++;
            var now = DateTimeOffset.UtcNow;
            db.IndexProjectionChanges.Add(new() { CorpusEpoch = state.CorpusEpoch, CorpusVersion = state.CorpusVersion,
                ScopeKind = 3, ScopeId = rootId, CreatedAtUtc = now });
            db.SourceDeletionOperations.Add(new() { Id = operationId, SourceRootId = rootId, Phase = "accepted",
                CreatedAtUtc = now, UpdatedAtUtc = now });
            await db.SaveChangesAsync();
        }

        var store = new SqlSourceDeletionStore(environment.Factory, TimeProvider.System);
        var first = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));
        Assert.Equal("rebuild-index", (await store.PurgeAsync(first, null, default)).Phase);
        using var scope = environment.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>();
        var candidate = await publisher.BuildAndPlaceAsync(Guid.Empty, default);
        var cutover = Assert.IsType<SourceDeletionWorkItem>(await store.ClaimNextAsync(default));
        await using var check = await environment.Factory.CreateDbContextAsync();
        var pointer = await check.IndexState.Select(state => state.ActiveIndexGenerationId).SingleAsync();
        observer.Mutate = async () =>
        {
            await using var db = await environment.Factory.CreateDbContextAsync();
            if (canonical)
            {
                var foreignOwner = await db.CurrentIndexMembers.Where(member => member.SourceRootId != rootId &&
                    member.OwnerSourceRevisionId != null).Select(member => member.OwnerSourceRevisionId).FirstAsync();
                await db.CurrentIndexMembers.Where(member => member.SourceRootId == rootId)
                    .ExecuteUpdateAsync(update => update.SetProperty(member => member.OwnerSourceRevisionId, foreignOwner));
            }
            else
            {
                await db.IndexPublicationCandidates.Where(value => value.Id == candidate.SegmentedCandidateId)
                    .ExecuteUpdateAsync(update => update.SetProperty(value => value.OwnerInstanceId, Guid.NewGuid()));
            }
        };

        if (canonical)
        {
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => store.PurgeAsync(cutover, candidate, default).AsTask());
            Assert.Equal("segmented-refresh-proof-invalid", refusal.Message);
        }
        else
            Assert.Equal("source-delete-index-candidate-stale", (await store.PurgeAsync(cutover, candidate, default)).ReasonCode);
        Assert.True(observer.Mutated);
        Assert.Equal(pointer, await check.IndexState.Select(state => state.ActiveIndexGenerationId).SingleAsync());
        Assert.False(await check.SourceDeletionCleanupItems.AnyAsync(target => target.SourceDeletionOperationId == operationId));
        await publisher.AbandonAsync(candidate, default);
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Root_activation_revalidates_candidate_and_canonical_rows_after_staged_hash_proof(bool canonical)
    {
        var observer = new BeforeRootActivationFence();
        await using var environment = await PipelineEnvironment.CreateAsync(_fixture, "The race keeper.", segmented: true,
            configureServices: services => services.AddSingleton<IDbContextFactory<FluxKnowledgeDbContext>>(
                new SegmentedSelectionScaleTests.MetadataFactory(_fixture.ConnectionString, observer)));
        var record = await environment.AddRetainedAndPumpAsync("The sealed proof is checked again at activation.");
        var (root, _) = await AddRootDebtAsync(environment, record);
        using var scope = environment.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>().BuildAndPlaceAsync(Guid.Empty, default);
        await using var before = await environment.Factory.CreateDbContextAsync();
        var pointer = await before.IndexState.Select(value => value.ActiveIndexGenerationId).SingleAsync();
        observer.Mutate = async () =>
        {
            await using var db = await environment.Factory.CreateDbContextAsync();
            if (canonical)
                await db.CurrentIndexMembers.Where(value => value.SourceRootId == root)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.OwnerSourceRevisionId, (Guid?)null));
            else
                await db.IndexPublicationCandidates.Where(value => value.Id == snapshot.SegmentedCandidateId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.OwnerInstanceId, Guid.NewGuid()));
        };
        var store = scope.ServiceProvider.GetRequiredService<ISegmentedIndexStore>();
        if (canonical)
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryActivateRefreshAsync(snapshot, default).AsTask());
        else Assert.False(await store.TryActivateRefreshAsync(snapshot, default));
        Assert.True(observer.Mutated);
        Assert.Equal(pointer, await before.IndexState.Select(value => value.ActiveIndexGenerationId).SingleAsync());
        Assert.Equal(1, await before.IndexPublicationCandidates.Where(value => value.Id == snapshot.SegmentedCandidateId).Select(value => value.State).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Root_activation_concurrent_replays_acknowledge_the_same_completed_candidate()
    {
        await using var environment = await PipelineEnvironment.CreateAsync(_fixture, "The replay keeper.", segmented: true);
        var record = await environment.AddRetainedAndPumpAsync("The root proof supports concurrent acknowledgement replay.");
        await AddRootDebtAsync(environment, record);
        using var scope = environment.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>().BuildAndPlaceAsync(Guid.Empty, default);
        var store = scope.ServiceProvider.GetRequiredService<ISegmentedIndexStore>();
        var results = await Task.WhenAll(store.TryActivateRefreshAsync(snapshot, default).AsTask(), store.TryActivateRefreshAsync(snapshot, default).AsTask());
        Assert.All(results, value => Assert.True(value));
        await using var db = await environment.Factory.CreateDbContextAsync();
        Assert.Equal(2, await db.IndexPublicationCandidates.Where(value => value.Id == snapshot.SegmentedCandidateId).Select(value => value.State).SingleAsync());
        Assert.False(await db.IndexCandidateMembers.AnyAsync(value => value.CandidateId == snapshot.SegmentedCandidateId));
        await AssertSegmentedOracleAsync(environment);
    }

    private sealed class BeforeRootActivationFence : DbCommandInterceptor
    {
        public Func<Task>? Mutate { get; set; }
        public bool Mutated { get; private set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Mutate is { } mutation && command.CommandText.Contains("[IndexState]", StringComparison.Ordinal) && command.CommandText.Contains("UPDLOCK", StringComparison.Ordinal))
            {
                Mutate = null;
                await mutation();
                Mutated = true;
            }
            return result;
        }
    }
}
