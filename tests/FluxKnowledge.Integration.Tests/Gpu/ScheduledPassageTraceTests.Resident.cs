using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Search;
using FluxKnowledge.Domain.Gpu;
using FluxKnowledge.Infrastructure.Inference;
using FluxKnowledge.Infrastructure.Inference.Search;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Search;
using FluxKnowledge.Infrastructure.SqlServer.Visibility;
using FluxKnowledge.Infrastructure.Usearch;
using FluxKnowledge.Integration.Tests.Indexing;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Windows;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Gpu;

public sealed partial class ScheduledPassageTraceTests
{
    [NativeSqlServerTheory]
    [InlineData("released")]
    [InlineData("unconfirmed")]
    [InlineData("borrow-disposal-failed")]
    [InlineData("caller-cancelled")]
    public async Task Global_search_waits_for_resident_rerank_settlement_before_using_fused_hits(string outcome)
    {
        await SqlTestData.ClearPhase3SourceDataAsync(fixture);
        const string body = "Employees receive twenty days of annual leave.";
        await using var environment = await SqlToUsearchRebuildTests.PipelineEnvironment.CreateAsync(fixture, body,
            new PassageBuilder(new Words()));
        await using var db = await environment.Factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE v SET SearchInputHash = c.SearchInputHash FROM Vectors v INNER JOIN TextChunks c ON c.Id = v.TextChunkId");
        var resident = new ResidentRanker(outcome != "unconfirmed", outcome == "borrow-disposal-failed");
        var (store, executor, _) = await CreateExecutorAsync(environment.Factory, residency: resident);
        var scheduled = new BgeScheduledPassageInference(executor, new BgeGpuInferenceSession(resident));
        var reader = new SqlCorpusRetrievalReader(environment.Factory);
        var engine = new HybridPassageRetrievalEngine(reader, reader,
            new SqlCorpusGenerationLeaseStore(environment.Factory, TimeProvider.System),
            new UsearchCorpusAnnLeaseFactory(environment.Store, new UsearchGenerationValidator()),
            new ScheduledRanking(environment.Embeddings, scheduled), new WindowsInteractiveGpuOwnerProbe(),
            new CorpusEvidenceCodec(new EphemeralDataProtectionProvider()), new LocalPrivateContentDisclosure(),
            searchTimeout: TimeSpan.FromSeconds(25));
        using var caller = new CancellationTokenSource();
        var search = engine.SearchAsync("holiday entitlement", new("all", [], null), 3, caller.Token).AsTask();
        await WaitForRequestsAsync(environment.Factory, 1);
        var delivery = DeliverNextAsync(store, executor);
        try
        {
            await resident.Releasing.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(resident.BorrowDisposalAttempted);
            Assert.False(search.IsCompleted);
            if (outcome == "caller-cancelled")
            {
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            Assert.Single(await db.CorpusQueryLeases.AsNoTracking().ToArrayAsync());
        }
        finally { resident.Resume.TrySetResult(); }
        await delivery.WaitAsync(TimeSpan.FromSeconds(8));
        if (outcome == "caller-cancelled")
        {
            for (var i = 0; i < 100 && await db.CorpusQueryLeases.AnyAsync(); i++) await Task.Delay(20);
        }
        else
        {
            var response = await search.WaitAsync(TimeSpan.FromSeconds(5));
            if (outcome == "released")
            {
                Assert.Equal("ready", response.SemanticStatus);
                Assert.Contains("rerank:timeout", response.Warnings);
                var hit = Assert.Single(response.Results);
                Assert.Equal(body, hit.Passage);
                Assert.Contains("semantic:dense", hit.Explanation);
                Assert.DoesNotContain("rerank:trained", hit.Explanation);
                await AssertReleasedAsync(environment.Factory, 1, GpuMiniTaskExecutionState.OutcomeUncertain);
            }
            else
            {
                Assert.Equal("unavailable", response.SemanticStatus);
                Assert.DoesNotContain("rerank:timeout", response.Warnings);
                Assert.Empty(response.Results);
                if (outcome == "borrow-disposal-failed")
                    await AssertReleasedAsync(environment.Factory, 1, GpuMiniTaskExecutionState.OutcomeUncertain);
            }
        }
        Assert.Empty(await db.CorpusQueryLeases.ToArrayAsync());
    }

    private sealed class Words : IPassageTokenizer
    {
        public string Fingerprint => "synthetic-words-v1";
        public int CountTokens(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    // Use the fixture's real ANN profile for embedding, then the production GPU scheduling path for ranking.
    private sealed class ScheduledRanking(IEmbeddingProvider embedding, BgeScheduledPassageInference gpu) : IScheduledPassageInference
    {
        private int _calls;
        public EmbeddingProfile EmbeddingProfile { get; } = new(DeterministicTokenHashEmbeddingProvider.Fingerprint, 256);
        public string RerankerFingerprint => gpu.RerankerFingerprint;
        public ValueTask<T> ExecuteAsync<T>(Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work,
            CancellationToken ct) => Interlocked.Increment(ref _calls) == 1 ? work(embedding, null!, ct) : gpu.ExecuteWhenIdleAsync(work, ct);
    }

    private sealed class ResidentRanker(bool confirm, bool failDisposal) : IGpuProcessModelResidency, IBgeGpuModelFactory, IPassageReranker
    {
        private GpuOwnedWorkContext.NativeAllocation? _allocation;
        public bool BorrowDisposalAttempted { get; private set; }
        public TaskCompletionSource Releasing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Supports(GpuOwnedWorkContext context) => true;
        public ValueTask<BgeGpuModelLease<IPassageReranker>> OpenRerankerAsync(GpuOwnedWorkContext ownership)
        {
            _allocation = ownership.BeginNativeAllocation();
            ownership.MarkResidentModelUsed();
            return ValueTask.FromResult(new BgeGpuModelLease<IPassageReranker>(this, () =>
            {
                BorrowDisposalAttempted = true;
                if (failDisposal) throw new OperationCanceledException(ownership.CancellationToken);
            }));
        }
        public async ValueTask<RerankResult> RerankAsync(string query, IReadOnlyList<RerankPassage> passages, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected the rank deadline.");
        }
        public async ValueTask<bool> ReleaseAsync(GpuOwnedWorkContext context, CancellationToken ct)
        {
            Releasing.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            if (confirm && BorrowDisposalAttempted) _allocation!.ConfirmReleased();
            return context.NativeCapacityReleased;
        }
        public ValueTask<BgeGpuModelLease<IBatchedEmbeddingProvider>> OpenEmbeddingAsync(GpuOwnedWorkContext owner) => throw new NotSupportedException();
        public ValueTask<T> GetModelAsync<T>(GpuOwnedWorkContext context, GpuResidentModelKey model,
            Func<ValueTask<T>> open) where T : class, IGpuProcessResidentModel => throw new NotSupportedException();
        public ValueTask<bool> CompleteAsync(GpuOwnedWorkContext context, Guid operation, Guid task, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<bool> RecoverExitedAsync(GpuExecutorBatchHandle handle, GpuInteractiveOwnerIdentity owner, CancellationToken ct) => throw new NotSupportedException();
    }
}
