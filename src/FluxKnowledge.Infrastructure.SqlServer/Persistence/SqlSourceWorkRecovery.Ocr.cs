using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceWorkRecovery
{
    private async Task<bool> ResumeRediscoveredOcrAsync(FluxKnowledgeDbContext db, IDbContextTransaction transaction,
        RediscoveredJob retired, SourceRevisionEntity owner, SourceRootConfiguration configuration, string relative,
        PhysicalCapture capture, DateTimeOffset now, CancellationToken token)
    {
        if (capture.ReturnAwaitingCleanup || retired.Input.ParentSourceRevisionId != owner.Id ||
            !DocumentProcessingInput.TryGetContract(retired.Input.Classification, retired.Input.Extension, out var contract))
            return false;
        try
        {
            using var observation = observations.Open(configuration, relative);
            if (!MatchesCapture(observation.Observation, capture)) return false;
            await SqlGpuSchedulerStore.AcquireMutationLockAsync(db, transaction.GetDbTransaction(), token).ConfigureAwait(false);
            var candidate = await SqlDocumentInputRecovery.ReadCandidateAsync(db,
                new(new(owner.Id), owner.ContentSha256, contract.ParentProcessorFingerprint, retired.Job.Id, configuration.ConfigurationRevision),
                admission, requireCurrentAdmission: true, token, sourceRediscovery: true).ConfigureAwait(false);
            if (candidate is null || !await HasCurrentOcrInventoryAsync(db, owner, candidate.Binding.ParentArtifactId, relative,
                    observation.Observation, now, token).ConfigureAwait(false)) return false;

            await SqlDocumentInputRecovery.QueueCandidateAsync(db, candidate, "source-reconciliation", now, token).ConfigureAwait(false);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            observation.ValidateCurrent();
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool> HasCurrentOcrInventoryAsync(FluxKnowledgeDbContext db, SourceRevisionEntity owner,
        Guid artifactId, string relative, SourceFileObservation current, DateTimeOffset now, CancellationToken token)
    {
        var pathKey = SqlSourceChangeJournalStore.PathKey(relative);
        var inventory = await db.SourceInventoryEntries.AsNoTracking().SingleOrDefaultAsync(
            row => row.SourceRootId == owner.SourceRootId && row.PathFingerprint == pathKey, token).ConfigureAwait(false);
        return inventory is { IsDirectory: false, IsAncestor: false, LastVerifiedAtUtc: { } verified } && verified <= now &&
            inventory.SourceRevisionId == owner.Id && inventory.SourceArtifactId == artifactId && inventory.ObservationJson is not null &&
            inventory.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase) &&
            inventory.FileId == current.FileId && inventory.ParentId == current.ParentId;
    }
}
