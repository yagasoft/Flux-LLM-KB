using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Search;
using System.Diagnostics;
using FluxKnowledge.Application.Pipeline;

namespace FluxKnowledge.Infrastructure.Inference.Search;

/// <summary>One owned request or batch. Only one phase can own a native model at a time.</summary>
public sealed class BgeGpuInferenceSession(IBgeGpuModelFactory models) : IEmbeddingGpuInference
{
    private readonly BgeRerankerPrecision _precision = ValidatePrecision(models);
    public string RerankerFingerprint => BgeOfflineModels.GetRerankerFingerprint(_precision);
    private static BgeRerankerPrecision ValidatePrecision(IBgeGpuModelFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var precision = factory.Precision;
        _ = BgeOfflineModels.GetRerankerFingerprint(precision);
        return precision;
    }
    public ValueTask<GpuInteractiveNativeResult<T>> ExecuteSearchAsync<T>(GpuOwnedWorkContext ownership,
        Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work) =>
        ExecuteSearchAsync(ownership, work, joinSettlement: false);

    internal async ValueTask<GpuInteractiveNativeResult<T>> ExecuteSearchAsync<T>(GpuOwnedWorkContext ownership,
        Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work, bool joinSettlement)
    {
        ArgumentNullException.ThrowIfNull(ownership);
        ArgumentNullException.ThrowIfNull(work);
        var access = new RequestAccess(models, ownership, _precision, joinSettlement);
        try
        {
            access.RequireActive();
            var value = await work(access.Embedding, access.Reranker, ownership.CancellationToken).ConfigureAwait(false);
            access.RequireActive();
            if (!access.IsComplete) throw new BgeInferenceException("bge-request-phase-incomplete");
            return new(value, ownership.NativeCapacityReleased);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return new(default, ownership.NativeCapacityReleased, Reason(exception));
        }
        finally { access.End(); }
    }

    public async ValueTask<GpuInteractiveNativeResult<IReadOnlyList<EmbeddingResult>>> EmbedBatchAsync(
        GpuOwnedWorkContext ownership, IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownership);
        try
        {
            ownership.RequireActive(BgeOfflineModels.GetGpuRuntimeKey(_precision), BgeOfflineModels.GpuSettingsFingerprint);
            if (texts.Count is < 1 or > EmbeddingGpuRuntime.MaximumRequestChunks) throw new BgeInferenceException("bge-batch-invalid");
            foreach (var text in texts) ValidateText(text);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ownership.CancellationToken);
            var results = new List<EmbeddingResult>(texts.Count);
            using (var lease = await OpenMeasuredAsync(() => models.OpenEmbeddingAsync(ownership), ownership, "embedding").ConfigureAwait(false))
            {
                ownership.RequireActive(BgeOfflineModels.GetGpuRuntimeKey(_precision), BgeOfflineModels.GpuSettingsFingerprint);
                ValidateProfile(lease.Model);
                for (var offset = 0; offset < texts.Count; offset += BgeInputBatch.MaximumBatch)
                {
                    ownership.RequireActive(BgeOfflineModels.GetGpuRuntimeKey(_precision), BgeOfflineModels.GpuSettingsFingerprint);
                    linked.Token.ThrowIfCancellationRequested();
                    var inputs = texts.Skip(offset).Take(BgeInputBatch.MaximumBatch).ToArray();
                    var output = await MeasureAsync(() => lease.Model.CreateEmbeddingsAsync(inputs, linked.Token), ownership, "embedding", "inference").ConfigureAwait(false);
                    ownership.RequireActive(BgeOfflineModels.GetGpuRuntimeKey(_precision), BgeOfflineModels.GpuSettingsFingerprint);
                    linked.Token.ThrowIfCancellationRequested();
                    if (output.Count != inputs.Length) throw new BgeInferenceException("bge-embedding-output-invalid");
                    foreach (var result in output) ValidateEmbedding(result);
                    results.AddRange(output);
                }
            }
            linked.Token.ThrowIfCancellationRequested();
            return new(results, ownership.NativeCapacityReleased);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return new(null, ownership.NativeCapacityReleased, Reason(exception));
        }
    }

    private static string Reason(Exception exception) => exception is PassageRetrievalRefusalException refusal ? refusal.Status :
        exception is PublicationSnapshotConflictException ? "index-updating" :
        exception is BgeInferenceException bge ? bge.ReasonCode :
        exception is OperationCanceledException ? "bge-request-cancelled" : "bge-request-work-failed";

    private static async ValueTask<BgeGpuModelLease<T>> OpenMeasuredAsync<T>(Func<ValueTask<BgeGpuModelLease<T>>> open,
        GpuOwnedWorkContext owner, string model) where T : class
    {
        if (!HybridSearchDiagnostics.Log.IsEnabled()) return await open().ConfigureAwait(false);
        var lease = await MeasureAsync(open, owner, model, "load").ConfigureAwait(false);
        return new(lease.Model, () =>
        {
            var timer = Stopwatch.StartNew();
            var success = false;
            try { lease.Dispose(); success = true; }
            finally { HybridSearchDiagnostics.Log.ModelPhase(owner.Handle.BatchId.ToString("N"), model, "unload", timer.Elapsed.TotalMilliseconds, success ? "success" : "failed"); }
        });
    }

    private static async ValueTask<T> MeasureAsync<T>(Func<ValueTask<T>> work, GpuOwnedWorkContext owner, string model, string phase)
    {
        if (!HybridSearchDiagnostics.Log.IsEnabled()) return await work().ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        var success = false;
        try { var result = await work().ConfigureAwait(false); success = true; return result; }
        finally { HybridSearchDiagnostics.Log.ModelPhase(owner.Handle.BatchId.ToString("N"), model, phase, timer.Elapsed.TotalMilliseconds, success ? "success" : "failed"); }
    }

    private static void ValidateText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16384) throw new BgeInferenceException("bge-embedding-input-invalid");
    }

    private static void ValidateProfile(IBatchedEmbeddingProvider provider)
    {
        if (provider.Profile != new EmbeddingProfile(BgeOfflineModels.EmbeddingFingerprint, 1024) || provider.MaximumBatchSize < 4)
            throw new BgeInferenceException("bge-embedding-profile-invalid");
    }

    private static void ValidateEmbedding(EmbeddingResult result)
    {
        if (result.ModelFingerprint != BgeOfflineModels.EmbeddingFingerprint || result.Values.Count != 1024 ||
            result.Values.Any(value => !float.IsFinite(value)) || Math.Abs(result.Values.Sum(value => (double)value * value) - 1) > 0.001)
            throw new BgeInferenceException("bge-embedding-output-invalid");
    }

    private sealed class RequestAccess
    {
        private readonly IBgeGpuModelFactory _models;
        private readonly GpuOwnedWorkContext _ownership;
        private readonly BgeRerankerPrecision _precision;
        private int _ended;
        private int _phase;
        internal RequestAccess(IBgeGpuModelFactory models, GpuOwnedWorkContext ownership, BgeRerankerPrecision precision, bool joinSettlement)
        {
            _models = models; _ownership = ownership; _precision = precision; Embedding = new EmbeddingAccess(this); Reranker = new RerankerAccess(this, joinSettlement);
        }
        internal IEmbeddingProvider Embedding { get; }
        internal IPassageReranker Reranker { get; }
        internal bool IsComplete => Volatile.Read(ref _phase) is 2 or 4;
        internal void End() => Interlocked.Exchange(ref _ended, 1);
        internal void RequireActive()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _ended) != 0, this);
            _ownership.RequireActive(BgeOfflineModels.GetGpuRuntimeKey(_precision), BgeOfflineModels.GpuSettingsFingerprint);
        }

        private sealed class EmbeddingAccess(RequestAccess request) : IEmbeddingProvider
        {
            public async ValueTask<EmbeddingResult> CreateEmbeddingAsync(string text, CancellationToken cancellationToken)
            {
                request.RequireActive(); ValidateText(text);
                if (Interlocked.CompareExchange(ref request._phase, 1, 0) != 0) throw new BgeInferenceException("bge-request-phase-invalid");
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request._ownership.CancellationToken);
                EmbeddingResult result;
                using (var lease = await OpenMeasuredAsync(() => request._models.OpenEmbeddingAsync(request._ownership), request._ownership, "embedding").ConfigureAwait(false))
                {
                    request.RequireActive(); ValidateProfile(lease.Model);
                    result = await MeasureAsync(() => lease.Model.CreateEmbeddingAsync(text, linked.Token), request._ownership, "embedding", "inference").ConfigureAwait(false);
                    ValidateEmbedding(result);
                }
                linked.Token.ThrowIfCancellationRequested();
                request.RequireActive(); Interlocked.Exchange(ref request._phase, 2);
                return result;
            }
        }

        private sealed class RerankerAccess(RequestAccess request, bool joinSettlement) : IPassageReranker
        {
            public async ValueTask<RerankResult> RerankAsync(string query, IReadOnlyList<RerankPassage> passages, CancellationToken cancellationToken)
            {
                request.RequireActive(); ValidateText(query);
                if (passages.Count is < 1 or > 50 || passages.Any(p => p is null || p.PassageId <= 0 || string.IsNullOrWhiteSpace(p.SearchText) || p.SearchText.Length > 16384) ||
                    passages.Select(p => p.PassageId).Distinct().Count() != passages.Count)
                    throw new BgeInferenceException("bge-reranker-input-invalid");
                var phase = Volatile.Read(ref request._phase);
                if (phase is not (0 or 2) || Interlocked.CompareExchange(ref request._phase, 3, phase) != phase)
                    throw new BgeInferenceException("bge-request-phase-invalid");
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request._ownership.CancellationToken);
                RerankResult result;
                var succeeded = false;
                var borrowReturned = false;
                try
                {
                    var lease = await OpenMeasuredAsync(() => request._models.OpenRerankerAsync(request._ownership), request._ownership, "reranker").ConfigureAwait(false);
                    try
                    {
                        request.RequireActive();
                        result = await MeasureAsync(() => lease.Model.RerankAsync(query, passages, linked.Token), request._ownership, "reranker", "inference").ConfigureAwait(false);
                    }
                    finally
                    {
                        lease.Dispose();
                        borrowReturned = true;
                    }
                    if (result.ModelFingerprint != BgeOfflineModels.GetRerankerFingerprint(request._precision) || result.Scores.Count != passages.Count ||
                        !result.Scores.Select(score => score.PassageId).SequenceEqual(passages.Select(p => p.PassageId)) ||
                        result.Scores.Any(score => !float.IsFinite(score.Logit)))
                        throw new BgeInferenceException("bge-reranker-output-invalid");
                    succeeded = true;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    // Inspect disposal here, after unwinding the borrow. A catch filter
                    // runs before the inner finally. The executor still owns the resident
                    // allocation and must confirm settlement after this callback returns.
                    if (joinSettlement && borrowReturned && exception is OperationCanceledException &&
                        request._ownership.ResidentModelUsed && request._ownership.CancellationToken.IsCancellationRequested)
                        throw;
                    if (!request._ownership.NativeCapacityReleased) throw new PassageInferenceOwnershipException(exception);
                    throw;
                }
                finally
                {
                    // A caller may retain fused results after scoring refuses, but only
                    // when disposal proved that every native allocation is released.
                    if (request._ownership.NativeCapacityReleased || succeeded && request._ownership.ResidentModelUsed)
                        Interlocked.Exchange(ref request._phase, 4);
                }
                if (!request._ownership.NativeCapacityReleased && !request._ownership.ResidentModelUsed)
                    throw new PassageInferenceOwnershipException();
                linked.Token.ThrowIfCancellationRequested();
                request.RequireActive();
                return result;
            }
        }
    }
}
