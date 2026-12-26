using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Search;

namespace FluxKnowledge.Infrastructure.Inference.Search;

public sealed class BgeScheduledPassageInference(GpuInteractiveExecutor executor, BgeGpuInferenceSession models) : IConditionalGpuPassageInference
{
    public EmbeddingProfile EmbeddingProfile { get; } = new(BgeOfflineModels.EmbeddingFingerprint, 1024);
    public string RerankerFingerprint => models.RerankerFingerprint;
    public ValueTask<T> ExecuteAsync<T>(Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work,
        CancellationToken cancellationToken) => ExecuteCoreAsync(work, cancellationToken, false);

    public ValueTask<T> ExecuteWhenIdleAsync<T>(Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work,
        CancellationToken cancellationToken) => ExecuteCoreAsync(work, cancellationToken, true);

    private async ValueTask<T> ExecuteCoreAsync<T>(Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work,
        CancellationToken cancellationToken, bool declineWhenGpuBusy)
    {
        var (traceId, spanId) = HybridSearchDiagnostics.CurrentCorrelation;
        ValueTask<GpuInteractiveNativeResult<T>> Run(GpuOwnedWorkContext owner) =>
            HybridSearchDiagnostics.WithRequestCorrelationAsync(traceId, spanId, () =>
            {
                HybridSearchDiagnostics.Log.NativeSearch(traceId, spanId, owner.Handle.BatchId.ToString("N"));
                return models.ExecuteSearchAsync(owner, work, joinSettlement: declineWhenGpuBusy);
            });

        if (!declineWhenGpuBusy)
            return await executor.ExecuteWithOwnershipAsync(Run, cancellationToken).ConfigureAwait(false);

        // GPU-first search may use fused hits after a ranking deadline. The cancelled
        // result alone says nothing about the resident allocation or its SQL owner.
        var operation = executor.StartOwned(Run, cancellationToken, declineWhenGpuBusy: true);
        try { return await operation.Result.ConfigureAwait(false); }
        finally
        {
            var settlement = await operation.Settlement.ConfigureAwait(false);
            if (settlement.Kind == GpuInteractiveSettlementKind.RetainedUncertain)
                throw new PassageInferenceOwnershipException();
        }
    }
}
