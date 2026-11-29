using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using Microsoft.Extensions.Logging;

namespace FluxKnowledge.Infrastructure.Usearch;

/// <summary>Legacy remains the default; SQL format admission cannot be bypassed by a process flag.</summary>
public sealed class SegmentedIndexPublisher(UsearchGenerationBuilder legacy, ISegmentedIndexStore store,
    IDerivedIndexRecoveryStore recovery, UsearchSegmentBuilder segments, UsearchManifestValidator manifests,
    bool enabled, IRetainedProcessorFailureClassifier? failureClassifier = null,
    ILogger<SegmentedIndexPublisher>? logger = null) : IIndexGenerationPublisher
{
    private bool IsTransientSql(Exception exception) => failureClassifier?.TryClassify(exception, out _) == true;

    public async ValueTask<IndexGenerationCandidateSnapshot> BuildAndPlaceAsync(Guid indexGenerationId, CancellationToken cancellationToken)
    {
        if (!await store.IsRequiredAsync(cancellationToken)) return await legacy.BuildAndPlaceAsync(indexGenerationId, cancellationToken);
        if (!enabled) throw new InvalidOperationException("segmented-publication-disabled-for-required-format");
        segments.RequireCapacity(0);
        var held = await recovery.TryAcquireSharedLeaseAsync(TimeSpan.FromSeconds(5), cancellationToken)
            ?? throw new PublicationSnapshotConflictException("segmented-publication-maintenance-active");
        SegmentedIndexCandidate? candidate = null;
        Exception? workFailure = null;
        var canAbandon = false;
        try
        {
            try
            {
                candidate = await store.PrepareAsync(indexGenerationId, cancellationToken);
                var built = await segments.BuildAsync(candidate.ModelFingerprint, candidate.Dimensions,
                    store.ReadBuildVectorsAsync(candidate.Id, cancellationToken), cancellationToken,
                    (segment, vectors, token) => store.SealSegmentAsync(candidate.Id, segment, vectors, token), candidate.Id);
                var manifest = manifests.Place(candidate.PublicationStamp, candidate.ModelFingerprint, candidate.Dimensions,
                    candidate.ReusedSegments.Concat(built).OrderBy(value => value.Id, StringComparer.Ordinal).ToArray());
                canAbandon = true;
                await store.SealManifestAsync(candidate.Id, manifest, cancellationToken);
                return new(manifest.Generation, [], candidate.ExpectedStamp, candidate.Id);
            }
            catch (Exception exception)
            {
                workFailure = exception;
                // These classified refusals have no native work still in flight.
                canAbandon = canAbandon || (candidate is not null &&
                    (exception is PublicationSnapshotConflictException or IndexStorageCapacityException || IsTransientSql(exception)));
                throw;
            }
            finally
            {
                try { await held.DisposeAsync(); }
                catch (Exception cleanup) when (workFailure is not null)
                {
                    workFailure.Data["publication-recovery-lease-disposal-failure"] = cleanup.GetType().Name;
                    PublicationDiagnostics.Failure(logger, candidate?.Id ?? indexGenerationId, "recovery-lease-disposal", cleanup);
                }
            }
        }
        catch (Exception exception) when (candidate is not null && canAbandon)
        {
            // Known build refusals and completed placement establish that native work unwound.
            // A lease-disposal failure alone does not establish that proof.
            await PublicationCandidateCleanup.TryAbandonAsync(candidate.Id, token => store.AbandonAsync(candidate.Id, token),
                logger, exception);
            throw;
        }
    }

    public async ValueTask<IndexGenerationDescriptor> RebuildFromSqlAsync(Guid indexGenerationId, CancellationToken cancellationToken)
    {
        if (await store.IsRequiredAsync(cancellationToken)) throw new InvalidOperationException("segmented-explicit-rebuild-required");
        return await legacy.RebuildFromSqlAsync(indexGenerationId, cancellationToken);
    }

    public ValueTask AbandonAsync(IndexGenerationCandidateSnapshot candidate, CancellationToken cancellationToken) =>
        candidate.SegmentedCandidateId is { } id ? store.AbandonAsync(id, cancellationToken) : ValueTask.CompletedTask;
}
